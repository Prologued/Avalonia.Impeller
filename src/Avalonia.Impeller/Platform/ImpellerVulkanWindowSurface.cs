using System.Runtime.InteropServices;
using Avalonia.Platform;
using NImpeller;
using RenderTargetSceneInfo = Avalonia.Platform.IRenderTarget.RenderTargetSceneInfo;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// Vulkan 统一呈现（2026-11-19）——Windows(HWND) / Linux(X11·XWayland XID) /
// Android(ANativeWindow*) / macOS(NSView→自建 CAMetalLayer，车道 B 2026-11-20)
// 四平台共用这一条桥：
//
//   TryCreate（每窗口一次）
//     平台矩阵（DescribeVulkan）→ surfaces 里找原生句柄（描述符分发）
//     → ImpellerContext.CreateVulkanNew（Impeller 自建 VkInstance/device）
//     → GetVulkanInfo → Vk_instance
//     → vkCreate<平台>SurfaceKHR（实例级函数经 vkGetInstanceProcAddr 解析；
//       返回 NULL = instance 未启用 WSI 扩展，如实报因）
//     → VulkanSwapchainCreateNew(surfaceKHR)（表面用 Impeller 自己的 instance
//       建——跨 instance 的 surface 是未定义行为）
//   BeginFrame（每帧）
//     sceneInfo.Size ≠ swapchain 建立时尺寸（或上一帧 present 失败）→
//       旧 swapchain Dispose + **重建 VkSurfaceKHR（同一个窗口句柄再建一次）**
//       + VulkanSwapchainCreateNew。两个实证的所有权事实（vkprobe 2026-11-19）：
//       ① ImpellerVulkanSwapchain.Dispose 会**连带销毁它接手的
//       VkSurfaceKHR**——之后我们再 vkDestroySurfaceKHR 是 double destroy
//       （堆损坏 → coreclr 0xC0000409 fail-fast）；② 因此 resize 重建不能
//       复用旧 surface 句柄，必须用仍然活着的窗口句柄重建 surface（合法：
//       一个窗口可以先后有多个 surface）。
//     → AcquireNextSurfaceNew → ImpellerVulkanFrame
//   frame.Dispose（呈现）
//     surface.Present() → surface.Dispose()
//   Dispose（窗口关闭）
//     swapchain（连带 surface）→ XCloseDisplay(linux) → context
//     （**绝不再调 vkDestroySurfaceKHR**——见 ①）
//
// 链路已在 win-x64 真机逐环验证（.vkrecon/vkdemo，2026-11-19）：context OK、
// instance 启用 VK_KHR_win32_surface、surface rc=VK_SUCCESS、swapchain OK、
// acquire OK、draw/present 成功、全部释放无崩溃。
//
// 线程亲和：impeller.h 只给 GLES context 立了"仅创建线程"的规矩，Vulkan
// context 无此限制——Dispose 从哪来都合法释放（对照 GL 路径的"策略性泄漏"）。
// Dispose 本身幂等且跨线程只生效一次（Interlocked，L223）；但"任意线程可
// Dispose"只覆盖**有时间顺序**的收尾，不承诺 Dispose 与 BeginFrame 并发安全
// （字段无同步）。帧循环仍按 Avalonia 渲染线程的调用序（TryCreate 与
// BeginFrame 同线程到达）。
// ============================================================================

/// <summary>Vulkan presentation for one window: the per-window Impeller
/// Vulkan context, the external VkSurfaceKHR built from the window's native
/// handle, and the NImpeller swapchain acquired per frame. Mirrors
/// <see cref="ImpellerWindowSurface"/> (GL) — the render target sees both
/// through <see cref="IImpellerWindowPresentation"/>.</summary>
public sealed class ImpellerVulkanWindowSurface : IImpellerWindowPresentation
{
    /// <summary>Full-facts test seam shared with the GL surface: when set,
    /// replaces the platform matrix input wholesale.</summary>
    internal static Func<ImpellerPlatformFacts>? FactsOverrideForTests => ImpellerWindowSurface.FactsOverrideForTests;

    private readonly IPlatformHandle _handle;
    private readonly IntPtr _x11Display; // Linux only; our own X connection
    private readonly IntPtr _metalLayer; // macOS only; the CAMetalLayer we surface through
    private readonly bool _ownsMetalLayer; // AddSublayer/ReplaceAndHost strategies hold one retain
    private IntPtr _surfaceKhr; // owned by the LIVE swapchain (see Dispose)
    private PixelSize _swapchainBuiltFor;
    private ImpellerVulkanSwapchain? _swapchain;
    private bool _presentFailedSinceLastBuild;
    /// <summary>0/1，经 <see cref="System.Threading.Interlocked"/> 置位：Dispose 幂等，
    /// 且两个 owner 跨线程同时收尾时整段释放只跑一次（bool 的 check-then-act 会
    /// 让 swapchain/context 双释放、<see cref="_liveSurfaces"/> 少记一次）。</summary>
    private int _disposed;

    // ---- 车道 D（2026-11-20）：resize 去抖 + device-lost 诚实化 + 生命周期计数 ----

    /// <summary>D-4：resize 滞回状态（见 <see cref="ImpellerVulkanResizePolicy"/>）。</summary>
    private ImpellerVulkanResizePolicy.State _resizeState;

    /// <summary>D-6：连续失败计数（rebuild 失败 / acquire null / present 失败）。
    /// 达到 <see cref="DeviceLostThreshold"/> 即判 device lost——单个失败在拖拽
    /// 中途很正常（surface 尺寸过期），连续失败才是设备级信号。</summary>
    private int _consecutiveFrameFailures;

    /// <summary>连续失败多少帧判 device lost。3 = 一个 NotReady 节奏下约 2-3
    /// 帧的证据窗口：拖拽中间态（重建会成功）不会触发；真丢设备（重建也失败）
    /// 两帧内到阈值。</summary>
    internal const int DeviceLostThreshold = 3;

    private bool _deviceLost;

    /// <summary>D-3 可观测性：进程内活着的 Vulkan 窗口表面数。NImpeller 的
    /// fence_waiter_vk 线程随 ImpellerContext 生灭（每窗口一个 context = 每窗口
    /// 一条烧核线程，空闲 ~673ms CPU/s，selector:129-156 的量测）——这个计数
    /// 让"空闲还在烧核"第一次可以归因（几条 waiter = 几扇窗没关干净）。</summary>
    private static int _liveSurfaces;

    /// <summary>当前进程内活着的 Vulkan 窗口表面数（诊断/测试：窗口关闭应归零，
    /// 否则 fence_waiter 线程与 context 一起残留——见车道 D 报告 §D-3）。</summary>
    public static int LiveSurfaceCount => System.Threading.Volatile.Read(ref _liveSurfaces);

