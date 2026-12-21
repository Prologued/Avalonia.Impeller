using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Avalonia.Platform.Surfaces;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Vulkan 决策阶梯（2026-11-19 车道）——vk 过 → Vulkan 呈现；vk 败 → gl 胜 →
// 不回落 Skia；都败 → Skia。探针真身（真实 Vulkan context + 窗口）不属于
// headless 单测——两条阶梯都用选择器的 runner 接缝钉死，真路径由真机冒烟证。
// 进程级静态（环境变量、探针缓存路径、runner 接缝、诊断）→ 串行集合 + 逐项还原。
// ============================================================================

[Collection("Vulkan Serial")]
public sealed class VulkanSelectorLadderTests : IDisposable
{
    private readonly string? _oldRenderer;
    private readonly string? _oldProbeMode;
    private readonly string _cacheFile;
    private readonly Func<ImpellerPlatformFacts>? _oldFacts;
    private readonly string? _oldBlacklist;

    public VulkanSelectorLadderTests()
    {
        _cacheFile = Path.Combine(
            Path.GetTempPath(), "impeller-vk-sel-cache-" + Guid.NewGuid().ToString("N") + ".txt");
        ImpellerProbeCache.PathOverrideForTests = () => _cacheFile;
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        _oldRenderer = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        _oldProbeMode = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable);
        // Selector ladders are pure contract tests: the host GPU identity must
        // not make a headless Linux runner fail-safe to Skia before the mocked
        // ladder runs. Restore the caller's value in Dispose.
        _oldBlacklist = Environment.GetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable);
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, "off");
        _oldFacts = ImpellerWindowSurface.FactsOverrideForTests;
        ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
        {
            Name = "vulkan-selector-tests",
            RenderInterfaceFactory = static () => throw new NotSupportedException("never called during Decide"),
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, _oldBlacklist);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, _oldRenderer);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, _oldProbeMode);
        ImpellerWindowSurface.FactsOverrideForTests = _oldFacts;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = null;
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = null;
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        ImpellerProbeCache.PathOverrideForTests = null;
    }

    private ImpellerRenderBackend DecideAs(
        string probeMode,
        Func<bool>? vkRunner,
        Func<bool>? glRunner)
    {
        // The ladder ORDER itself is what these tests pin. Windows defaults to
        // GL first since the 2026-11-19 perf batch (NImpeller's Vulkan fence
        // waiter burns ~1 core idle — see ImpellerRenderBackendSelector), so
        // the ladder tests pin a non-Windows platform (Linux) where Vulkan
        // still runs first. A test that sets its own facts (Android) keeps
        // them — only the unset case falls back to this Linux default.
        ImpellerWindowSurface.FactsOverrideForTests ??= static () =>
            new ImpellerPlatformFacts(
                IsWindows: false, IsLinux: true, IsMacOS: false, IsAndroid: false,
                IsBrowser: false, OsDescription: "test-linux", SessionType: "x11");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, probeMode);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, null);
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = vkRunner;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = glRunner;
        return new ImpellerRenderBackendSelector().Decide();
    }

    [Fact]
    public void WindowsDefault_Prefers_Gl_Unless_The_Vulkan_OptIn_Is_Set()
    {
        // 2026-11-19 perf batch: NImpeller's Vulkan fence_waiter_vk spins a
        // core while idle on Windows (673 ms/s vs GLES 9 ms/s). The default
        // ladder therefore keeps GL first there; the vk ladder is opt-in.
        ImpellerWindowSurface.FactsOverrideForTests = static () =>
            new ImpellerPlatformFacts(
                IsWindows: true, IsLinux: false, IsMacOS: false, IsAndroid: false,
                IsBrowser: false, OsDescription: "test-windows", SessionType: "win32");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, "deep");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, null);
        var vkRan = false;
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = () => vkRan = true;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = static () => true;

        var decision = new ImpellerRenderBackendSelector().Decide();

        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.Equal(ImpellerBackendKind.Gl, ImpellerBackendDiagnostics.SelectedPresentationKind);
        Assert.False(vkRan, "Windows 默认不该跑 Vulkan 深探（空闲烧核回归）");
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.Contains("skipped on Windows by default", StringComparison.Ordinal));
    }

    [Fact]
    public void WindowsVulkan_OptIn_Restores_The_Vulkan_Ladder()
    {
        ImpellerWindowSurface.FactsOverrideForTests = static () =>
            new ImpellerPlatformFacts(
                IsWindows: true, IsLinux: false, IsMacOS: false, IsAndroid: false,
                IsBrowser: false, OsDescription: "test-windows", SessionType: "win32");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, "deep");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, "1");
        try
        {
            ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = static () => true;
            ImpellerRenderBackendSelector.DeepProbeRunnerOverride = static () => false;

            var decision = new ImpellerRenderBackendSelector().Decide();

            Assert.Equal(ImpellerRenderBackend.Impeller, decision);
            Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, null);
        }
    }

    private static bool RunAndFail(string reason)
    {
        ImpellerRenderBackendSelector.SetLastProbeFailure(reason);
        return false;
    }

    [Fact]
    public void VkProbePass_Selects_Vulkan_PresentationKind_And_Never_Touches_The_Gl_Ladder()
    {
        var glRan = false;
        var decision = DecideAs("deep",
            vkRunner: static () => true,
            glRunner: () => glRan = true);

        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);
        Assert.False(glRan, "vk 过后 GL 阶梯不该被碰");
        Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog, l => l.StartsWith("decision: Impeller (vulkan)", StringComparison.Ordinal));
        // vk pass landed in the cache under its own kind
        Assert.True(ImpellerProbeCache.TryTakeCachedPass(out var cachedKind, out _));
        Assert.Equal("vk", cachedKind);
    }

    [Fact]
    public void VkProbeFail_GlProbePass_Selects_Gl_Not_Skia()
    {
        var decision = DecideAs("deep",
            vkRunner: () => RunAndFail("simulated: Vulkan loader unavailable"),
            glRunner: static () => true);

        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.Equal(ImpellerBackendKind.Gl, ImpellerBackendDiagnostics.SelectedPresentationKind);
        Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("probe-vk: failed — falling through to the GL ladder", StringComparison.Ordinal));
    }

    [Fact]
    public void VkFail_GlFail_Falls_Back_To_Skia_With_The_Gl_Reason()
    {
        var decision = DecideAs("deep",
            vkRunner: () => RunAndFail("simulated: Vulkan loader unavailable"),
            glRunner: () => RunAndFail("simulated: EGL context unavailable"));

        Assert.Equal(ImpellerRenderBackend.Skia, decision);
        // GL 是最后一道失败——FallbackReason 必须是它，不是 vk 的
        Assert.True(ImpellerBackendDiagnostics.FallbackReason.Contains("EGL context unavailable", StringComparison.Ordinal));
        Assert.StartsWith("Skia (Impeller fallback:", ImpellerBackendDiagnostics.Describe());
    }

    [Fact]
    public void VkFail_Does_Not_Erase_A_Still_Valid_Gl_Cached_Pass()
    {
        ImpellerProbeCache.RecordPass("gl");
        DecideAs(null,
            vkRunner: () => RunAndFail("simulated: Vulkan loader unavailable"),
            glRunner: static () => throw new NotSupportedException("gl cache should have skipped this"));

        // vk 的失败只作废 vk 那一格——gl 的有效 pass 必须活着（否则每次 vk
        // 失败都要重付 GL 深探的秒级代价，且 "cached PASS skips the probe"
        // 的既有契约被打破）。
        Assert.True(ImpellerProbeCache.TryTakeCachedPass(out var cachedKind, out _));
        Assert.Equal("gl", cachedKind);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("probe-gl: cached PASS", StringComparison.Ordinal));
    }

    [Fact]
    public void Glonly_Skips_The_Vulkan_Ladder_Even_When_Vulkan_Would_Win()
    {
        // 逃生舱：Vulkan ICD 坏掉的机器上仍然要能走到 GL 路径——glonly 直接
        // 跳过 vk 阶梯（缓存与探针都不看）。
        var vkRan = false;
        var decision = DecideAs("glonly",
            vkRunner: () => vkRan = true,
            glRunner: static () => true);

        Assert.False(vkRan, "glonly 必须跳过 vk 探针");
        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.Equal(ImpellerBackendKind.Gl, ImpellerBackendDiagnostics.SelectedPresentationKind);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("probe-vk: skipped (DASHSTUDIO_RENDERER_PROBE=glonly)", StringComparison.Ordinal));
    }

    [Fact]
    public void GlFail_Does_Not_Erase_A_Still_Valid_Vk_Cached_Pass()
    {
        ImpellerProbeCache.RecordPass("vk");
        // vk 缓存命中 → vk 探针不跑；gl 探针跑且败——vk pass 不许被它作废
        // （下次启动合法地直接走 Vulkan）。
        var decision = DecideAs(null,
            vkRunner: static () => throw new NotSupportedException("vk cache should have skipped this"),
            glRunner: () => RunAndFail("simulated: EGL context unavailable"));

        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);
        Assert.True(ImpellerProbeCache.TryTakeCachedPass(out var cachedKind, out _));
        Assert.Equal("vk", cachedKind);
    }

    [Fact]
    public void Vkdeep_Forces_The_Vk_Probe_Even_With_A_Fresh_Cached_Pass()
    {
        ImpellerProbeCache.RecordPass("vk");
        var vkRan = false;
        DecideAs("vkdeep",
            vkRunner: () => vkRan = true,
            glRunner: static () => throw new NotSupportedException("vk passes; the GL ladder must not run"));

        Assert.True(vkRan, "vkdeep 必须无视 vk 缓存强制重探");
        Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);
    }

    [Fact]
    public void Fresh_Vk_Cached_Pass_Skips_The_Vk_Probe()
    {
        ImpellerProbeCache.RecordPass("vk");
        var vkRan = false;
        DecideAs(null,
            vkRunner: () => vkRan = true,
            glRunner: static () => throw new NotSupportedException("vk passes; the GL ladder must not run"));

        Assert.False(vkRan, "新鲜的 vk PASS 必须跳过 vk 深探");
        Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);
    }

    [Fact]
    public void ProbeLess_Platform_Android_Selects_Gles_And_Skips_Vulkan_With_The_Device_Reason()
    {
        ImpellerWindowSurface.FactsOverrideForTests =
            () => new ImpellerPlatformFacts(false, false, false, true, false, "Android 15", "default");

        var decision = DecideAs(null,
            vkRunner: static () => throw new NotSupportedException("Android Vulkan is opt-in after the 2026-12-20 device finding"),
            glRunner: static () => throw new NotSupportedException("Android GLES has no pre-window probe"));

        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.Equal(ImpellerBackendKind.Gl, ImpellerBackendDiagnostics.SelectedPresentationKind);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("ladder: Android: gl", StringComparison.Ordinal));
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("probe-vk: skipped on Android by default", StringComparison.Ordinal) &&
                 l.Contains("device-verified 2026-12-20", StringComparison.Ordinal));
    }

    [Fact]
    public void Window_Target_Failure_Reason_Channel_Carries_The_Surface_Diagnostic()
    {
        // Linux 真机复验（2026-11-19）发现的诊断覆盖：window-target-failed 的
        // reason 取 ProbeLog[^1]，而失败分支先 Note 真因、随后 Invalidate 又
        // Note 一条——真因被盖住。现在 TryCreate 的 out 参数带回最后一条
        // surface 诊断（无平台句柄场景在 loader/context 之前就失败，全 headless）。
        DecideAs("deep", vkRunner: static () => true, glRunner: static () => throw new NotSupportedException("never"));
        Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);

        var result = ImpellerWindowRenderTarget.TryCreate(
            null, Array.Empty<IPlatformRenderSurface>(), diagnostic: null, out var failureReason);
        Assert.Null(result);
        Assert.True(failureReason.Contains("no IPlatformHandle among the window surfaces", StringComparison.Ordinal));
        Assert.False(failureReason.Contains("probe-cache: invalidated", StringComparison.Ordinal));
    }

    [Fact]
    public void Window_Target_Gl_Path_Reason_Channel_Names_The_Missing_GlContext()
    {
        // kind=Gl（vk 败 + gl 败 → 决策 Skia，呈现 kind 保持 Gl）时同一通道给出
        // GL 路径的真因——两条呈现路共用一个 out 通道。
        DecideAs("deep",
            vkRunner: () => RunAndFail("simulated: Vulkan loader unavailable"),
            glRunner: () => RunAndFail("simulated: EGL context unavailable"));
        Assert.Equal(ImpellerBackendKind.Gl, ImpellerBackendDiagnostics.SelectedPresentationKind);

        var result = ImpellerWindowRenderTarget.TryCreate(
            null, Array.Empty<IPlatformRenderSurface>(), diagnostic: null, out var failureReason);
        Assert.Null(result);
        Assert.True(failureReason.Contains("presentation requires an IGlContext", StringComparison.Ordinal));
    }

    /// <summary>AppBuilder.Configure 需要具体 Application 类型；它不会被
    /// Initialize（UseImpeller 只注册子系统初始化器，从不 Setup）。</summary>
    private sealed class LadderTestApp : Application
    {
        public override void Initialize() { }
    }

    /// <summary>GL 前提相关条目的"文本指纹"。诊断 Note 会把逐字重复条目原地
    /// 收敛成 " [×N]"（条目数不涨），所以"这次调用有没有产生新的前提日志"
    /// 必须比文本而不是比条目数。</summary>
    private static List<string> GlPrerequisiteEntries() =>
        ImpellerBackendDiagnostics.ProbeLog
            .Where(l => l.StartsWith("win32-composition:", StringComparison.Ordinal)
                     || l.StartsWith("x11-gl:", StringComparison.Ordinal))
            .ToList();

    [Fact]
    public void UseImpeller_Vulkan_Kind_Skips_The_Gl_Prerequisites()
    {
        DecideAs("deep", vkRunner: static () => true, glRunner: static () => throw new NotSupportedException("never"));
        Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);

        var before = GlPrerequisiteEntries();
        AppBuilder.Configure<LadderTestApp>().UseImpeller();

        // Vulkan 模式下两条 GL 前提（Win32 组合覆盖 / X11 GL 渲染模式）都不许
        // 跑——DXGI 组合交换链会跟 Vulkan swapchain 争抢同一 HWND 的呈现权。
        // Apply 若被误调，哪怕日志被去重收敛，文本也会变出 " [×N]" 或新行。
        var after = GlPrerequisiteEntries();
        Assert.Equal(before, after);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("presentation: vulkan selected", StringComparison.Ordinal));
    }

    [Fact]
    public void UseImpeller_Gl_Kind_Still_Applies_The_Gl_Prerequisites()
    {
        DecideAs("deep",
            vkRunner: () => RunAndFail("simulated: Vulkan loader unavailable"),
            glRunner: static () => true);
        Assert.Equal(ImpellerBackendKind.Gl, ImpellerBackendDiagnostics.SelectedPresentationKind);

        var before = GlPrerequisiteEntries();
        AppBuilder.Configure<LadderTestApp>().UseImpeller();

        // GL 模式（含默认/未跑选择器）保持既有行为：Apply 必然产生至少一条
        // 前提日志（本机 Windows 真装了 Avalonia.Win32 → "applied"；测试宿主
        // 没部署 Win32 程序集 → "skipped: ... not loadable"——两种都算"跑了"；
        // 去重收敛会把既有行变成 " [×N]"，文本同样会变）。
        var after = GlPrerequisiteEntries();
        Assert.False(before.SequenceEqual(after), "GL 模式必须仍然尝试应用 GL 前提（Apply 要产生前提日志）");
    }
}
