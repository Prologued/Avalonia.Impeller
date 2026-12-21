using System.Runtime.InteropServices;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// 平台矩阵（单一事实源）——2026-11-18 R5 批次。
//
// 为什么要有这个文件：此前"这个平台支不支持"这条判断散在三处（选择器
// ProbePlatform、窗口表面 TryCreate 的平台分支、README 的表格），三处措辞各
// 写各的，谁改了都不会有人喊。现在矩阵是一个纯函数：
//   ImpellerPlatformMatrix.Describe(in ImpellerPlatformFacts) → ImpellerPlatformInfo
// 事实（facts）由调用方给，测试因此能构造 Wayland 会话、macOS、Android、
// Browser 等分支，而不必真的跑在那上面（headless CI 没法翻转
// OperatingSystem.IsMacOS——R2 的 IsWindowsOverride 手法同理）。
//
// 诚实原则：
//  - 支持 = 有真代码路径（Windows/Linux-X11 的 wrapped-FBO GL 呈现）。
//  - 不支持 = 抛/返回可读原因，绝不返回 0×0 的 stub 表面冒充成功（R2 删掉
//    Linux Vulkan swapchain 就是因为它是"看着实现了、渲染不出东西"）。
//  - "实现了但没在真机验证过"是第三种状态，写在 Path/Note 里而不是藏起来。
// ============================================================================

/// <summary>平台对 Impeller 呈现的支持程度。</summary>
public enum ImpellerPlatformSupport
{
    /// <summary>存在真实呈现路径（可能尚未在真机验证——见 <see cref="ImpellerPlatformInfo.Note"/>）。</summary>
    Supported = 0,

    /// <summary>没有呈现路径；调用会得到 <see cref="ImpellerPlatformUnsupportedException"/>（或 null + 原因）。</summary>
    Unsupported = 1,
}

/// <summary>窗口系统/图形栈（诊断与矩阵分支用）。</summary>
public enum ImpellerWindowSystem
{
    Unknown = 0,
    Win32 = 1,

    /// <summary>X11 会话（含 XWayland：Wayland 桌面上跑 X11 客户端）。</summary>
    X11 = 2,

    /// <summary>原生 Wayland 会话/窗口（Avalonia 不暴露 GL 平台表面）。</summary>
    Wayland = 3,

    Cocoa = 4,
    Android = 5,
    Browser = 6,
    Other = 7,
}

/// <summary>一个平台的矩阵结论（不可变值）。</summary>
public sealed class ImpellerPlatformInfo
{
    public required ImpellerPlatformSupport Support { get; init; }

    public required ImpellerWindowSystem WindowSystem { get; init; }

    /// <summary>人类可读平台名（异常/日志里出现的那一个）。</summary>
    public required string Title { get; init; }

    /// <summary>呈现路径（支持时）或"为什么没有"（不支持时）。</summary>
    public required string Path { get; init; }

    /// <summary>不支持的原因（支持时为空串）。</summary>
    public required string Reason { get; init; }

    /// <summary>补充说明：已实现但未真机验证、或已知的降级点（支持时也允许非空）。</summary>
    public string Note { get; init; } = "";

    public bool IsSupported => Support == ImpellerPlatformSupport.Supported;

    /// <summary>异常/日志用的单行描述。</summary>
    public string Describe() => IsSupported
        ? $"{Title}: {Path}{(Note.Length > 0 ? $" ({Note})" : "")}"
        : $"{Title}: unsupported — {Reason}";
}

/// <summary>矩阵输入：把"当前进程跑在哪"抽象成可构造的事实。</summary>
public readonly record struct ImpellerPlatformFacts(
    bool IsWindows,
    bool IsLinux,
    bool IsMacOS,
    bool IsAndroid,
    bool IsBrowser,
    string OsDescription,
    string SessionType);

/// <summary>
/// 平台支持矩阵（纯函数，无环境读取）。测试直接构造
/// <see cref="ImpellerPlatformFacts"/>；生产路径用
/// <see cref="ImpellerPlatformMatrix.CurrentFacts"/>。
/// </summary>
public static class ImpellerPlatformMatrix
{
    /// <summary>读取当前进程的平台事实（唯一读环境变量的地方）。</summary>
    public static ImpellerPlatformFacts CurrentFacts() => new(
        OperatingSystem.IsWindows(),
        OperatingSystem.IsLinux(),
        OperatingSystem.IsMacOS(),
        OperatingSystem.IsAndroid(),
        OperatingSystem.IsBrowser(),
        RuntimeInformation.OSDescription,
        DetectSessionType());