    private ImpellerVulkanWindowSurface(
        ImpellerContext context,
        IPlatformHandle handle,
        IntPtr surfaceKhr,
        IntPtr x11Display,
        IntPtr metalLayer,
        bool ownsMetalLayer,
        ImpellerVulkanSwapchain swapchain,
        PixelSize swapchainBuiltFor)
    {
        Context = context;
        _handle = handle;
        _surfaceKhr = surfaceKhr;
        _x11Display = x11Display;
        _metalLayer = metalLayer;
        _ownsMetalLayer = ownsMetalLayer;
        _swapchain = swapchain;
        _swapchainBuiltFor = swapchainBuiltFor;
        ImpellerContextLifetime.Register(context);
        System.Threading.Interlocked.Increment(ref _liveSurfaces);
    }

    /// <summary>The per-window Impeller Vulkan context (same contract as the
    /// GL surface's).</summary>
    public ImpellerContext Context { get; }

    /// <summary>Always <c>"vulkan"</c> — the swapchain path (diagnostics and
    /// smoke lines read this).</summary>
    public string PresentationKind => "vulkan";

    /// <summary>The VkSurfaceKHR handed to the LIVE swapchain (diagnostics;
    /// ownership note on <see cref="Dispose"/>).</summary>
    public IntPtr SurfaceKhr => System.Threading.Volatile.Read(ref _disposed) != 0 ? IntPtr.Zero : _surfaceKhr;

    /// <summary>D-6：设备是否已判失（latch——只有 Dispose 解除登记；"丢失"在
    /// 本进程内不会自己痊愈，诚实报告给 <see cref="ImpellerDeviceLost"/> 聚合器
    /// → <c>ImpellerRenderInterfaceContext.IsLost</c>）。</summary>
    internal bool IsDeviceLost => _deviceLost;

