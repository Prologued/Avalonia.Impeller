namespace Avalonia.Impeller.Platform;

// ============================================================================
// CAMetalLayer 来源（车道 B）——把 Avalonia 暴露的 NSView 变成
// vkCreateMetalSurfaceEXT 需要的 CAMetalLayer*。
//
// 历史（三断之一）：Avalonia 12.1.1 公开 API 只给 NSView/MTLTexture，不给
// CAMetalLayer/Drawable（2026-11-19 IL 核实：整个 Avalonia 包系无
// CAMetalDrawable/nextDrawable 字面量）。本文件绕开"等上游暴露"：自己经
// ObjC runtime 在 NSView 上挂一个 CAMetalLayer，把 layer 指针交给
// VK_EXT_metal_surface。
//
// 能力门控（车道纪律：非 macOS 本路径**完全不激活**）：
//   * 运行期：每个公开入口第一行 OperatingSystem.IsMacOS()——非 macOS 返回
//     false + 原因，绝不触达 DllImport（libobjc.dylib 懒加载，不调不炸）；
//   * 平台矩阵：macOS Vulkan 行只声明"按探针实况"——探针（真 loader/真
//     context/真 layer）失败则整个 Vulkan 阶梯回落，本类的门只是第二道；
//   * 编译期：无任何平台检查（Windows 可编译，见 ImpellerMacInterop）。
//
// 挂载策略（任务书"sublayer 或 layer 替换两案，真机裁决"→ 运行期按视图
// 实况三选一，纯决策函数可测）：
//   ReuseHostMetalLayer —— 视图已有 CAMetalLayer（谁先挂的不重要）→ 直接用；
//   AddSublayer         —— 视图已有非 Metal 的 backing layer → 加子层
//                          （不夺别人的层，AppKit 布局不参与）；
//   ReplaceAndHost      —— 裸视图 → setLayer(我们的) + setWantsLayer(YES)
//                          （layer-hosting；AppKit 不代管 frame——见 SyncLayerFrame）。
// TODO(MAC-VERIFY): M2（canonical，2026-11-21 归并）：Avalonia.Native 的
// contentView 实际呈现哪种形态（layer-backed 与否、backing layer 是否已是
// CAMetalLayer）、以及哪种策略能真的上屏，只能真机裁决；诊断行
// "mac-metal-layer: attach strategy …" 记录每次的实况。验证脚本：
//   1) AVALONIA_IMPELLER_RENDERER=impeller DASHSTUDIO_RENDERER_PROBE=vkdeep \
//        dotnet run --project samples/Impeller.Sample
//    → ProbeLog 里 "mac-metal-layer: attach strategy X, layer=0x…" 说明真窗口
//      的 contentView 走了哪种策略（探针用裸 NSView 不代表真窗口形态）。
//   2) 真窗口出现后看画面与命中测试：AddSublayer 下我们的层是否真上屏
//      （宿主层可能盖住子层）；ReplaceAndHost 下 AppKit 自绘内容是否消失
//      （预期消失——视图只剩我们的层）；Reuse 下若层归 Avalonia 管理，
//      谁改 drawableSize 就是谁说了算，需评估共存。任何策略下画面为空/
//      错位都在此记录，不猜。
//
// 尺寸事实（resize 链路的地基）：MoltenVK 的 surface extent 查询读
// CAMetalLayer.drawableSize（像素），**不读** frame。frame 只决定 layer 在
// 屏上的位置/大小。因此：
//   * drawableSize 每次建/重建 swapchain 前用**场景物理像素**直接设置
//     （ImpellerVulkanWindowSurface 喂 sceneInfo.Size —— 比 bounds×scale 更稳）；
//   * frame 同步（bounds 读取 + setFrame 写入，两处结构体编组）尽力而为，
//     失败只记诊断不失败——其编组对撞归 M1（ImpellerMacInterop 类头）。
// ============================================================================

/// <summary>How the CAMetalLayer gets onto the NSView (runtime-adaptive; pure
/// decision in <see cref="PickAttachStrategy"/>).</summary>
public enum ImpellerMetalLayerAttachStrategy
{
    /// <summary>The view already hosts a CAMetalLayer — use it as-is.</summary>
    ReuseHostMetalLayer = 0,

    /// <summary>The view has a non-Metal backing layer — add our CAMetalLayer
    /// as a sublayer (leaves the host layer alone).</summary>
    AddSublayer = 1,

    /// <summary>Bare view — become its layer (setLayer + setWantsLayer).</summary>
    ReplaceAndHost = 2,
}