    /// <summary>X11 还是原生 Wayland：`WAYLAND_DISPLAY` 存在或
    /// `XDG_SESSION_TYPE=wayland` 视为 Wayland 会话。注意 Wayland 桌面上跑
    /// X11 客户端（XWayland）时 Avalonia 依然给 IGlContext——所以 Wayland
    /// **会话**仍是支持的，只有"原生 Wayland 窗口"没有 GL 表面。</summary>
    public static string DetectSessionType()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            return "wayland";
        var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
        return string.Equals(session, "wayland", StringComparison.OrdinalIgnoreCase) ? "wayland" : "x11";
    }

    /// <summary>矩阵本体：给一组平台事实，返回该平台的结论。</summary>
    public static ImpellerPlatformInfo Describe(in ImpellerPlatformFacts facts)
    {
        if (facts.IsWindows)
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Supported,
                WindowSystem = ImpellerWindowSystem.Win32,
                Title = "Windows",
                Path = "GL via ANGLE (wrapped window FBO)",
                Reason = "",
                Note = "需 ANGLE 预载 + 组合模式覆盖为 LowLatencyDxgiSwapChain/RedirectionSurface（宿主 App 负责）；真机已验证 2026-11-18",
            };

        if (facts.IsLinux)
        {
            var wayland = string.Equals(facts.SessionType, "wayland", StringComparison.OrdinalIgnoreCase);
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Supported,
                WindowSystem = wayland ? ImpellerWindowSystem.Wayland : ImpellerWindowSystem.X11,
                Title = wayland ? "Linux (Wayland session, X11/XWayland client)" : "Linux (X11)",
                Path = "GL via EGL/GLX (wrapped window FBO — same path as Windows)",
                Reason = "",
                Note = wayland
                    ? "Wayland 会话：XWayland 下 Avalonia 仍给 IGlContext（支持）；原生 Wayland 窗口没有 IGlPlatformSurface，会在窗口创建时按 ImpellerPlatformUnsupportedException 如实失败"
                    : "已实现，尚未在真机 Linux 硬件验证（选择器的 EGL 深探会在启动时先证一遍）",
            };
        }

        if (facts.IsMacOS)
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Unsupported,
                WindowSystem = ImpellerWindowSystem.Cocoa,
                Title = "macOS",
                Path = "",
                Reason = "macOS 的 GL 呈现（Avalonia.Native.GlPlatformSurface + GlContext.GlInterface）" +
                         "是桌面 OpenGL（NSOpenGL），而 Impeller 只建 GLES 上下文" +
                         "（CreateOpenGLESNew）——Avalonia.Native 里无任何 EGL/OpenGLES 字面量" +
                         "（2026-11-19 IL 核实）；Metal 面只给 MTLTexture 不给 CAMetalDrawable" +
                         "（SurfaceCreateWrappedMetalDrawableNew 需要 drawable）",
            };

        if (facts.IsAndroid)
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Supported,
                WindowSystem = ImpellerWindowSystem.Android,
                Title = "Android",
                Path = "Android: GLES via Avalonia EglGlPlatformSurface (wrapped window FBO); " +
                       "device-verified 2026-12-20 on Adreno 830 / Android 16 (solid fills, geometry, " +
                       "text incl. CJK). Vulkan is opt-in: pipeline gate removes the AdrenoVK " +
                       "shader-compile crashes, and the 1×1 NImpeller interop swapchain extent is " +
                       "corrected to the window size on device (full scene incl. geometry/text verified 2026-12-21)",
                Reason = "",
            };

        if (facts.IsBrowser)
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Unsupported,
                WindowSystem = ImpellerWindowSystem.Browser,
                Title = "Browser",
                Path = "",
                Reason = "浏览器里没有 impeller 原生库（WebAssembly 目标），也没有 Avalonia 的 GL 平台表面",
            };

        return new ImpellerPlatformInfo
        {
            Support = ImpellerPlatformSupport.Unsupported,
            WindowSystem = ImpellerWindowSystem.Other,
            Title = string.IsNullOrWhiteSpace(facts.OsDescription) ? "unknown platform" : facts.OsDescription,
            Path = "",
            Reason = "不在支持矩阵内（Windows / Linux 是唯一有呈现路径的两个）",
        };
    }

    /// <summary>当前进程的结论。</summary>
    public static ImpellerPlatformInfo Describe() => Describe(CurrentFacts());

    /// <summary>Vulkan 呈现矩阵（2026-11-19 车道）：同一组平台事实的
    /// "Vulkan swapchain 路径"结论。选择器先问这一张、再问 GL 那一张
    /// （vk 过 → Vulkan；否则 GL 过 → GLES；都败 → Skia），窗口表面按
    /// <see cref="ImpellerBackendDiagnostics.SelectedPresentationKind"/> 分发。
    /// 两张矩阵都是纯函数，测试可以逐分支构造。</summary>
    public static ImpellerPlatformInfo DescribeVulkan(in ImpellerPlatformFacts facts)
    {
        if (facts.IsWindows)
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Supported,
                WindowSystem = ImpellerWindowSystem.Win32,
                Title = "Windows",
                Path = "Vulkan via VkSurfaceKHR(HWND) + NImpeller swapchain (Impeller-owned VkInstance)",
                Reason = "",
                Note = "链路真机验证 2026-11-19（vkdemo 全环 + 冒烟）；不需要 ANGLE，也不改组合模式",
            };

        if (facts.IsLinux)
        {
            var wayland = string.Equals(facts.SessionType, "wayland", StringComparison.OrdinalIgnoreCase);
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Supported,
                WindowSystem = wayland ? ImpellerWindowSystem.Wayland : ImpellerWindowSystem.X11,
                Title = wayland ? "Linux (Wayland session, X11/XWayland client)" : "Linux (X11)",
                Path = "Vulkan via VkSurfaceKHR(XID, own Xlib connection) + NImpeller swapchain",
                Reason = "",
                Note = wayland
                    ? "Wayland 会话仍走 XWayland 的 XID（Avalonia 12.1.1 没有原生 Wayland 窗口后端）；已实现，未在真机 Linux 硬件验证"
                    : "已实现，未在真机 Linux 硬件验证（选择器的 Vulkan 深探会在启动时先证一遍）",
            };
        }

        if (facts.IsMacOS)
            // 车道 B（2026-11-20）：从"三断"改为"按探针实况"。旧断言
            // （"macOS Vulkan 需要 MoltenVK + NSView 上的 CAMetalLayer…
            // Avalonia 公开 API 只给 NSView/MTLTexture 不给 layer——无法
            // 取得表面"）不再是终点：缺口在"宿主不递送 layer"这一层，而
            // layer 可以自建（ImpellerMacMetalLayer 经 ObjC runtime 挂
            // CAMetalLayer 到 NSView），于是整条 Vulkan 桥
            // （swapchain 呈现/resize 重建/所有权契约）按 Windows/Linux 的
            // 同一形状复用。两处仍是**运行期事实**而非承诺：
            //   * Impeller 自建 VkInstance 是否启用 VK_EXT_metal_surface
            //     （探针第一枪：vkCreateMetalSurfaceEXT 解析得 NULL = 未启用
            //     → 路线终止，如实回落）；
            //   * 机器上有没有 MoltenVK loader（libvulkan.1.dylib /
            //     libMoltenVK.dylib）。
            // 两者都由 Vulkan 深探在启动时实证；任何一环失败 → GL 阶梯
            // （macOS GL 也不通，见 Describe 的教育性断言）→ Skia 回落，
            // FallbackReason 说出缺哪一环。
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Supported,
                WindowSystem = ImpellerWindowSystem.Cocoa,
                Title = "macOS",
                Path = "Vulkan via vkCreateMetalSurfaceEXT(自建 CAMetalLayer on NSView) + NImpeller swapchain (MoltenVK)",
                Reason = "",
                Note = "已实现未真机验证（车道 B 2026-11-20）：需 MoltenVK loader 且 Impeller 的 VkInstance " +
                       "启用 VK_EXT_metal_surface，两者都由 Vulkan 深探启动时实证；探针失败→GL 阶梯（macOS 无 GL 桥）" +
                       "→Skia 回落，FallbackReason 说出缺哪一环。GL/Metal 直连两条旧断言保留在 Describe（教育性文档）",
            };

        if (facts.IsAndroid)
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Supported,
                WindowSystem = ImpellerWindowSystem.Android,
                Title = "Android",
                Path = "Vulkan via VkSurfaceKHR(ANativeWindow*) + NImpeller swapchain",
                Reason = "",
                Note = "无需 JNI（Avalonia 的 handle 已是 ANativeWindow*）。真机验证 2026-12-21" +
                       "（Adreno 830 / Android 16）：pipeline gate 串行 vkCreateGraphicsPipelines 后 " +
                       "AdrenoVK 着色器编译失败清零；NImpeller interop 的 ImpellerVulkanSwapchainCreateNew " +
                       "硬编码 ISize(1×1)，Android 又禁用了 surface-size 自适应，managed 侧把窗口 extent 写回 " +
                       "KHR swapchain，首次 acquire 即重建为 2400×3392——几何/字形/文本完整上屏（probe 截图已验证）；" +
                       "GLES 仍是已验证默认（device-verified 2026-12-20: solid fills/geometry/text），Vulkan 仅 opt-in；" +
                       "上游若给 C API 加 size 参数即可移除该版本 pin 的 workaround",
            };

        if (facts.IsBrowser)
            return new ImpellerPlatformInfo
            {
                Support = ImpellerPlatformSupport.Unsupported,
                WindowSystem = ImpellerWindowSystem.Browser,
                Title = "Browser",
                Path = "",
                Reason = "浏览器里没有 Vulkan loader，也没有原生窗口句柄",
            };

        return new ImpellerPlatformInfo
        {
            Support = ImpellerPlatformSupport.Unsupported,
            WindowSystem = ImpellerWindowSystem.Other,
            Title = string.IsNullOrWhiteSpace(facts.OsDescription) ? "unknown platform" : facts.OsDescription,
            Path = "",
            Reason = "不在 Vulkan 呈现矩阵内（Windows / Linux / Android / macOS(MoltenVK) 是仅有的四条桥）",
        };
    }

    // ------------------------------------------------------------------------
    // 每平台一张牌（2026-12-15 I27 定型，RESEARCH-crossplatform.md P4）：
    // impeller 请求被选择器接受后的呈现后端**缺省阶梯**——按优先级排列的
    // ImpellerBackendKind 表。此前"哪级在前"散在选择器的 !IsWindows 判断里，
    // 阶梯顺序是隐式事实；现在它是这张纯函数表，选择器、诊断与测试读同一份。
    //
    // 数据面依据（docs/notes/2026-12-15/RESEARCH-crossplatform.md §3/P4；
    // 2026-11-19 Windows 真机 Debug 单机口径，换机/Release 需重跑
    // tools/perf_impeller_vs_skia.ps1，勿沿用旧数字）：
    //
    // | 平台     | 缺省牌      | 依据 |
    // |----------|-------------|------|
    // | Windows  | GL(ANGLE)   | 空闲 9.0 ms/s、163.9 fps、工作集最低；输首帧 ~250 ms。
    // |          |             | Vulkan 空闲烧核 673 ms/s（NImpeller fence_waiter_vk，
    // |          |             | 上游 #7，本地不可修）→ Vulkan 不进缺省表；env opt-in /
    // |          |             | vkdeep 是选择器侧的提级逃生舱，不是这张表的牌。
    // | Linux    | Vulkan → GL | Vulkan 先：WSL2 llvmpipe 全链已验（11-19），裸机 GPU
    // |          |             | 未验——深探启动时实证，败了 GL 兜底（同一 wrapped-FBO 路）。
    // | Android  | Vulkan      | ANativeWindow 桥已实现未真机验；无 IGlPlatformSurface
    // |          |             | （GL 阶梯不存在）；启动探测不可行 → 首窗即证明。
    // | macOS    | Vulkan      | MoltenVK 探针门（车道 B，未真机验）；GL 桥三层断，不进表。
    // |          |             | vk 深探失败回 Skia（原因 = vk 失败 + "no GL bridge" 并列）。
    // | Browser/ | （空）      | 无原生库/无表面 → Skia（FallbackReason 取 GL 矩阵结论）。
    // | 未知平台 |             |
    //
    // 深探失败回退语义保持不变（2026-11-19 语义）：第 N 级深探失败 → 第 N+1
    // 级；末级失败或阶梯为空 → Skia。PASS 缓存 7 天、按 kind 失效、窗口失败
    // 删缓存的规则原样保留。缺省 Skia 与此表无关——没请求 impeller 的会话
    // 根本不走这张表（DASHSTUDIO_RENDERER 缺省零变化是硬约束）。
    // ------------------------------------------------------------------------

    /// <summary>每平台一张牌：impeller 请求被接受后的呈现后端缺省阶梯
    /// （纯函数，无环境读取；数据面依据见上方表头注释）。选择器按序执行：
    /// 第 N 级深探失败 → 第 N+1 级；末级失败或空阶梯 → Skia。Windows 的
    /// Vulkan opt-in（<c>DASHSTUDIO_IMPELLER_VULKAN=1</c> / probe-mode
    /// <c>vkdeep</c>）把 Vulkan 临时提到最前——那是逃生舱，不进这张缺省表。
    /// 表内每一级都必须在该平台有真桥（Vulkan 级 ⇐ Vulkan 矩阵支持、
    /// GL 级 ⇐ GL 矩阵支持；macOS/Android 的 GL 桥缺席所以表里没有 GL 级）。
    /// 纯件门禁：DashStudio.Tests/ImpellerPlatformLadderTests。</summary>
    public static IReadOnlyList<ImpellerBackendKind> DefaultLadder(in ImpellerPlatformFacts facts)
    {
        if (facts.IsWindows)
            return new[] { ImpellerBackendKind.Gl };
        if (facts.IsLinux)
            return new[] { ImpellerBackendKind.Vulkan, ImpellerBackendKind.Gl };
        if (facts.IsAndroid)
            return new[] { ImpellerBackendKind.Gl };
        if (facts.IsMacOS)
            return new[] { ImpellerBackendKind.Vulkan };
        return Array.Empty<ImpellerBackendKind>();
    }


    /// <summary>阶梯的单行文档串：诊断 ProbeLog 的 <c>ladder</c> 行与测试
    /// 断言共用同一格式。逐级名小写（vulkan/gl，与 probe-vk/probe-gl 步名
    /// 同词）；空阶梯以 "→ skia" 收尾——那张牌本来就不存在。</summary>
    public static string DescribeLadder(in ImpellerPlatformFacts facts)
    {
        var ladder = DefaultLadder(in facts);
        var title = Describe(in facts).Title;
        if (ladder.Count == 0)
            return $"{title}: (no presentation rung) → skia";
        var names = new string[ladder.Count];
        for (var i = 0; i < ladder.Count; i++)
            names[i] = ladder[i] == ImpellerBackendKind.Vulkan ? "vulkan" : "gl";
        return $"{title}: {string.Join(" → ", names)}";
    }

    /// <summary>当前进程是否被矩阵判定为支持（选择器/窗口表面共用同一答案）。</summary>
    public static bool IsSupported() => Describe().IsSupported;
}

/// <summary>
/// "这个平台没有 Impeller 呈现路径"的显式异常：带平台名与原因，且**绝不**用
/// 0×0 的 stub 表面冒充成功（R2 删掉 Linux Vulkan swapchain 的原因）。
/// 继承 <see cref="NotSupportedException"/>——调用方既有的 catch 语义不变。
/// </summary>
public sealed class ImpellerPlatformUnsupportedException : NotSupportedException
{
    public ImpellerPlatformUnsupportedException(string platform, string reason)
        : base($"Avalonia.Impeller: {platform} has no Impeller presentation path — {reason}")
    {
        Platform = platform;
        Reason = reason;
    }

    public ImpellerPlatformUnsupportedException(in ImpellerPlatformInfo info)
        : this(info.Title, info.IsSupported ? "platform reported as supported" : info.Reason)
    {
    }

    /// <summary>平台名（异常文本里那一个）。</summary>
    public string Platform { get; }

    /// <summary>为什么没有呈现路径。</summary>
    public string Reason { get; }
}