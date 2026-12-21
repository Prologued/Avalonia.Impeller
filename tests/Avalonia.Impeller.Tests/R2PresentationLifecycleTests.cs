using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Avalonia.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R2 车道（窗口呈现与生命周期）——2026-11-18。
// 覆盖：平台分派（Linux 走 GL/EGL，Vulkan swapchain stub 已删）、探测结果
// 缓存（TTL/键/失效/深探覆盖）、选择器"探测失败→可读回落原因"（历史上是
// 空串）、ProbeLog 计时与重复合并、窗口 context 生命周期跟踪器（给 R3 的
// 按 context 纹理缓存做失效通知）、IsYFlipped 翻转矩阵、离屏层无 context
// 的 DL 回放路径、device-lost 接缝。
//
// 真 GL（EGL→Impeller context→FBO wrap→draw/present）在 headless CI 上跑
// 不了——那条路由 DeepProbeRunnerOverride 假体钉"阶梯语义"，真路径的验证
// 协议见 fix-queue/impeller-r2-report.md（真机 DASHSTUDIO_RENDERER_SMOKE）。
// ============================================================================

// 这些测试共享进程级静态（缓存路径覆盖、平台分派覆盖、伪造的窗口
// context 记账），必须彼此串行——挂同一个集合并关掉该集合的并行。
[CollectionDefinition("R2 Serial", DisableParallelization = true)]
public sealed class R2SerialCollectionDefinition { }

[Collection("R2 Serial")]
public sealed class R2SurfaceDispatchTests
{
    private static (ImpellerWindowSurface? Surface, Action Restore) TryCreateAs(
        bool windows, bool linux, IPlatformGraphicsContext? graphicsContext = null)
    {
        var oldWin = ImpellerWindowSurface.IsWindowsOverride;
        var oldLinux = ImpellerWindowSurface.IsLinuxOverride;
        ImpellerWindowSurface.IsWindowsOverride = () => windows;
        ImpellerWindowSurface.IsLinuxOverride = () => linux;
        var surface = ImpellerWindowSurface.TryCreate(graphicsContext, Array.Empty<object>());
        return (surface, () =>
        {
            ImpellerWindowSurface.IsWindowsOverride = oldWin;
            ImpellerWindowSurface.IsLinuxOverride = oldLinux;
        });
    }

    [Fact]
    public void Linux_Dispatches_ToGlPath_AndFailsHonestlyWithoutGlContext()
    {
        // Linux 不再分派到 Vulkan swapchain（stub 已删）：没有 IGlContext 时
        // 走 GL 路径的诚实失败，错误信息点名期望（X11 EGL/GLX、Wayland 未接）。
        var (surface, restore) = TryCreateAs(windows: false, linux: true);
        try
        {
            Assert.Null(surface);
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                l => l.StartsWith("surface-gl: no IGlContext", StringComparison.Ordinal));
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                l => l.Contains("native-Wayland windows are not wired", StringComparison.Ordinal));
        }
        finally { restore(); }
    }

    [Fact]
    public void Windows_Dispatches_ToGlPath()
    {
        var (surface, restore) = TryCreateAs(windows: true, linux: false);
        try
        {
            Assert.Null(surface); // 无 IGlContext（headless），但分派到 GL 路径
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                l => l.StartsWith("surface-gl: no IGlContext", StringComparison.Ordinal));
        }
        finally { restore(); }
    }

    [Fact]
    public void UnwiredPlatform_Reports_NotWired()
    {
        var (surface, restore) = TryCreateAs(windows: false, linux: false);
        try
        {
            Assert.Null(surface);
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                l => l.StartsWith("surface: platform not wired", StringComparison.Ordinal));
        }
        finally { restore(); }
    }

    [Fact]
    public void DisposeThreadAffinity_Policy_IsCreatorThreadOnly()
    {
        // impeller.h：GLES context 只能在创建线程回收。同线程 → 可释放；
        // 异线程 → 策略性泄漏（见 ImpellerWindowSurface.Dispose 的诊断行）。
        Assert.False(ImpellerWindowSurface.ShouldLeakContextOnDispose(42, 42));
        Assert.True(ImpellerWindowSurface.ShouldLeakContextOnDispose(42, 43));
    }
}

[Collection("R2 Serial")]
public sealed class R2ProbeCacheTests : IDisposable
{
    public R2ProbeCacheTests()
    {
        ImpellerProbeCache.PathOverrideForTests = static () => CacheFile;
        ImpellerProbeCache.InvalidateForEnvironmentChange();
    }

    private static string CacheFile { get; } = Path.Combine(
        Path.GetTempPath(), "impeller-r2-probe-cache-" + Guid.NewGuid().ToString("N") + ".txt");

