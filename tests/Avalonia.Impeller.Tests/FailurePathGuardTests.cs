using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L119（2026-12-17，车道 L84-impeller-2 二轮）：失败路径守卫。
//
// 这一组只补**此前没有证人**的失败/降级分支，不改既有断言：
//
//   1. 分层诚实不变量（纯函数，零 native）：平台矩阵说"支持"时，桥接层必须
//      真的有对应的表面描述符与 WSI 扩展名；说"不支持"时必须给出非空原因且
//      不冒充有呈现路径。这条守的正是"有原生库 ≠ 支持"的失败类别。
//   2. 选择器的两条新阶梯尾（I27 2026-12-15 加的分支，此前无 Decide 级证人）：
//      macOS vk 深探失败 → 没有 GL 级 → Skia，原因同时点名 vk 失败与"无 GL 桥"；
//      Browser 空阶梯 → Skia，原因取 GL 矩阵结论。
//   3. 探针缓存的降级语义：旧三字段行解析为 "gl"、按 kind 作废只删自己那一格、
//      无 kind 作废全清。
//
// 进程级静态（环境变量、探针缓存路径、facts 覆盖、runner 接缝、诊断）→
// 与 VulkanSelectorLadderTests 同一串行集合，逐项在 Dispose 还原。
// ============================================================================

[Collection("Vulkan Serial")]
public sealed class FailurePathGuardTests : IDisposable
{
    private readonly string _cacheFile;
    private readonly string? _oldRenderer;
    private readonly string? _oldProbe;
    private readonly string? _oldAliasRenderer;
    private readonly string? _oldAliasProbe;
    private readonly string? _oldVkOptIn;
    private readonly string? _oldAliasVkOptIn;
    private readonly string? _oldBlacklist;
    private readonly Func<ImpellerPlatformFacts>? _oldFacts;
    private readonly ImpellerRenderIntegration? _oldIntegration;

