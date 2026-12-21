using Avalonia.OpenGL.Surfaces;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller;

/// <summary>
/// L11 车道（2026-11-23 渲染面完备批次）：<c>IPlatformRenderInterfaceContext
/// .IsReadyToCreateRenderTarget</c> 的**纯谓词**实现。
///
/// <para><b>为什么此前一直没实现。</b>Avalonia 12.1 的这个成员是接口默认方法
/// （DIM，恒 <c>true</c>，lib 程序集反编译真值）——不覆写也能编译、也能跑；
/// Skia 后端自己同样不覆写。但我们的 <c>CreateRenderTarget</c> 是**全函数**
/// （P0-3：永不抛、失败时返回 NotReady 替身），于是组合器在"窗口表面永远
/// 缺 GL"的机器上走的是「真调用一次 → 拿到一个死的替身目标 → 永远持有」，
/// 而不是它自己的等待协议。反编译 12.1.1 的 <c>ServerCompositionTarget.Render</c>：
/// <code>
///   if (_renderTarget == null) {
///       if (!IsReadyToCreateRenderTarget(surfaces)) { IsWaitingForReadyRenderTarget = …; return; }
///       _renderTarget = CreateRenderTarget(surfaces);   // 失败 → 我们的 NotReady 替身被**永久持有**
///   }
/// </code>
/// 替身路径的两个代价：① 表面迟到（瞬态不可用）时**永不恢复**——替身不报
/// Corrupted、也只有窗口销毁才会 ResetRenderTarget；② 每个坏窗口都要真的跑
/// 一次 <c>ImpellerWindowRenderTarget.TryCreate</c>（含 surface 诊断与探针缓存
/// 作废）才拿到那个替身。</para>
///
/// <para><b>本谓词做什么。</b>逐字镜像 <c>ImpellerWindowRenderTarget.TryCreate</c>
/// 对 surfaces 枚举的**类型要求**（GL 呈现：需要 <see cref="IGlPlatformSurface"/>；
/// Vulkan 呈现：需要平台矩阵支持 + 持有本平台桥接描述符的
/// <c>IPlatformHandle</c>，即 HWND/XID/NSView），但**只做类型分派**——不建
/// EGL/Vulkan 资源、不碰 native。回答 false 时组合器走进它自己的等待分支
/// （每帧重询一次本谓词，开销是几次类型检查），表面真出现时下一帧即恢复。</para>
///
/// <para><b>诚实性衔接（调用方约定）。</b>谓词自己是纯函数；P0-3 的两条可观测
/// 出口——「selected but window failed」状态与「下次启动回落 Skia」的探针缓存
/// 作废——由 <c>ImpellerRenderInterface.RenderInterfaceContext</c> 的调用侧在
/// false 分支补上（<c>RecordWindowFailure</c> 一次性 + <c>Note</c> 去重 +
/// <c>ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow</c>），
/// 与旧替身路径的观测面等价。纯函数与副作用分离是为了 L13 可以无 GPU 地
/// 钉住分派表。</para>
///
/// <para><b>同步纪律。</b><c>ImpellerWindowRenderTarget.TryCreate</c>（呈现车道）
/// 改动其对 surfaces 的要求时，本文件必须跟着改——两处分派表漂移的后果是
/// 「谓词说好了、真建却失败」或反过来的假等待，都只会在真机上显形。</para>
/// </summary>
public static class ImpellerRenderTargetReadiness
{
    /// <summary>
    /// 当前呈现种类下，这批 surfaces 是否具备建窗口呈现目标的**类型前提**。
    /// 线程安全（纯托管类型分派，无共享状态、无 native 调用）；组合器在渲染
    /// 线程逐帧调用，开销可忽略。
    /// </summary>
    /// <param name="surfaces">组合器交来的窗口表面枚举（可 null）。</param>
    /// <param name="reason">不可用时的人类可读原因（英文——进 ProbeLog/状态栏，
    /// 与库内其它诊断同语言）。</param>
    public static bool IsReady(IEnumerable<IPlatformRenderSurface>? surfaces, out string reason)
    {
        // 物化一次（组合器的 _surfaces() 是延迟枚举；谓词只读一遍）。
        var objects = surfaces?.OfType<object>().ToList() ?? new List<object>();

        if (ImpellerBackendDiagnostics.SelectedPresentationKind == ImpellerBackendKind.Vulkan)
            return IsReadyForVulkan(objects, out reason);
        return IsReadyForGl(objects, out reason);
    }

    /// <summary>GL wrapped-FBO 呈现：TryCreateGl 的硬前提是 surfaces 里有一个
    /// <see cref="IGlPlatformSurface"/>（Win32 默认组合窗口不给、切到
    /// RedirectionSurface 组合才给——2026-11-18 实测的那次"找不到表面"）。
    /// graphicsContext 是否为 IGlContext 本谓词看不见（签名只有 surfaces），
    /// 那半边前提仍由 CreateRenderTarget 的 TryCreate 兜底——错了会落回
    /// 旧的替身路径，不会假阳性成环。</summary>
    private static bool IsReadyForGl(List<object> surfaces, out string reason)
    {
        if (surfaces.OfType<IGlPlatformSurface>().Any())
        {
            reason = "";
            return true;
        }

        reason = "no IGlPlatformSurface in the window's surfaces enumerable (has: [" +
                 Describe(surfaces) + "])";
        return false;
    }

    /// <summary>Vulkan swapchain 呈现：平台矩阵（Vulkan 面）+ 本平台桥接描述符的
    /// <c>IPlatformHandle</c>。复用 <c>ImpellerVulkanWindowSurface.TryFindNativeHandle</c>
    /// （文档明示"纯分派、headless 测试可钉"）——窗口路径与谓词永不各说各话。</summary>
    private static bool IsReadyForVulkan(List<object> surfaces, out string reason)
    {
        // facts 解析与 Vulkan surface 的 TryCreate 同式（含测试接缝），保两处一致。
        var facts = ImpellerWindowSurface.FactsOverrideForTests is { } factsFn
            ? factsFn()
            : ImpellerPlatformMatrix.CurrentFacts();
        var platform = ImpellerPlatformMatrix.DescribeVulkan(facts);
        if (!platform.IsSupported)
        {
            reason = $"vulkan platform not wired: {platform.Describe()}";
            return false;
        }

        if (!ImpellerVulkanWindowSurface.TryFindNativeHandle(surfaces, platform, out _, out var handleReason))
        {
            reason = $"no Vulkan-capable native handle: {handleReason}";
            return false;
        }

        reason = "";
        return true;
    }

    private static string Describe(List<object> surfaces) =>
        surfaces.Count == 0
            ? "(empty)"
            : string.Join(",", surfaces.Select(s => s.GetType().Name).Distinct());
}