/// <summary>Derives and attaches the CAMetalLayer an NSView needs for
/// VK_EXT_metal_surface, and keeps its drawable size in lockstep with the
/// scene. Every entry is macOS-gated; every failure is a reason string, never
/// a throw, never a zero-size stub layer pretending to work.</summary>
public static class ImpellerMacMetalLayer
{
    /// <summary>The one runtime gate for this whole file. Non-macOS callers
    /// get an honest false + reason (the platform matrix is the FIRST gate;
    /// this is the belt-and-braces second).</summary>
    public static bool IsRuntimeSupported => OperatingSystem.IsMacOS();

    // ---- pure decision (headless-testable) -----------------------------------

    /// <summary>Pure: which attach strategy fits the view's current layer
    /// state. Runtime order matters (setWantsLayer before reading `layer`
    /// materializes a backing layer); this function only decides.
    /// <para><paramref name="backingLayerIsMetal"/> 只在**存在 backing layer**
    /// 时才有意义：没有 layer 却说"它是 metal"是自报矛盾，不可采信——那正是
    /// "裸视图"分支，必须先 setLayer 把自己的 layer 挂上去。（2026-11-21：
    /// 旧实现让 metal 标志越过 hasBackingLayer 判定，裸视图会拿 Reuse 去读
    /// 一个不存在的 layer。）</para></summary>
    public static ImpellerMetalLayerAttachStrategy PickAttachStrategy(
        bool hasBackingLayer, bool backingLayerIsMetal) =>
        hasBackingLayer
            ? backingLayerIsMetal
                ? ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer
                : ImpellerMetalLayerAttachStrategy.AddSublayer
            : ImpellerMetalLayerAttachStrategy.ReplaceAndHost;

    /// <summary>Ensures the NSView has a CAMetalLayer and returns its pointer
    /// (the object <c>vkCreateMetalSurfaceEXT</c> wants — NOT the view).
    /// <paramref name="strategy"/> reports what was done so the caller can
    /// decide ObjC ownership (AddSublayer/ReplaceAndHost mean WE hold one
    /// retain from <c>[CAMetalLayer new]</c> — release it on teardown;
    /// ReuseHostMetalLayer means the layer is not ours).
    /// Idempotent per call-site cache: callers must cache the result and pass
    /// it back on rebuilds (see ImpellerVulkanWindowSurface) — calling this
    /// twice on the same view with the AddSublayer strategy would attach a
    /// SECOND metal sublayer.</summary>
    public static bool TryEnsureMetalLayer(
        IntPtr nsView, out IntPtr layer, out ImpellerMetalLayerAttachStrategy strategy, out string reason)
    {
        layer = IntPtr.Zero;
        strategy = ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer;
        if (!IsRuntimeSupported)
        {
            reason = "CAMetalLayer path is macOS-only — not activated on this OS (runtime gate)";
            return false;
        }
        if (nsView == IntPtr.Zero)
        {
            reason = "NSView pointer is null";
            return false;
        }

        try
        {
            var nsViewClass = ImpellerMacInterop.GetClass("NSView");
            var metalClass = ImpellerMacInterop.GetClass("CAMetalLayer");
            if (nsViewClass == IntPtr.Zero || metalClass == IntPtr.Zero)
            {
                reason = "objc_getClass could not find NSView/CAMetalLayer (broken macOS runtime?)";
                return false;
            }
            if (!ImpellerMacInterop.BoolMessage(nsView, Sel.IsKindOfClass, nsViewClass))
            {
                reason = "the platform handle is not an NSView (isKindOfClass: said no)";
                return false;
            }

            // Layer-backed FIRST so AppKit materializes a backing layer where
            // there was none (ordering matters for the strategy decision).
            ImpellerMacInterop.VoidMessage(nsView, Sel.SetWantsLayer, true);
            var host = ImpellerMacInterop.IdMessage(nsView, Sel.Layer);

            var hostIsMetal = host != IntPtr.Zero
                && ImpellerMacInterop.BoolMessage(host, Sel.IsKindOfClass, metalClass);
            strategy = PickAttachStrategy(host != IntPtr.Zero, hostIsMetal);
            switch (strategy)
            {
                case ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer:
                    layer = host;
                    break;

                case ImpellerMetalLayerAttachStrategy.AddSublayer:
                {
                    var sub = ImpellerMacInterop.IdMessage(metalClass, Sel.New);
                    if (sub == IntPtr.Zero)
                    {
                        reason = "[CAMetalLayer new] returned null";
                        return false;
                    }
                    ImpellerMacInterop.VoidMessage(host, Sel.AddSublayer, sub);
                    layer = sub;
                    break;
                }

                default:
                {
                    var created = ImpellerMacInterop.IdMessage(metalClass, Sel.New);
                    if (created == IntPtr.Zero)
                    {
                        reason = "[CAMetalLayer new] returned null";
                        return false;
                    }
                    ImpellerMacInterop.VoidMessage(nsView, Sel.SetLayer, created);
                    // wantsLayer again AFTER setLayer so AppKit honors the
                    // hosted layer (layer-hosting mode).
                    ImpellerMacInterop.VoidMessage(nsView, Sel.SetWantsLayer, true);
                    layer = created;
                    break;
                }
            }

            ImpellerBackendDiagnostics.Note("mac-metal-layer",
                $"attach strategy {strategy}, layer=0x{layer:X} (host=0x{host:X})");
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            // objc marshaling failures land here (SEHException most likely) —
            // the honest outcome is "this machine cannot host the layer", the
            // caller falls back down the ladder.
            layer = IntPtr.Zero;
            reason = $"ObjC interop threw {ex.GetType().Name}: {ex.Message}";
            ImpellerBackendDiagnostics.Note("mac-metal-layer", $"FAILED: {reason}");
            return false;
        }
    }