    public FailurePathGuardTests()
    {
        _cacheFile = Path.Combine(
            Path.GetTempPath(), "impeller-l119-cache-" + Guid.NewGuid().ToString("N") + ".txt");
        ImpellerProbeCache.PathOverrideForTests = () => _cacheFile;

        _oldRenderer = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        _oldProbe = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable);
        _oldAliasRenderer = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.AliasEnvironmentVariable);
        _oldAliasProbe = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.AliasProbeModeVariable);
        _oldVkOptIn = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable);
        _oldAliasVkOptIn = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.AliasVulkanOptInVariable);
        _oldBlacklist = Environment.GetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable);
        _oldFacts = ImpellerWindowSurface.FactsOverrideForTests;
        _oldIntegration = ImpellerBackendDiagnostics.TryGetIntegration();

        // 别名优先：宿主环境里若有残留别名，会让本类显式设置的 legacy 值失效。
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasEnvironmentVariable, null);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasProbeModeVariable, null);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasVulkanOptInVariable, null);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, null);

        // 本机 GPU 身份不该左右这些用例：黑名单表关掉（IsBlocked 走
        // "table disabled → pass"），读不到身份的机器也不再 fail-safe 提前回退。
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, "off");

        ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
        {
            Name = "l119-failure-path-tests",
            RenderInterfaceFactory = static () => throw new NotSupportedException("never called during Decide"),
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, _oldRenderer);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, _oldProbe);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasEnvironmentVariable, _oldAliasRenderer);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasProbeModeVariable, _oldAliasProbe);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, _oldVkOptIn);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasVulkanOptInVariable, _oldAliasVkOptIn);
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, _oldBlacklist);
        ImpellerWindowSurface.FactsOverrideForTests = _oldFacts;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = null;
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = null;
        ImpellerProbeCache.PathOverrideForTests = null;
        ImpellerBackendDiagnostics.RestoreIntegration(_oldIntegration);
    }

    private static ImpellerPlatformFacts Facts(
        bool win = false, bool linux = false, bool mac = false, bool android = false, bool browser = false,
        string os = "test-os", string session = "x11") =>
        new(win, linux, mac, android, browser, os, session);

    private static readonly (string Name, ImpellerPlatformFacts Facts)[] AllPlatforms =
    [
        ("Windows", Facts(win: true, os: "Windows", session: "win32")),
        ("Linux X11", Facts(linux: true, os: "Linux", session: "x11")),
        ("Linux Wayland session", Facts(linux: true, os: "Linux", session: "wayland")),
        ("macOS", Facts(mac: true, os: "Darwin", session: "cocoa")),
        ("Android", Facts(android: true, os: "Android", session: "default")),
        ("Browser", Facts(browser: true, os: "wasm", session: "browser")),
        ("unknown", Facts(os: "FreeBSD", session: "x11")),
    ];

    // ------------------------------------------------------------------
    // 1 · 分层诚实：矩阵说支持 ⇒ 桥接层真有描述符与 WSI 扩展名
    // ------------------------------------------------------------------

    [Fact]
    public void Supported_Platforms_Have_A_Bridge_Descriptor_And_Wsi_Extension()
    {
        foreach (var (name, facts) in AllPlatforms)
        {
            var vulkan = ImpellerPlatformMatrix.DescribeVulkan(facts);
            if (!vulkan.IsSupported)
                continue;

            var descriptor = ImpellerVulkanNative.DescriptorFor(vulkan.WindowSystem);
            Assert.False(string.IsNullOrEmpty(descriptor),
                $"{name}：Vulkan 矩阵声称支持，但没有桥接描述符（矩阵与桥接表漂移）");
            Assert.True(ImpellerVulkanNative.SurfaceFunctionForDescriptor(descriptor, out var function, out _),
                $"{name}：描述符 '{descriptor}' 没有表面创建函数");
            Assert.False(string.IsNullOrEmpty(function));
            Assert.False(string.IsNullOrEmpty(ImpellerVulkanNative.RequiredWsiExtensionForDescriptor(descriptor)),
                $"{name}：描述符 '{descriptor}' 没有对应 WSI 扩展名");

            // 矩阵支持但描述符为空 = "有原生库就当支持"的失败类别，反之亦然。
            var unsupported = ImpellerPlatformMatrix.DescribeVulkan(Facts(os: "SomeOS", session: "default"));
            Assert.False(unsupported.IsSupported);
            Assert.True(string.IsNullOrEmpty(ImpellerVulkanNative.DescriptorFor(unsupported.WindowSystem)),
                "不在矩阵内的平台不该有 Vulkan 桥接描述符");
        }
    }

    [Fact]
    public void Gl_Support_Only_Lists_Wrapped_Fbo_Window_Systems()
    {
        foreach (var (name, facts) in AllPlatforms)
        {
            var gl = ImpellerPlatformMatrix.Describe(facts);
            if (!gl.IsSupported)
                continue;
            Assert.True(
                gl.WindowSystem is ImpellerWindowSystem.Win32
                    or ImpellerWindowSystem.X11
                    or ImpellerWindowSystem.Wayland
                    or ImpellerWindowSystem.Android,
                $"{name}：GL 矩阵支持只应出现在 wrapped-FBO 的窗口系统上（Android 走 " +
                $"EglGlPlatformSurface，2026-12-20 真机验证），实际 {gl.WindowSystem}");
        }
    }

    [Fact]
    public void Every_Matrix_Branch_Explains_Itself_NeverAnEmptyReason()
    {
        foreach (var (name, facts) in AllPlatforms)
        {
            foreach (var info in new[]
                     {
                         ImpellerPlatformMatrix.Describe(facts),
                         ImpellerPlatformMatrix.DescribeVulkan(facts),
                     })
            {
                Assert.False(string.IsNullOrWhiteSpace(info.Title), $"{name}：平台名不可为空");
                if (info.IsSupported)
                {
                    Assert.False(string.IsNullOrWhiteSpace(info.Path),
                        $"{name}：支持的平台必须写清呈现路径");
                    Assert.True(string.IsNullOrEmpty(info.Reason),
                        $"{name}：支持的平台不该带不支持原因");
                }
                else
                {
                    Assert.False(string.IsNullOrWhiteSpace(info.Reason),
                        $"{name}：不支持的平台必须给出非空原因（R2 的空原因 bug）");
                    Assert.True(string.IsNullOrEmpty(info.Path),
                        $"{name}：不支持的平台不该宣称呈现路径");
                }
            }
        }
    }

    [Fact]
    public void UnsupportedException_FromSupportedInfo_SaysSoInsteadOfInventingAReason()
    {
        var supported = ImpellerPlatformMatrix.Describe(Facts(win: true, os: "Windows", session: "win32"));
        Assert.True(supported.IsSupported);
        var ex = new ImpellerPlatformUnsupportedException(supported);
        Assert.Equal("Windows", ex.Platform);
        Assert.Contains("platform reported as supported", ex.Reason, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // 2 · 选择器阶梯尾（I27 的新分支，Decide 级证人）
    // ------------------------------------------------------------------

    private ImpellerRenderBackend DecideAs(string? probeMode, Func<bool> vkRunner, Func<bool> glRunner)
    {
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, probeMode);
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = vkRunner;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = glRunner;
        return new ImpellerRenderBackendSelector().Decide();
    }

    private static bool RunAndFail(string reason)
    {
        ImpellerRenderBackendSelector.SetLastProbeFailure(reason);
        return false;
    }

    [Fact]
    public void MacOs_VkProbeFails_NoGlRung_FallsBackToSkia_NamingBothGaps()
    {
        // 真 native 库与深探都在真机上：CI 没有 Vulkan/EGL，阶梯用 runner 接缝钉住。
        if (!ImpellerRenderBackendSelector.ProbeNativeLibrary(out _))
            Assert.Skip("native impeller library unavailable on this host");

        ImpellerWindowSurface.FactsOverrideForTests =
            () => Facts(mac: true, os: "Darwin 24.0.0", session: "cocoa");

        var decision = DecideAs("deep",
            vkRunner: () => RunAndFail("simulated: MoltenVK loader unavailable"),
            glRunner: static () => throw new NotSupportedException("macOS has no GL rung — must not run"));

        Assert.Equal(ImpellerRenderBackend.Skia, decision);
        var reason = ImpellerBackendDiagnostics.FallbackReason;
        Assert.NotNull(reason);
        // 机器级原因在前，平台级"无 GL 桥"并列在后（I27 定型的文案形状）。
        Assert.Contains("MoltenVK loader unavailable", reason, StringComparison.Ordinal);
        Assert.Contains("no GL bridge either", reason, StringComparison.Ordinal);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("probe-vk: failed", StringComparison.Ordinal));
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("platform: unsupported", StringComparison.Ordinal));
    }

    [Fact]
    public void Browser_EmptyLadder_SelectsSkia_WithTheGlMatrixReason()
    {
        if (!ImpellerRenderBackendSelector.ProbeNativeLibrary(out _))
            Assert.Skip("native impeller library unavailable on this host");

        ImpellerWindowSurface.FactsOverrideForTests =
            () => Facts(browser: true, os: "Browser (WebAssembly)", session: "browser");

        var decision = DecideAs(null,
            vkRunner: static () => throw new NotSupportedException("Browser has no Vulkan bridge"),
            glRunner: static () => throw new NotSupportedException("Browser has no GL bridge"));

        Assert.Equal(ImpellerRenderBackend.Skia, decision);
        Assert.Contains("WebAssembly", ImpellerBackendDiagnostics.FallbackReason!, StringComparison.Ordinal);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("ladder: Browser: (no presentation rung) → skia", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // 3 · 探针缓存的降级语义（失败路径不得把别的 kind 的有效 PASS 拖下水）
    // ------------------------------------------------------------------

    [Fact]
    public void ProbeCache_LegacyThreeFieldLine_ParsesAsGlKind()
    {
        // Vulkan 车道之前的格式：pass|<envkey>|<ticks>（只有 GL 探针存在过）。
        File.WriteAllText(_cacheFile,
            $"pass|{ImpellerProbeCache.EnvironmentKey()}|{DateTimeOffset.UtcNow.UtcTicks}");

        Assert.True(ImpellerProbeCache.TryTakeCachedPass(out var kind, out _));
        Assert.Equal("gl", kind);
    }

    [Fact]
    public void ProbeCache_KindAwareInvalidation_LeavesTheOtherKindsPassAlive()
    {
        ImpellerProbeCache.RecordPass("vk");

        // GL 的失败不是 vk 那一格的错：文件必须还在、kind 仍是 vk。
        ImpellerProbeCache.InvalidateForEnvironmentChange("gl");
        Assert.True(File.Exists(_cacheFile));
        Assert.True(ImpellerProbeCache.TryTakeCachedPass(out var kind, out _));
        Assert.Equal("vk", kind);

        // 轮到自己才删。
        ImpellerProbeCache.InvalidateForEnvironmentChange("vk");
        Assert.False(File.Exists(_cacheFile));
    }

    [Fact]
    public void ProbeCache_InvalidateWithoutKind_WipesTheFile()
    {
        ImpellerProbeCache.RecordPass("gl");
        Assert.True(File.Exists(_cacheFile));

        // 窗口表面失败的 catch-all：无 kind = 无条件作废（下次启动重探）。
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        Assert.False(File.Exists(_cacheFile));
    }
}