    public void Dispose()
    {
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        ImpellerProbeCache.PathOverrideForTests = null;
    }

    [Fact]
    public void PassRoundTrips_WhileFresh()
    {
        ImpellerProbeCache.RecordPass();
        Assert.True(ImpellerProbeCache.TryTakeCachedPass(out var atUtc));
        Assert.True(Math.Abs((DateTimeOffset.UtcNow - atUtc).TotalMinutes) < 5);
    }

    [Fact]
    public void ExpiredPass_IsIgnored()
    {
        File.WriteAllText(CacheFile,
            $"pass|{ImpellerProbeCache.EnvironmentKey()}|{DateTimeOffset.UtcNow.Subtract(ImpellerProbeCache.Ttl + TimeSpan.FromDays(1)).UtcTicks}");
        Assert.False(ImpellerProbeCache.TryTakeCachedPass(out _));
    }

    [Fact]
    public void FutureDatedPass_IsIgnored()
    {
        // 时钟跳变到未来（age 为负）不当作"永远新鲜"——重新探测。
        File.WriteAllText(CacheFile,
            $"pass|{ImpellerProbeCache.EnvironmentKey()}|{DateTimeOffset.UtcNow.AddYears(1).UtcTicks}");
        Assert.False(ImpellerProbeCache.TryTakeCachedPass(out _));
    }

    [Fact]
    public void WrongEnvironmentKey_IsIgnored()
    {
        File.WriteAllText(CacheFile, $"pass|v2|some-other-native|{DateTimeOffset.UtcNow.UtcTicks}");
        Assert.False(ImpellerProbeCache.TryTakeCachedPass(out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("fail|v2|x|0")]
    public void CorruptOrFailureEntries_AreIgnored(string content)
    {
        File.WriteAllText(CacheFile, content);
        // 只缓存 PASS；读坏行/失败行不抛、不命中。
        Assert.False(ImpellerProbeCache.TryTakeCachedPass(out _));
    }

    [Fact]
    public void Invalidate_DeletesTheFile()
    {
        ImpellerProbeCache.RecordPass();
        Assert.True(File.Exists(CacheFile));
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        Assert.False(File.Exists(CacheFile));
    }

    [Fact]
    public void EnvironmentKey_IsStableAndSpecific()
    {
        var key = ImpellerProbeCache.EnvironmentKey();
        Assert.StartsWith("v2|", key, StringComparison.Ordinal);
        Assert.Contains(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(), key);
    }
}

[Collection("R2 Serial")]
public sealed class R2SelectorFallbackTests : IDisposable
{
    public R2SelectorFallbackTests()
    {
        _cacheFile = Path.Combine(
            Path.GetTempPath(), "impeller-r2-sel-cache-" + Guid.NewGuid().ToString("N") + ".txt");
        ImpellerProbeCache.PathOverrideForTests = () => _cacheFile;
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        _oldRenderer = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        _oldProbe = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable);
        // Contract tests must not fail-safe on the host GPU identity before the
        // mocked GL ladder runs (Linux headless has no readable GPU).
        _oldBlacklist = Environment.GetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable);
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, "off");
        // The GL ladder contract is host-independent: pin the facts to an
        // X11 Linux desktop so a Wayland/headless test runner still exercises
        // the same cached/deep-probe branches instead of silently skipping
        // the GL probe (2026-12-21 Linux CI finding).
        _oldFacts = ImpellerWindowSurface.FactsOverrideForTests;
        ImpellerWindowSurface.FactsOverrideForTests = static () =>
            new ImpellerPlatformFacts(false, true, false, false, false, "test-linux", "x11");
        // 2026-11-19 Vulkan 车道：决策序改为 vk→gl→skia。本类的断言钉的都是
        // **GL 阶梯**的语义，所以 Vulkan 深探在门口统一钉成"失败"——真探针
        // （真实 Vulkan context + 窗口）不属于 headless 单测，且一旦真过了会
        // 直接选中 Vulkan、绕过本类要考的 GL 全部内容。vk→gl 的回落链由
        // VulkanSelectorLadderTests 专门钉。
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = () =>
        {
            ImpellerRenderBackendSelector.SetLastProbeFailure("simulated: Vulkan loader unavailable");
            return false;
        };
        ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
        {
            Name = "r2-selector-tests",
            RenderInterfaceFactory = static () => throw new NotSupportedException("never called during Decide"),
        });
    }

    private readonly string? _oldRenderer;
    private readonly string? _oldProbe;
    private readonly string? _oldBlacklist;
    private readonly Func<ImpellerPlatformFacts>? _oldFacts;
    private readonly string _cacheFile;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, _oldBlacklist);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, _oldRenderer);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, _oldProbe);
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = null;
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = null;
        ImpellerWindowSurface.FactsOverrideForTests = _oldFacts;
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        ImpellerProbeCache.PathOverrideForTests = null;
    }

    [Fact]
    public void DeepProbeFailure_FallsBack_WithReadableReason()
    {
        // 回归：R2 之前深探失败的 FallbackReason 是空串（"Skia (Impeller
        // fallback: )"）——原因通道（SetLastProbeFailure）就是为这条加的。
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, null);
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = () =>
        {
            ImpellerRenderBackendSelector.SetLastProbeFailure("simulated: EGL context unavailable");
            return false;
        };

        var decision = new ImpellerRenderBackendSelector().Decide();

        Assert.Equal(ImpellerRenderBackend.Skia, decision);
        Assert.NotNull(ImpellerBackendDiagnostics.FallbackReason);
        Assert.True(ImpellerBackendDiagnostics.FallbackReason.Contains("EGL context unavailable", StringComparison.Ordinal));
        Assert.StartsWith("Skia (Impeller fallback:", ImpellerBackendDiagnostics.Describe());
    }

    [Fact]
    public void DeepProbeFailure_InvalidatesAnyCachedPass()
    {
        // 直接钉 DeepProbeOpenGl 层的失效语义（经 Decide 反而不行：新鲜的
        // 缓存 PASS 会让 Decide 跳过深探，失败的 runner 根本不会跑）。
        ImpellerProbeCache.RecordPass();
        Assert.True(ImpellerProbeCache.TryTakeCachedPass(out _));
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = () =>
        {
            ImpellerRenderBackendSelector.SetLastProbeFailure("simulated failure");
            return false;
        };

        Assert.False(ImpellerRenderBackendSelector.DeepProbeOpenGl(out var reason));
        Assert.NotEqual("", reason.Trim());
        // 失败绝不留下可被下次启动信任的缓存。
        Assert.False(ImpellerProbeCache.TryTakeCachedPass(out _));
    }

    [Fact]
    public void FreshCachedPass_SkipsDeepProbe_AndSelectsImpeller()
    {
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, null);
        ImpellerProbeCache.RecordPass();
        var probeRan = false;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = () => probeRan = true;

        var decision = new ImpellerRenderBackendSelector().Decide();

        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.False(probeRan, "cached PASS must skip the deep probe");
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("probe-gl: cached PASS", StringComparison.Ordinal));
    }

    [Fact]
    public void ProbeModeDeep_IgnoresCache_AndFailureWins()
    {
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, "deep");
        ImpellerProbeCache.RecordPass();
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = () =>
        {
            ImpellerRenderBackendSelector.SetLastProbeFailure("simulated failure under deep");
            return false;
        };

        var decision = new ImpellerRenderBackendSelector().Decide();

        Assert.Equal(ImpellerRenderBackend.Skia, decision);
        Assert.True(ImpellerBackendDiagnostics.FallbackReason.Contains("simulated failure under deep", StringComparison.Ordinal));
    }
}