    // ---- size sync -----------------------------------------------------------

    /// <summary>Sets the layer's drawableSize (PIXELS — what MoltenVK reports
    /// as the surface extent and what the swapchain is sized from). Must be
    /// called BEFORE every VulkanSwapchainCreateNew on this layer. CGSize
    /// by-value marshaling: static fact 6 (ImpellerMacInterop class head);
    /// end-to-end exercise tracked by M1.</summary>
    public static bool SetDrawableSize(IntPtr layer, double width, double height)
    {
        if (!IsRuntimeSupported || layer == IntPtr.Zero)
            return false;
        try
        {
            ImpellerMacInterop.VoidMessage(layer, Sel.SetDrawableSize, new ImpellerMacInterop.CGSize(width, height));
            return true;
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("mac-metal-layer",
                $"setDrawableSize threw {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Best-effort on-screen geometry sync: copies the view's bounds
    /// into the layer's frame (AddSublayer/ReplaceAndHost layers are not
    /// auto-resized by AppKit) and records contentsScale. Failure is noted,
    /// not fatal — drawableSize (the Vulkan-facing extent) is maintained
    /// separately from physical scene sizes, so a broken frame sync degrades
    /// placement, not rendering extents. NSRect struct-return (stret/arm64)
    /// + by-value setFrame: argument: static facts 3/4/7
    /// (ImpellerMacInterop class head); end-to-end exercise tracked by M1.</summary>
    public static bool TrySyncLayerFrame(IntPtr nsView, IntPtr layer, double contentsScale)
    {
        if (!IsRuntimeSupported || nsView == IntPtr.Zero || layer == IntPtr.Zero)
            return false;
        try
        {
            var bounds = ImpellerMacInterop.RectMessage(nsView, Sel.Bounds);
            ImpellerMacInterop.VoidMessage(layer, Sel.SetFrame, bounds);
            if (contentsScale > 0)
                ImpellerMacInterop.VoidMessage(layer, Sel.SetContentsScale, contentsScale);
            ImpellerBackendDiagnostics.Note("mac-metal-layer",
                $"frame synced to bounds {bounds.Width}x{bounds.Height}@({bounds.X},{bounds.Y}), scale={contentsScale}");
            return true;
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("mac-metal-layer",
                $"frame sync threw {ex.GetType().Name}: {ex.Message} — placement may be stale, extents unaffected");
            return false;
        }
    }

    // ---- probe support ---------------------------------------------------------

    /// <summary>Throwaway probe target: a bare offscreen NSView (no window!)
    /// hosting a CAMetalLayer at 8×8. vkCreateMetalSurfaceEXT + swapchain +
    /// present on an unparented CAMetalLayer should be legal — CAMetalLayer
    /// renders offscreen drawables by design — but this is precisely the kind
    /// of assumption only a real machine can bless.
    /// TODO(MAC-VERIFY): M3（canonical，2026-11-21 归并）：无父窗口的
    /// CAMetalLayer 能否完成 present 真机裁决。验证脚本：
    ///   AVALONIA_IMPELLER_RENDERER=impeller DASHSTUDIO_RENDERER_PROBE=vkdeep \
    ///     dotnet run --project samples/Impeller.Sample
    /// ProbeLog 二择一：present=True → 探针形态成立；draw=True present=False
    /// （或 swapchain/acquire 失败）→ 升级探针到真 NSWindow
    /// （initWithContentRect:styleMask:backing:defer: 的编组面即升级工作量，
    /// 失败文本会经 selector 阶梯点名）。
    /// <paramref name="ownsLayer"/>：AddSublayer/ReplaceAndHost 策略下
    /// [CAMetalLayer new] 的 +1 retain 归**调用方**——宿主层/视图的 retain
    /// 不能替代我们这一次（release 视图只会掉宿主那份引用）。2026-11-21
    /// 生命周期审计修正：旧实现把探针层当"随宿主而死"，探针清理只 release
    /// 视图 → 层永远差一次 release（有界泄漏，每进程一轮探针一次）；现在
    /// 所有权显式出门，探针的清理闭包按它归还（ImpellerVulkanProbe）。</summary>
    public static bool TryCreateProbeView(
        out IntPtr nsView, out IntPtr layer, out bool ownsLayer, out string reason)
    {
        return TryCreateProbeViewCore(out nsView, out layer, out ownsLayer, out reason);
    }

    /// <summary>3-arg twin kept for the lane-B test contract (and callers that
    /// never release the layer retain themselves) — ownership info discarded,
    /// everything else identical.</summary>
    public static bool TryCreateProbeView(out IntPtr nsView, out IntPtr layer, out string reason)
        => TryCreateProbeViewCore(out nsView, out layer, out _, out reason);

    private static bool TryCreateProbeViewCore(
        out IntPtr nsView, out IntPtr layer, out bool ownsLayer, out string reason)
    {
        nsView = IntPtr.Zero;
        layer = IntPtr.Zero;
        ownsLayer = false;
        if (!IsRuntimeSupported)
        {
            reason = "probe view path is macOS-only (runtime gate)";
            return false;
        }
        try
        {
            var view = ImpellerMacInterop.IdMessage(ImpellerMacInterop.GetClass("NSView"), Sel.New);
            if (view == IntPtr.Zero)
            {
                reason = "[NSView new] returned null";
                return false;
            }
            if (!TryEnsureMetalLayer(view, out var metal, out var strategy, out reason))
            {
                Release(view);
                return false; // reason already names the layer failure
            }
            ownsLayer = strategy != ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer;
            if (!SetDrawableSize(metal, 8, 8))
            {
                if (ownsLayer)
                    Release(metal); // our +1 from [CAMetalLayer new]
                Release(view);
                reason = "setDrawableSize(8x8) failed on the probe layer";
                return false;
            }
            nsView = view;
            layer = metal;
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"probe view creation threw {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>ObjC release (the +1-retain constructors: [NSView new],
    /// [CAMetalLayer new]). Sublayers ARE retained by their host layer — but
    /// that retain is the HOST's, not ours: an object created by +new keeps
    /// our +1 until WE release it (2026-11-21 audit: the old doc claimed
    /// "sublayers die with the host", which silently skipped releasing OUR
    /// retain and leaked one layer reference per probe run).</summary>
    public static void Release(IntPtr obj)
    {
        if (!IsRuntimeSupported || obj == IntPtr.Zero)
            return;
        try { ImpellerMacInterop.VoidMessage(obj, Sel.Release); }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("mac-metal-layer", $"release threw {ex.GetType().Name}");
        }
    }

    /// <summary>Selector cache — initialized on first touch of this class,
    /// which only happens behind the OS gate (field initializers run at type
    /// first-access; every path here is inside macOS-gated methods).</summary>
    private static class Sel
    {
        internal static readonly IntPtr SetWantsLayer = ImpellerMacInterop.RegisterSel("setWantsLayer:");
        internal static readonly IntPtr Layer = ImpellerMacInterop.RegisterSel("layer");
        internal static readonly IntPtr SetLayer = ImpellerMacInterop.RegisterSel("setLayer:");
        internal static readonly IntPtr AddSublayer = ImpellerMacInterop.RegisterSel("addSublayer:");
        internal static readonly IntPtr IsKindOfClass = ImpellerMacInterop.RegisterSel("isKindOfClass:");
        internal static readonly IntPtr SetDrawableSize = ImpellerMacInterop.RegisterSel("setDrawableSize:");
        internal static readonly IntPtr SetFrame = ImpellerMacInterop.RegisterSel("setFrame:");
        internal static readonly IntPtr Bounds = ImpellerMacInterop.RegisterSel("bounds");
        internal static readonly IntPtr SetContentsScale = ImpellerMacInterop.RegisterSel("setContentsScale:");
        internal static readonly IntPtr New = ImpellerMacInterop.RegisterSel("new");
        internal static readonly IntPtr Release = ImpellerMacInterop.RegisterSel("release");
    }
}