    /// <summary>Creates the Vulkan presentation for the platform the process
    /// runs on. Every failure returns null with the reason recorded in
    /// <see cref="ImpellerBackendDiagnostics"/> (and the optional sink) —
    /// never a stub surface, never a throw into the render loop.</summary>
    /// <param name="graphicsContext">The window's platform graphics context.
    /// Unused by the Vulkan path (no GL stack involved); accepted for call
    /// symmetry and because the caller may pass either backend's context.</param>
    /// <param name="surfaces">The window's platform surfaces enumerable — the
    /// native handle is found among the <see cref="IPlatformHandle"/> entries
    /// by descriptor (HWND / XID / SurfaceView).</param>
    /// <param name="diagnostic">Optional sink for step-by-step outcomes.</param>
    public static ImpellerVulkanWindowSurface? TryCreate(
        IPlatformGraphicsContext? graphicsContext,
        IEnumerable<object>? surfaces,
        Action<string>? diagnostic = null)
    {
        surfaces ??= Array.Empty<object>();
        try
        {
            return TryCreateCore(surfaces, diagnostic);
        }
        catch (Exception ex)
        {
            diagnostic?.Invoke($"vulkan surface creation threw: {ex.GetType().Name}: {ex.Message}");
            ImpellerBackendDiagnostics.Note("surface-vk", $"threw {ex.GetType().Name}: {ex.Message}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }
    }

    private static ImpellerVulkanWindowSurface? TryCreateCore(IEnumerable<object> surfaces, Action<string>? diag)
    {
        // Platform gate — the Vulkan matrix, not the GL one (Android is
        // Vulkan-only here; native-Wayland windows do not exist in 12.1.1 so
        // the X11/XWayland XID covers every wired Linux window).
        var facts = ImpellerWindowSurface.FactsOverrideForTests is { } factsFn
            ? factsFn()
            : ImpellerPlatformMatrix.CurrentFacts();
        var platform = ImpellerPlatformMatrix.DescribeVulkan(facts);
        if (!platform.IsSupported)
        {
            diag?.Invoke($"vulkan platform not wired: {platform.Describe()}");
            ImpellerBackendDiagnostics.Note("surface-vk", $"platform not wired: {platform.Describe()}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }

        // Handle discovery — pure dispatch on the handle descriptors, so
        // headless tests can pin it without any loader.
        if (!TryFindNativeHandle(surfaces, platform, out var handle, out var handleReason))
        {
            diag?.Invoke($"no Vulkan-capable native handle: {handleReason}");
            ImpellerBackendDiagnostics.Note("surface-vk", $"no native handle: {handleReason}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }

        // Vulkan loader (vkGetInstanceProcAddr) — loaded once per process.
        if (!ImpellerVulkanLibrary.TryLoad(out var loaderReason))
        {
            diag?.Invoke($"Vulkan loader unavailable: {loaderReason}");
            ImpellerBackendDiagnostics.Note("surface-vk", $"loader unavailable: {loaderReason}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }

        // X11: open OUR X connection (Display* is not exposed through the
        // public surface; window IDs are server-global so a second connection
        // to the same server is legal — same pattern as the official bridge).
        var x11Display = IntPtr.Zero;
        if (handle.HandleDescriptor == "XID")
        {
            x11Display = ImpellerVulkanX11.TryOpenDisplay(out var xReason);
            if (x11Display == IntPtr.Zero)
            {
                diag?.Invoke($"XID path needs Xlib: {xReason}");
                ImpellerBackendDiagnostics.Note("surface-vk", $"x11 display unavailable: {xReason}");
                ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
                return null;
            }
        }

        // macOS (lane B): the Vulkan surface needs a CAMetalLayer attached to
        // the NSView; Avalonia's public API stops at the view. Derive/attach
        // the layer ONCE per surface — every resize rebuild reuses the cached
        // pointer (see RebuildSwapchain). The layer outlives individual
        // VkSurfaceKHRs exactly like the HWND/XID do on their platforms.
        var isCocoa = platform.WindowSystem == ImpellerWindowSystem.Cocoa;
        var metalLayer = IntPtr.Zero;
        var ownsMetalLayer = false;
        if (isCocoa)
        {
            if (!ImpellerMacMetalLayer.TryEnsureMetalLayer(
                    handle.Handle, out metalLayer, out var attachStrategy, out var macReason))
            {
                diag?.Invoke($"NSView path needs a CAMetalLayer: {macReason}");
                ImpellerBackendDiagnostics.Note("surface-vk", $"CAMetalLayer unavailable: {macReason}");
                ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
                return null;
            }
            ownsMetalLayer = attachStrategy != ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer;
        }

        // Impeller's own Vulkan instance/device (context creation verified on
        // win-x64 2026-11-17/19; the swapchain chain 2026-11-19). macOS routes
        // to the MoltenVK loader candidates (ImpellerContextFactory's Vulkan
        // path predates this lane and refuses macOS outright). Validation is
        // opt-in via DASHSTUDIO_IMPELLER_VK_VALIDATION=1 (the vkdeep probe
        // cross-checks the layer exists so the request is never silently
        // dropped — see ImpellerVulkanValidation).
        // 失败路径守卫（L152 2026-12-17）：从这里往下是"上下文已建、资源逐个
        // 接手"的中段。显式 null 分支本来就各自清理，但任何**异常**
        // （GetVulkanInfo / SetDrawableSize / TrySyncLayerFrame /
        // VulkanSwapchainCreateNew / DescribePhysicalDevices 都可能抛）此前会
        // 直接穿到 TryCreate 外层 catch：已开的 X 连接、CAMetalLayer retain、
        // Impeller context、VkSurfaceKHR 乃至已建 swapchain 全部泄漏。现在用
        // 一个所有权账本 + finally 逐条理顺：
        //   * 成功路径把所有权交给新对象（keep* 置真、句柄清零）——行为不变；
        //   * 失败/异常路径由 finally 按"谁还归我"恰好释放一次，显式分支只报因。
        // swapchain 一旦建成就拥有 surface（所有权事实 ①，见 Dispose），
        // 所以 finally 里先处置 swapchain、绝不二次手 destroy。
        ImpellerContext? context = null;
        var vkInstance = IntPtr.Zero;
        var createdSurfaceKhr = IntPtr.Zero;
        ImpellerVulkanSwapchain? createdSwapchain = null;
        var swapchainCreateEntered = false; // true 期间：原生创建可能已接手 surface
        var keepDisplay = false;
        var keepLayer = false;
        var keepContext = false;
        try
        {
            var (createdContext, contextDiag) = isCocoa
                ? ImpellerMacMoltenVk.TryCreateContext()
                : ImpellerContextFactory.TryCreateVulkan(ImpellerVulkanValidation.Requested);
            context = createdContext;
            ImpellerVulkanPipelineGate.Diag(
                $"surface: context {(context is null ? "FAILED" : "created")} ({contextDiag})");
            if (context is null)
            {
                diag?.Invoke($"Impeller Vulkan context failed: {contextDiag}");
                ImpellerBackendDiagnostics.Note("surface-vk", $"context failed: {contextDiag}");
                ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
                return null;
            }

            var info = context.GetVulkanInfo();
            ImpellerVulkanPipelineGate.Diag(
                info is null ? "surface: GetVulkanInfo returned null" : "surface: GetVulkanInfo ok");
            if (info is null)
            {
                ImpellerBackendDiagnostics.Note("surface-vk", "GetVulkanInfo returned null (context has no Vulkan device)");
                ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
                return null;
            }
            vkInstance = info.Value.Vk_instance;

            // Size bookkeeping (macOS needs it BEFORE the surface): the handle's
            // reported size equals the surface's live extent at this instant. A
            // 0×0 report is tolerable — the first BeginFrame's rebuild policy
            // re-sizes and re-surfaces from the live scene size before the first
            // acquire, so a size-less initial swapchain is replaced, not trusted.
            var builtFor = (handle as INativePlatformHandleSurface)?.Size ?? default;
            // Android: align the ANativeWindow buffer geometry with the
            // compositor extent before the surface/swapchain exist (best-effort;
            // some devices report a placeholder extent until first layout). The
            // concrete 1×1 swapchain in NImpeller 3.50.0.5 comes from the interop
            // C API's hardcoded ISize::MakeWH(1,1); that is corrected after the
            // swapchain is created by ImpellerAndroidVulkanSwapchainSize.
            var androidGeometry = ImpellerAndroidNativeWindow.TryApplyBuffersGeometry(handle, builtFor);
            if (androidGeometry is not null)
            {
                diag?.Invoke(androidGeometry);
                ImpellerBackendDiagnostics.Note("surface-vk", androidGeometry);
            }
            if (isCocoa)
            {
                // MoltenVK reports the layer's drawableSize as the surface extent:
                // set it (physical pixels) before the surface/swapchain exist.
                // TODO(MAC-VERIFY): M4（canonical，2026-11-21 归并）：
                // drawableSize-before-swapchain 时序真机裁决——MoltenVK 的
                // surface capabilities（currentExtent）读 CAMetalLayer.drawableSize，
                // swapchain 的 imageExtent 在创建时查询；"先设尺寸再建链"是否充分
                // 只能真机证。验证脚本（MoltenVK 机器）：
                //   1) vkdeep 跑通后开真窗口，拖拽边缘 resize——ProbeLog 期望连续
                //      "frame-vk: swapchain (re)built for WxH (surface 0x… recreated)"
                //      行，画面逐帧跟上（无拉伸/黑帧）；
                //   2) 独立交叉检查：设 drawableSize 到 321×247 后建 swapchain，
                //      acquire 的 surface 尺寸（ImpellerVulkanFrame.Size）应为
                //      321×247——若读到旧值即"extent 在创建时未查 drawableSize"，
                //      需在建链后再设一次并重建（失败文本会点名此 TODO）。
                ImpellerMacMetalLayer.SetDrawableSize(metalLayer, builtFor.Width, builtFor.Height);
                // Best-effort on-screen placement (bounds→frame copy; contents
                // scale unknown here so it is left untouched). Never fatal — see
                // ImpellerMacMetalLayer.TrySyncLayerFrame.
                ImpellerMacMetalLayer.TrySyncLayerFrame(handle.Handle, metalLayer, 0);
            }

            // VkSurfaceKHR from the WINDOW's handle (macOS: from the DERIVED
            // CAMetalLayer), created against Impeller's instance (cross-instance
            // surfaces are undefined per spec).
            var surfaceNativeHandle = isCocoa ? metalLayer : handle.Handle;
            ImpellerVulkanPipelineGate.Diag(
                $"surface: creating VkSurfaceKHR ({handle.HandleDescriptor})");
            if (!ImpellerVulkanNative.TryCreateSurfaceKHR(
                    info.Value.Vk_instance, handle.HandleDescriptor, surfaceNativeHandle, x11Display,
                    name => ImpellerVulkanLibrary.GetProcAddress(info.Value.Vk_instance, name),
                    out createdSurfaceKhr, out var surfaceReason))
            {
                ImpellerVulkanPipelineGate.Diag($"surface: VkSurfaceKHR failed ({surfaceReason})");
                ImpellerBackendDiagnostics.Note("surface-vk",
                    $"VkSurfaceKHR failed ({handle.HandleDescriptor}): {surfaceReason}");
                ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
                return null;
            }
            ImpellerVulkanPipelineGate.Diag($"surface: VkSurfaceKHR ok (0x{createdSurfaceKhr:X})");

            // The swapchain (Impeller draws into it; it has no size query, so the
            // rebuild policy below owns resize). From here on the swapchain owns
            // the surface — see Dispose for the ownership contract.
            swapchainCreateEntered = true;
            ImpellerVulkanPipelineGate.Diag("surface: creating Vulkan swapchain");
            ImpellerVulkanStateShim.SetExpectedExtent(builtFor.Width, builtFor.Height);
            try
            {
                createdSwapchain = context.VulkanSwapchainCreateNew(createdSurfaceKhr);
            }
            catch (Exception ex) when (ExceptionProvesSurfaceNotConsumed(ex))
            {
                // 异常可证发生在原生调用之前（见 ExceptionProvesSurfaceNotConsumed）：
                // surface 从未交给原生代码，finally 可以安全销毁它。
                swapchainCreateEntered = false;
                throw;
            }
            swapchainCreateEntered = false;
            if (createdSwapchain is null)
            {
                ImpellerVulkanPipelineGate.Diag("surface: VulkanSwapchainCreateNew returned null");
                // Null means the interop handle was never even created (native
                // failures return a non-null BROKEN wrapper whose acquire yields
                // null) — the surface was not consumed, so destroying it is safe.
                // finally 按"无 swapchain + 有 surface"做这一次销毁。
                ImpellerBackendDiagnostics.Note("surface-vk",
                    $"VulkanSwapchainCreateNew returned null at surface 0x{createdSurfaceKhr:X}");
                ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
                return null;
            }
            ImpellerVulkanPipelineGate.Diag("surface: swapchain ok");
            ImpellerAndroidVulkanSwapchainSize.TryApply(createdSwapchain, builtFor);

            ImpellerBackendDiagnostics.Note("surface-vk",
                $"created ({platform.Title}, {handle.HandleDescriptor} 0x{surfaceNativeHandle:X}, " +
                $"surface=0x{createdSurfaceKhr:X}, built for {builtFor.Width}x{builtFor.Height}, " +
                $"devices={ImpellerVulkanNative.DescribePhysicalDevices(info.Value.Vk_instance)})");
            var result = new ImpellerVulkanWindowSurface(
                context, handle, createdSurfaceKhr, x11Display, metalLayer, ownsMetalLayer, createdSwapchain, builtFor);
            // 所有权已归新对象：账本作废，finally 不再释放任何东西。
            keepDisplay = keepLayer = keepContext = true;
            createdSwapchain = null;
            createdSurfaceKhr = IntPtr.Zero;
            return result;
        }
        catch (Exception ex)
        {
            diag?.Invoke($"vulkan surface creation threw mid-chain: {ex.GetType().Name}: {ex.Message}");
            ImpellerBackendDiagnostics.Note("surface-vk", $"threw mid-chain: {ex.GetType().Name}: {ex.Message}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }
        finally
        {
            if (createdSwapchain is not null)
            {
                // swapchain 处置连带消费 surface（所有权事实 ①）：
                // 先处置它，surface 就绝不再手 destroy。
                try { createdSwapchain.Dispose(); } catch { /* 尽力而为：失败不掩盖主结果 */ }
                createdSurfaceKhr = IntPtr.Zero;
            }
            else if (createdSurfaceKhr != IntPtr.Zero)
            {
                if (swapchainCreateEntered)
                {
                    // VulkanSwapchainCreateNew **抛异常**且异常不能证明发生在原生
                    // 调用之前（null 契约只覆盖"返回 null"；可证的那几类在调用点
                    // 已把标记清掉，见 ExceptionProvesSurfaceNotConsumed）——
                    // 宁漏一个句柄也不冒 double destroy 的 fail-fast 风险，如实记一行。
                    ImpellerBackendDiagnostics.Note("surface-vk",
                        $"abandoning VkSurfaceKHR 0x{createdSurfaceKhr:X} after an exception at swapchain creation " +
                        "(cannot prove it was not consumed)");
                }
                else if (vkInstance != IntPtr.Zero)
                {
                    try { ImpellerVulkanNative.DestroySurfaceKHR(vkInstance, createdSurfaceKhr); }
                    catch { /* 尽力而为：失败不掩盖主结果 */ }
                }
            }

            if (!keepDisplay)
            {
                try { ImpellerVulkanX11.CloseDisplay(x11Display); } catch { /* 尽力而为 */ }
            }
            if (!keepLayer && ownsMetalLayer)
            {
                try { ImpellerMacMetalLayer.Release(metalLayer); } catch { /* 尽力而为 */ }
            }
            if (!keepContext && context is not null)
            {
                try { context.Dispose(); } catch { /* 尽力而为 */ }
            }
        }
    }

    /// <summary>Pure handle dispatch: finds the window's native handle among
    /// the platform surfaces by descriptor, per the Vulkan matrix's window
    /// system. Headless-testable — no loader, no GPU.
    /// <para>2026-11-19 WSL2 真机修正：Wayland **会话**（WSLg 默认）下
    /// Avalonia 的窗口仍是 X11/XWayland 窗口，句柄描述符同样是 "XID"
    /// （X11Window.SurfacePlatformHandle，12.1.1 唯一的 X11 IPlatformHandle
    /// 实现——反射实证）——旧代码按会话把 Wayland 分派到"无桥"，窗口级创建
    /// 失败而探针（自身按 Wayland→XID 分派）在同一台机器全过。描述符按
    /// **窗口系统的真实窗口**取，不按会话。</para></summary>
    public static bool TryFindNativeHandle(
        IEnumerable<object> surfaces, ImpellerPlatformInfo platform,
        out IPlatformHandle handle, out string reason)
    {
        handle = null!;
        reason = "";
        var candidates = surfaces.OfType<IPlatformHandle>().ToList();
        if (candidates.Count == 0)
        {
            reason = "no IPlatformHandle among the window surfaces — the windowing platform did not expose its native handle";
            return false;
        }

        var wanted = ImpellerVulkanNative.DescriptorFor(platform.WindowSystem);
        // (The ONE dispatch table — shared with the deep probe so the window
        // path and the probe can never disagree. Wayland SESSIONS dispatch to
        // XID and, since lane B, Cocoa dispatches to "NSView"; see
        // ImpellerVulkanNative.DescriptorFor for the per-descriptor facts.)
        if (wanted.Length == 0)
        {
            reason = $"window system {platform.WindowSystem} has no Vulkan surface bridge";
            return false;
        }

        var found = candidates.FirstOrDefault(h => h.HandleDescriptor == wanted);
        if (found is null)
        {
            reason = $"no handle with descriptor '{wanted}' (saw: " +
                     string.Join(", ", candidates.Select(h => h.HandleDescriptor).Distinct()) + ")";
            return false;
        }
        handle = found;
        if (handle.Handle == IntPtr.Zero)
        {
            reason = $"handle '{handle.HandleDescriptor}' is null (surface not created yet?)";
            return false;
        }
        return true;
    }

    /// <summary>Pure rebuild policy for the size-less swapchain API: rebuild
    /// when the frame size differs from the size the live swapchain was built
    /// for (zero sizes never trigger — there is nothing to draw into).
    /// Testable without a GPU.</summary>
    public static bool NeedsSwapchainRebuild(PixelSize builtFor, PixelSize frameSize)
        => frameSize.Width > 0 && frameSize.Height > 0 && builtFor != frameSize;

    /// <summary>Per-frame Vulkan path: rebuild the swapchain when the scene
    /// size changed (D-4: debounced by <see cref="ImpellerVulkanResizePolicy"/>
    /// — a drag no longer rebuilds surface+swapchain for every intermediate
    /// size), then acquire the next surface. Disposing the returned frame
    /// presents. Returning null means "no frame this time" (the caller reports
    /// NotReady, never a stub).</summary>
    public IImpellerFrame? BeginFrame(in RenderTargetSceneInfo sceneInfo)
    {
        ObjectDisposedException.ThrowIf(System.Threading.Volatile.Read(ref _disposed) != 0, this);
        var rebuild = ImpellerVulkanResizePolicy.ShouldRebuildNow(
            hasSwapchain: _swapchain is not null,
            presentFailedSinceLastBuild: _presentFailedSinceLastBuild,
            builtFor: _swapchainBuiltFor,
            frameSize: sceneInfo.Size,
            current: _resizeState,
            stableFramesRequired: ImpellerVulkanResizePolicy.StableFrames);
        _resizeState = rebuild.Next;
        switch (rebuild.Decision)
        {
            case ImpellerVulkanResizePolicy.Decision.Defer:
                // D-4 去抖窗口：本轮 NotReady（不 acquire——旧尺寸链上画新尺寸
                // 场景会被裁/拉伸，今天的行为也是先重建再画，这里只是把重建
                // 推迟到尺寸稳定）。compositor 对 NotReady 的处理就是不画。
                return null;
            case ImpellerVulkanResizePolicy.Decision.RebuildNow:
                if (!RebuildSwapchain(sceneInfo.Size, out _))
                {
                    NoteFrameFailure("swapchain rebuild failed");
                    return null;
                }

                break;
        }

        ImpellerSurface? surface;
        try
        {
            surface = _swapchain!.AcquireNextSurfaceNew();
        }
        catch (Exception ex)
        {
            // 异常路径与 null 分支同一记账（L223）：驱动在设备丢失时抛而不是
            // 空返，此前异常绕过失败计数，device-lost 永远到不了阈值；并发
            // Dispose 把 _swapchain 置空时的 NRE 也在这里收敛成 NotReady。
            ImpellerBackendDiagnostics.Note("frame-vk",
                $"AcquireNextSurfaceNew threw {ex.GetType().Name}: {ex.Message} at {sceneInfo.Size.Width}x{sceneInfo.Size.Height}");
            NoteFrameFailure($"acquire threw {ex.GetType().Name}");
            return null;
        }

        if (surface is null)
        {
            ImpellerBackendDiagnostics.Note("frame-vk",
                $"AcquireNextSurfaceNew returned null at {sceneInfo.Size.Width}x{sceneInfo.Size.Height}");
            // 0×0 场景（最小化）的 acquire 空返不算 device-lost 证据——那是
            // "没有可画的东西"，不是"设备不回答"；只有真实尺寸下的连续失败
            // 才升级（否则最小化窗口的 null 风暴 3 帧就误报丢失）。
            if (sceneInfo.Size.Width > 0 && sceneInfo.Size.Height > 0)
                NoteFrameFailure("acquire returned null");
            return null;
        }

        _consecutiveFrameFailures = 0; // a frame made it through: the device answers
        return new ImpellerVulkanFrame(surface, sceneInfo.Size, sceneInfo.Scaling, this);
    }

    /// <summary>D-6 失败记账：单次失败不计较（拖拽中途很正常），连续
    /// <see cref="DeviceLostThreshold"/> 次即 latch device lost 并上报聚合器。</summary>
    private void NoteFrameFailure(string what)
    {
        if (++_consecutiveFrameFailures < DeviceLostThreshold || _deviceLost)
            return;

        _deviceLost = true;
        ImpellerDeviceLost.ReportPresentationLost(this);
        ImpellerBackendDiagnostics.Note("frame-vk",
            $"device presumed LOST after {_consecutiveFrameFailures} consecutive failures (last: {what}) — " +
            "IsLost now reports true via ImpellerRenderInterface.DeviceLostHook");
    }

    private bool RebuildSwapchain(PixelSize size, out string reason)
    {
        _presentFailedSinceLastBuild = false;
        // 注：失败计数不在这里清——清零只发生在"整帧走通"（BeginFrame 末尾的
        // 成功 acquire）。重建入口清零会把"present 失败(1) → 重建失败(2) →
        // 重建失败(3)"错记成 1,1,2，device lost 永远到不了阈值。
        // Ownership fact ①: disposing the swapchain CONSUMES its VkSurfaceKHR.
        try { _swapchain?.Dispose(); }
        catch (Exception ex)
        {
            // L291：旧链处置失败时异常此前会绕过 BeginFrame 的 NoteFrameFailure
            // 记账，且 _swapchain 仍指向半释放对象。现在收敛：记诊断、绝不
            // 再引用它（宁可漏一个句柄，也不冒 double destroy 的 fail-fast）。
            ImpellerBackendDiagnostics.Note("frame-vk",
                $"old swapchain dispose threw {ex.GetType().Name}: {ex.Message} → abandoning it (surface stays consumed)");
        }
        finally
        {
            _swapchain = null;
        }

        // Ownership fact ②: the old surface is gone with it — build a FRESH
        // VkSurfaceKHR from the still-live window handle (verified in
        // .vkrecon/vkprobe 2026-11-19: same-HWND re-surface + re-swapchain +
        // acquire + draw + present all clean when the window is alive). macOS
        // replays that fact against the SAME cached CAMetalLayer — the layer
        // is the window-equivalent there and outlives every swapchain.
        var isCocoa = _handle.HandleDescriptor == "NSView";
        if (isCocoa)
        {
            // drawableSize IS the surface extent on MoltenVK: move it to the
            // scene's physical pixels BEFORE the new surface/swapchain, or
            // the swapchain would be sized from the previous frame.
            if (!ImpellerMacMetalLayer.SetDrawableSize(_metalLayer, size.Width, size.Height))
            {
                reason = "CAMetalLayer drawableSize sync failed during the rebuild";
                ImpellerBackendDiagnostics.Note("frame-vk",
                    $"swapchain rebuild FAILED at {size.Width}x{size.Height}: {reason}");
                return false;
            }
        }

        var info = Context.GetVulkanInfo();
        string surfaceReason = "";
        var surfaceNativeHandle = isCocoa ? _metalLayer : _handle.Handle;
        var androidGeometry = ImpellerAndroidNativeWindow.TryApplyBuffersGeometry(_handle, size);
        if (androidGeometry is not null)
            ImpellerBackendDiagnostics.Note("frame-vk", androidGeometry);
        if (info is null
            || !ImpellerVulkanNative.TryCreateSurfaceKHR(
                info.Value.Vk_instance, _handle.HandleDescriptor, surfaceNativeHandle, _x11Display,
                name => ImpellerVulkanLibrary.GetProcAddress(info.Value.Vk_instance, name),
                out _surfaceKhr, out surfaceReason))
        {
            _surfaceKhr = IntPtr.Zero;
            reason = "VkSurfaceKHR rebuild failed from the window handle" +
                (info is null ? " (GetVulkanInfo null)" : $": {surfaceReason}");
            ImpellerBackendDiagnostics.Note("frame-vk",
                $"swapchain rebuild FAILED at {size.Width}x{size.Height}: {reason}");
            return false;
        }

        ImpellerVulkanSwapchain? rebuilt;
        try
        {
            rebuilt = Context.VulkanSwapchainCreateNew(_surfaceKhr);
        }
        catch (Exception ex)
        {
            // L223：与首建（TryCreateCore）同一所有权判定
            // （ExceptionProvesSurfaceNotConsumed）——异常时刚建的 surface 要么
            // 可证未被接手（安全销毁），要么归属不明（放弃，绝不 double destroy）。
            var provable = ExceptionProvesSurfaceNotConsumed(ex);
            reason = $"VulkanSwapchainCreateNew threw {ex.GetType().Name}" +
                (provable
                    ? " (provably before the native call)"
                    : " (cannot prove the surface was not consumed)");
            ImpellerBackendDiagnostics.Note("frame-vk",
                $"swapchain rebuild FAILED at {size.Width}x{size.Height} (surface 0x{_surfaceKhr:X}): {reason}");
            if (provable)
            {
                try { ImpellerVulkanNative.DestroySurfaceKHR(info!.Value.Vk_instance, _surfaceKhr); }
                catch { /* 尽力而为：失败不掩盖主结果 */ }
            }

            // 无论可证与否都不再持有这个句柄：可证时已销毁；不可证时它可能归
            // 一个拿不回来的 swapchain 所有，留着只会诱使未来代码误销毁。
            _surfaceKhr = IntPtr.Zero;
            return false;
        }

        if (rebuilt is null)
        {
            // 2026-11-21 生命周期审计修正：重建路径上刚建的 surface 还没被
            // 任何 swapchain 消费——正是 DestroySurfaceKHR 的安全情形（首建
            // 路径早已这么做）；旧代码在这里直接 return，泄露一个 VkSurfaceKHR
            // 句柄（每次"重建成功一半"漏一个）。所有权契约不变：swapchain
            // Dispose 连带消费 surface，那条路永远不手 destroy。
            reason = "VulkanSwapchainCreateNew returned null during (re)build";
            ImpellerBackendDiagnostics.Note("frame-vk",
                $"swapchain rebuild FAILED at {size.Width}x{size.Height} (surface 0x{_surfaceKhr:X} recreated, unconsumed — destroying it)");
            // L291：销毁失败不得绕过失败记账（BeginFrame 的 NoteFrameFailure），
            // 也不得把句柄留在字段里诱使未来代码再销毁一次。
            try { ImpellerVulkanNative.DestroySurfaceKHR(info!.Value.Vk_instance, _surfaceKhr); }
            catch (Exception ex)
            {
                ImpellerBackendDiagnostics.Note("frame-vk",
                    $"VkSurfaceKHR destroy threw {ex.GetType().Name}: {ex.Message} → handle dropped anyway");
            }
            finally
            {
                _surfaceKhr = IntPtr.Zero;
            }

            return false;
        }
        _swapchain = rebuilt;
        ImpellerAndroidVulkanSwapchainSize.TryApply(rebuilt, size);
        _swapchainBuiltFor = size;
        reason = "";
        ImpellerBackendDiagnostics.Note("frame-vk",
            $"swapchain (re)built for {size.Width}x{size.Height} (surface 0x{_surfaceKhr:X} recreated)");
        return true;
    }

    /// <summary>Called by the frame when a present failed: the swapchain is
    /// suspect, so the next frame rebuilds it instead of acquiring from a
    /// possibly-broken chain. The surface KHR stays valid across rebuilds.
    /// D-6: present failures also feed the consecutive-failure counter — a
    /// rebuild that then succeeds clears it (transient resize glitch), one
    /// that keeps failing escalates to device-lost.</summary>
    internal void NotePresentFailure(int result)
    {
        _presentFailedSinceLastBuild = true;
        ImpellerBackendDiagnostics.Note("frame-vk", $"Present returned {result} (0=false) — swapchain rebuild queued");
        NoteFrameFailure($"present returned {result}");
    }

    /// <summary>L291：present 抛异常（而不是返回失败码）时的同一记账入口——
    /// 此前异常路径既不进 device-lost 账本，也跳过帧 surface 的释放。</summary>
    internal void NotePresentFailureThrew(Exception ex)
    {
        _presentFailedSinceLastBuild = true;
        ImpellerBackendDiagnostics.Note("frame-vk",
            $"Present threw {ex.GetType().Name}: {ex.Message} — swapchain rebuild queued");
        NoteFrameFailure($"present threw {ex.GetType().Name}");
    }

    /// <summary>Vulkan has no GLES-style thread affinity (impeller.h binds
    /// only the GL context to its creation thread), so disposal from any
    /// thread is legitimate — the policy function exists so tests pin the
    /// CONTRAST with the GL surface's deliberate-leak rule.</summary>
    internal static bool ShouldLeakContextOnDispose(int creatorThreadId, int currentThreadId) => false;

    /// <summary>所有权证明（L189 2026-12-17）：在 swapchain 创建抛异常时，
    /// 这个异常是否**可证发生在原生调用之前**（= VkSurfaceKHR 从未交给原生
    /// 代码，销毁它是安全的）。只对下列类型为真，其余一律保守放弃。
    /// <para>
    /// 证明来源（NImpeller 3.50.0.1，反编译
    /// <c>ImpellerContext.VulkanSwapchainCreateNew</c> 与生成的
    /// <c>UnsafeNativeMethods.ImpellerVulkanSwapchainCreateNew</c>）：
    /// 托管体是 <c>var h = UnsafeNativeMethods.ImpellerVulkanSwapchainCreateNew(_handle, surface);
    /// if (h.IsInvalid) { h.Dispose(); return null; } return new ImpellerVulkanSwapchain(h);</c>，
    /// 生成的 P/Invoke 是 <c>LibraryImport("impeller")</c> +
    /// <c>CallConvStdcall</c>：先编组 context 的 SafeHandle
    /// （<c>ManagedToUnmanagedIn.FromManaged</c>），再调原生
    /// <c>ImpellerVulkanSwapchainCreateNew</c>，最后把返回句柄物化成
    /// SafeHandle（<c>FromUnmanaged</c> / <c>ToManaged</c>）。调用约定
    /// （stdcall）只影响栈清理，不改变所有权；关键是**原生 C 函数不可能抛出
    /// 托管异常**，所以：
    /// </para>
    /// <list type="bullet">
    /// <item><see cref="DllNotFoundException"/> / <see cref="EntryPointNotFoundException"/> /
    /// <see cref="BadImageFormatException"/> / <see cref="MarshalDirectiveException"/>
    /// ——P/Invoke 绑定失败，必然发生在入口调用之前；</item>
    /// <item><see cref="ObjectDisposedException"/>——只可能来自
    /// <c>FromManaged</c> 对已关闭 SafeHandle 的编组（<c>DangerousAddRef</c>）。
    /// 本调用点的 context 是刚创建、尚未发布给任何其它线程的局部对象
    /// （<see cref="TryCreateCore"/>），没有并发 Dispose，因此该异常也必然
    /// 在原生调用之前；</item>
    /// <item>其余类型（<see cref="OutOfMemoryException"/> 来自物化返回的
    /// SafeHandle、类型加载失败等）**可能**在原生调用返回活 swapchain 之后
    /// 才发生——那时 surface 已被 swapchain 接手，销毁它就是 double destroy
    /// （进程 fail-fast）。这些一律放弃，宁可漏一个句柄。</item>
    /// </list>
    /// </summary>
    internal static bool ExceptionProvesSurfaceNotConsumed(Exception ex)
        => ex is ObjectDisposedException
            or DllNotFoundException
            or EntryPointNotFoundException
            or BadImageFormatException
            or MarshalDirectiveException;

    public void Dispose()
    {
        // 幂等且跨线程只生效一次（L223）：impeller.h 只把 GLES context 绑到
        // 创建线程，Vulkan context 的释放没有线程限制度，但 bool 的
        // check-then-act 在两个 owner 同时收尾时会让整段释放跑两遍
        // （swapchain/context 双释放、_liveSurfaces 少记一次）。
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        // Ownership contract (verified 2026-11-19, .vkrecon/vkprobe): the
        // swapchain Dispose CONSUMES its VkSurfaceKHR — calling
        // vkDestroySurfaceKHR afterwards double-destroys and kill-fasts the
        // process (coreclr 0xC0000409). So: dispose the swapchain and touch
        // the surface handle NO MORE.
        try
        {
            _swapchain?.Dispose();
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("surface-vk",
                $"swapchain dispose threw {ex.GetType().Name}: {ex.Message} → contained (surface stays consumed)");
        }
        finally
        {
            _swapchain = null;
            _surfaceKhr = IntPtr.Zero;
        }

        if (_x11Display != IntPtr.Zero)
        {
            try { ImpellerVulkanX11.CloseDisplay(_x11Display); }
            catch (Exception ex)
            {
                ImpellerBackendDiagnostics.Note("surface-vk",
                    $"XCloseDisplay threw {ex.GetType().Name}: {ex.Message} → contained");
            }
        }
        // macOS: drop OUR retain on the CAMetalLayer ([CAMetalLayer new]'s +1).
        // The view (ReplaceAndHost) or its host layer (AddSublayer) holds
        // their own retains, so the layer lives exactly as long as the view.
        if (_ownsMetalLayer)
        {
            try { ImpellerMacMetalLayer.Release(_metalLayer); }
            catch (Exception ex)
            {
                ImpellerBackendDiagnostics.Note("surface-vk",
                    $"CAMetalLayer release threw {ex.GetType().Name}: {ex.Message} → contained");
            }
        }

        // Evict per-context GPU bookkeeping BEFORE the context goes away.
        // 订阅者抛异常不得阻止 context 释放（否则整个 Impeller context 与
        // fence_waiter 线程一起泄漏）。
        try
        {
            ImpellerContextLifetime.NotifyDisposing(Context);
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("surface-vk",
                $"context-disposing subscriber threw {ex.GetType().Name}: {ex.Message} → contained (context still disposed)");
        }

        try
        {
            Context.Dispose();
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("surface-vk",
                $"context dispose threw {ex.GetType().Name}: {ex.Message} → contained");
        }
        finally
        {
            // 车道 D：解除 device-lost 聚合并归还生命周期计数（fence_waiter_vk 线程
            // 随 context 析构而终止——这个计数归零就是"没有残留烧核线程"的证据）。
            ImpellerDeviceLost.Withdraw(this);
            System.Threading.Interlocked.Decrement(ref _liveSurfaces);
        }
    }
}

/// <summary>
/// D-4：Vulkan resize 去抖的纯决策函数（headless 可测，零 GPU）。
///
/// 为什么去抖：swapchain API 无尺寸查询，尺寸变化 = **重建 surface + swapchain**
/// （所有权事实迫使重建 surface，无法只重建 chain，见主类注释）——拖拽时每个
/// 中间尺寸都是一次 vkCreate&lt;平台&gt;SurfaceKHR + vkCreateSwapchainKHR + 若干
/// 分配，60Hz 下每秒最多 60 次全量重建。滞回策略：新尺寸**连续 K 帧**出现才
/// 重建，期间 BeginFrame 返回 null（compositor 走 NotReady 等待——它对
/// null 的处理就是本轮不画，见 ImpellerWindowRenderTarget.CreateDrawingContext
/// 的 RenderTargetNotReadyException 分支）。K=2 = 每个尺寸步进最多丢 1 帧
/// （60Hz 下 ≈16ms，肉眼不可见）。
///
/// 新鲜度上限（<see cref="MaxDeferStreak"/>）：连续 Defer 超过 6 帧（≈100ms
/// @60Hz）就**无论稳定与否**按当前帧尺寸重建一次——否则"拖拽中每帧尺寸都
/// 不同"的病态流会让画面整个拖拽期间停在旧尺寸上被 DWM 拉伸。上限把拖拽
/// 期间的重建率封顶到 ~1/6 帧（60Hz 下 10 次/秒），同时保证步进式 resize
/// 仍只付 1 帧延迟。
///
/// 不去抖的例外（按优先级）：
///   1. 没有 swapchain（首建）——立即；
///   2. present 失败过——立即（任务书 D-4 契约：present-failure 重建不受去抖
///      影响，损坏的链不能等）；
///   3. builtFor 为 0×0（车道 B 的 macOS 初始尺寸不明链）——立即（首帧上屏
///      不该多等一帧）；
///   4. frameSize 为 0×0 或等于 builtFor——不动（也复位滞回状态）。
/// </summary>
internal static class ImpellerVulkanResizePolicy
{
    /// <summary>新尺寸连续出现多少帧才重建。2 = 尺寸步进最多丢 1 帧。</summary>
    public const int DefaultStableFrames = 2;

    /// <summary>连续 Defer 的帧数上限：超过即按当前尺寸强制重建（新鲜度阀）。</summary>
    public const int MaxDeferStreak = 6;

    /// <summary>测试可调（用例里改回 DefaultStableFrames）。</summary>
    internal static int StableFrames { get; set; } = DefaultStableFrames;

    /// <summary>滞回状态：候选尺寸 + 已连续出现帧数 + 连续 Defer 总数。
    /// default = 无候选。</summary>
    internal readonly record struct State(PixelSize PendingSize, int StableFrames, int DeferStreak);

    internal enum Decision
    {
        /// <summary>不动（尺寸没变/无效），滞回状态复位。</summary>
        NoAction,

        /// <summary>立即重建（首建/present 失败/初始 0×0 修正/候选已稳定 K 帧/
        /// Defer 超过新鲜度上限）。</summary>
        RebuildNow,

        /// <summary>本轮 NotReady（候选尺寸还不够稳定），滞回状态推进。</summary>
        Defer,
    }

    internal readonly record struct Outcome(Decision Decision, State Next);

    /// <summary>纯决策：BeginFrame 的重建判定全部在这里，输入输出皆值类型。</summary>
    internal static Outcome ShouldRebuildNow(
        bool hasSwapchain,
        bool presentFailedSinceLastBuild,
        PixelSize builtFor,
        PixelSize frameSize,
        State current,
        int stableFramesRequired)
    {
        // 例外 1 + 例外 2：尚无链或 present 失败——立即重建，滞回复位。
        if (!hasSwapchain || presentFailedSinceLastBuild)
            return new Outcome(Decision.RebuildNow, default);

        if (frameSize.Width <= 0 || frameSize.Height <= 0 || builtFor == frameSize)
            return new Outcome(Decision.NoAction, default);

        // 例外 3：初始尺寸不明（0×0 链）——第一次真实尺寸立即跟上。
        if (builtFor.Width <= 0 || builtFor.Height <= 0)
            return new Outcome(Decision.RebuildNow, default);

        // 新鲜度阀：拖拽中每帧都换尺寸的病态流，Defer 累计超限就强制重建。
        var deferStreak = current.DeferStreak + 1;
        if (deferStreak > MaxDeferStreak)
            return new Outcome(Decision.RebuildNow, default);

        if (current.PendingSize != frameSize)
        {
            var first = new State(frameSize, 1, deferStreak);
            return stableFramesRequired <= 1
                ? new Outcome(Decision.RebuildNow, default)
                : new Outcome(Decision.Defer, first);
        }

        var advanced = new State(frameSize, current.StableFrames + 1, deferStreak);
        return advanced.StableFrames >= stableFramesRequired
            ? new Outcome(Decision.RebuildNow, default)
            : new Outcome(Decision.Defer, advanced);
    }
}

/// <summary>One Vulkan frame: the acquired swapchain surface, presented when
/// the frame is disposed (DrawDisplayList happens through
/// <see cref="IImpellerFrame.Surface"/> while the lease is open).</summary>
public sealed class ImpellerVulkanFrame : IImpellerFrame
{
    private readonly ImpellerVulkanWindowSurface _owner;
    private ImpellerSurface? _surface;
    /// <summary>0/1，Interlocked 置位：两个 owner（绘制回调与陈旧租约释放）可能
    /// 收尾同一帧，present+surface 释放必须恰好一次。</summary>
    private int _disposed;
    /// <summary>L335：Present 返回 0 才置真。非零返回是失败（已记入 device-lost
    /// 账本），不得被上层记成"租约已归还"；抛异常时同样保持 false。</summary>
    private bool _presentSucceeded;

    internal ImpellerVulkanFrame(ImpellerSurface surface, PixelSize size, double scaling, ImpellerVulkanWindowSurface owner)
    {
        _surface = surface;
        _owner = owner;
        Size = size;
        Scaling = scaling;
        IsYFlipped = false; // Vulkan swapchains are top-down; no flip wrapper needed
    }

    /// <inheritdoc/>
    public ImpellerSurface Surface => _surface ?? throw new ObjectDisposedException(nameof(ImpellerVulkanFrame));

    /// <inheritdoc/>
    public PixelSize Size { get; }

    /// <inheritdoc/>
    public double Scaling { get; }

    /// <inheritdoc/>
    public bool IsYFlipped { get; }

    /// <inheritdoc/>
    public bool PresentSucceeded => _presentSucceeded;

    /// <summary>Presents the frame, then releases the surface. Idempotent by
    /// the same contract as <see cref="ImpellerFrame"/> (two owners dispose:
    /// the drawing-context callback and the render target's stale-lease
    /// release).</summary>
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        var surface = _surface;
        _surface = null;
        if (surface is null)
            return;
        int presented;
        try
        {
            presented = surface.Present();
        }
        catch (Exception ex)
        {
            // L291：present 抛异常时此前 surface.Dispose 被跳过（原生 surface 泄漏），
            // 失败也不进 device-lost 账本。记账后照旧上抛（渲染目标的 present
            // 回调把它收敛成 NotReady），surface 由 finally 释放。
            _owner.NotePresentFailureThrew(ex);
            throw;
        }
        finally
        {
            try { surface.Dispose(); }
            catch (Exception ex)
            {
                // 释放失败不掩盖 present 的结论（异常已在 catch 里记过账）。
                ImpellerBackendDiagnostics.Note("frame-vk",
                    $"frame surface dispose threw {ex.GetType().Name}: {ex.Message} → contained");
            }
        }

        if (presented == 0)
        {
            // L335：0 = 失败（本仓约定：ImpellerSurface.Present 非零为成功，
            // 见 ImpellerRenderBackendSelector/ImpellerVulkanProbe 的
            // `Present() != 0` 与 NotePresentFailure 的 "(0=false)"）。失败照旧
            // 进 device-lost 账本，且 PresentSucceeded 保持 false——否则渲染
            // 目标会把这个失败帧记成"租约已归还"并计入帧统计。
            _owner.NotePresentFailure(presented);
        }
        else
        {
            _presentSucceeded = true;
            if (!_firstPresentResultNoted)
            {
                _firstPresentResultNoted = true;
                // 2026-12-20 Android 真机取证：成功路径此前不记返回码，
                // Android 黑屏时无法判断 Present 到底返回了什么。只记第一帧。
                ImpellerBackendDiagnostics.Note("frame-vk",
                    $"first present returned {presented} (non-zero = success by this repo's convention)");
            }
        }
    }

    private bool _firstPresentResultNoted;
}