[Collection("R2 Serial")]
public sealed class R2ContextLifetimeAndYFlipTests
{
    private static ImpellerContext FabricateContext()
        => (ImpellerContext)FormatterServices.GetUninitializedObject(typeof(ImpellerContext));

    [Fact]
    public void RegisterAndDispose_TracksLatestAndNotifies()
    {
        var a = FabricateContext();
        var b = FabricateContext();
        ImpellerContextLifetime.Register(a);
        ImpellerContextLifetime.Register(b);
        try
        {
            Assert.Equal(2, ImpellerContextLifetime.LiveCount);
            Assert.Same(b, ImpellerContextLifetime.Latest);

            ImpellerContext? notified = null;
            ImpellerContextLifetime.ContextDisposing += OnDisposing;
            try
            {
                ImpellerContextLifetime.NotifyDisposing(a);
                Assert.Same(a, notified);
                Assert.Equal(1, ImpellerContextLifetime.LiveCount);
                Assert.Same(b, ImpellerContextLifetime.Latest); // b 还活着
            }
            finally
            {
                ImpellerContextLifetime.ContextDisposing -= OnDisposing;
            }

            void OnDisposing(ImpellerContext c) => notified = c;
        }
        finally
        {
            // 清干净，别把伪造 context 留给同进程的其他测试（Latest 会被
            // ImpellerRenderInterface.Context 解析到）。
            ImpellerContextLifetime.NotifyDisposing(b);
        }
        Assert.Equal(0, ImpellerContextLifetime.LiveCount);
    }

    [Fact]
    public void NotifyUnknownContext_IsHarmless()
    {
        var before = ImpellerContextLifetime.LiveCount;
        ImpellerContextLifetime.NotifyDisposing(FabricateContext());
        Assert.Equal(before, ImpellerContextLifetime.LiveCount);
    }

    [Fact]
    public void YFlip_NoFlipIs_Null()
    {
        Assert.Null(ImpellerYFlip.WrapMatrixFor(isYFlipped: false, new PixelSize(800, 600)));
    }

    [Fact]
    public void YFlip_MatrixReflectsRowsAroundHeight()
    {
        // 行向量约定（与核心车道原生探针钉死的 M41/M42 平移一致）：
        // y' = height - y → M22=-1、M42=height。
        var m = ImpellerYFlip.WrapMatrixFor(isYFlipped: true, new PixelSize(800, 600))!.Value.Matrix;
        Assert.Equal(1f, m.M11);
        Assert.Equal(-1f, m.M22);
        Assert.Equal(0f, m.M41);
        Assert.Equal(600f, m.M42);
        Assert.Equal(1f, m.M44);
        Assert.Equal(0f, m.M12); // 不碰 X 轴
        Assert.Equal(0f, m.M21);
    }
}

[Collection("R2 Serial")]
public sealed class R2RenderInterfaceContextTests
{
    [Fact]
    public void ParameterlessCtor_DoesNotProbeAndResolvesWindowContextFirst()
    {
        // B-8 归一：默认构造不再自建探测 context（报告说明窗口优先）；
        // 有活窗口 context 时 Context 解析到它。
        using var api = new ImpellerRenderInterface();
        Assert.NotEmpty(api.StartupReport);
        Assert.True(api.StartupReport[0].Contains("窗口优先", StringComparison.Ordinal));

        var fake = (ImpellerContext)FormatterServices.GetUninitializedObject(typeof(ImpellerContext));
        ImpellerContextLifetime.Register(fake);
        try
        {
            Assert.Same(fake, api.Context);
        }
        finally
        {
            ImpellerContextLifetime.NotifyDisposing(fake);
        }
    }

    [Fact]
    public void OffscreenLayer_WithoutContext_RecordsAndReplaysDisplayList()
    {
        // 无窗口（也就无 context）时离屏层必须照常工作：纯 DL 记录路径，
        // 不因缺 context 抛——这是"接口不再自建 context"后的兜底语义。
        using var api = new ImpellerRenderInterface(probeForContext: false);
        var backendContext = api.CreateBackendContext(null);
        var layer = backendContext.CreateOffscreenRenderTarget(new PixelSize(8, 8), new Vector(96, 96),
            enableTextAntialiasing: true);
        var impellerLayer = Assert.IsAssignableFrom<ImpellerOffscreenLayerImpl>(layer);
        Assert.Equal(0, impellerLayer.Version);

        var dc = layer.CreateDrawingContext();
        dc.Clear(Colors.Red);
        dc.Dispose();

        Assert.Equal(1, impellerLayer.Version); // DL 已产出（回放在 DrawBitmap 路径）
    }

    [Fact]
    public void DeviceLostHook_FeedsIsLost()
    {
        // device-lost 接缝：默认 false；挂钩后如实上报（真丢失源待接 EGL）。
        using var api = new ImpellerRenderInterface(probeForContext: false);
        var backendContext = api.CreateBackendContext(null);
        Assert.False(backendContext.IsLost);
        ImpellerRenderInterface.DeviceLostHook = static () => true;
        try
        {
            Assert.True(backendContext.IsLost);
        }
        finally
        {
            ImpellerRenderInterface.DeviceLostHook = null;
        }
    }
}

[Collection("R2 Serial")]
public sealed class R2DiagnosticsTests
{
    [Fact]
    public void Note_AppendsElapsedMsDelta()
    {
        var marker = "r2-timing-" + Guid.NewGuid().ToString("N")[..8];
        ImpellerBackendDiagnostics.Note(marker, "step");
        var entry = Assert.Single(ImpellerBackendDiagnostics.ProbeLog, l => l.StartsWith(marker + ":", StringComparison.Ordinal));
        Assert.Matches(new Regex(@"\(\+\d+ms\)$"), entry);
    }

    [Fact]
    public void RepeatedIdenticalNotes_CollapseInPlace()
    {
        // 每帧重试的 render-target 失败曾把日志灌到数千行——同文合并成 ×N。
        var marker = "r2-dedup-" + Guid.NewGuid().ToString("N")[..8];
        ImpellerBackendDiagnostics.Note(marker, "same");
        ImpellerBackendDiagnostics.Note(marker, "same");
        ImpellerBackendDiagnostics.Note(marker, "same");
        var entries = ImpellerBackendDiagnostics.ProbeLog
            .Where(l => l.StartsWith(marker + ":", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(entries);
        Assert.True(entries[0].Contains("[×3]", StringComparison.Ordinal));
    }
}
