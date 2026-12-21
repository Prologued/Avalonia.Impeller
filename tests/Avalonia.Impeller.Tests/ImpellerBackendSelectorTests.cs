using Avalonia.Impeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

[CollectionDefinition("ProcessEnvSerial", DisableParallelization = true)]
public sealed class ProcessEnvSerialCollectionDefinition { }

/// <summary>
/// I4 车道：后端选择器的降级阶梯。核心性质——**默认永远 Skia**、**impeller
/// 请求的任何失败都带着可读原因回落**、诊断阶梯被忠实记录。环境变量在
/// finally 里还原（进程内共享，别的测试类可能读它）。
/// </summary>
[Collection("ProcessEnvSerial")]
public sealed class ImpellerBackendSelectorTests
{
    private static string? WithRenderer(string? value, out Action restore)
    {
        var old = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, value);
        restore = () => Environment.SetEnvironmentVariable(
            ImpellerRenderBackendSelector.EnvironmentVariable, old);
        return value;
    }

    [Fact]
    public void Unset_Requests_Skia_Without_FallbackReason()
    {
        Action restore;
        WithRenderer(null, out restore);
        try
        {
            var decision = new ImpellerRenderBackendSelector().Decide();
            Assert.Equal(ImpellerRenderBackend.Skia, decision);
            Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
            Assert.Equal("Skia", ImpellerBackendDiagnostics.Describe());
            // 默认路径一步都不探测——决策日志只有 request/decision 两步。
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog, l => l.StartsWith("request:"));
        }
        finally { restore(); }
    }

    [Theory]
    [InlineData("skia")]
    [InlineData("SKIA")]
    [InlineData(" skia ")]
    public void ExplicitSkia_Keeps_Skia(string value)
    {
        Action restore;
        WithRenderer(value, out restore);
        try
        {
            Assert.Equal(ImpellerRenderBackend.Skia, new ImpellerRenderBackendSelector().Decide());
            Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
        }
        finally { restore(); }
    }

    [Theory]
    [InlineData("directx")]
    [InlineData("vulkan")]
    public void GarbageValue_Falls_Back_With_Reason(string value)
    {
        Action restore;
        WithRenderer(value, out restore);
        try
        {
            Assert.Equal(ImpellerRenderBackend.Skia, new ImpellerRenderBackendSelector().Decide());
            Assert.NotNull(ImpellerBackendDiagnostics.FallbackReason);
            Assert.Contains("unknown", ImpellerBackendDiagnostics.FallbackReason);
            Assert.StartsWith("Skia (Impeller fallback:", ImpellerBackendDiagnostics.Describe());
        }
        finally { restore(); }
    }

    [Fact]
    public void EmptyValue_Is_Treated_As_Unset_Default_Skia()
    {
        // 空串按未设处理（许多启动器会 SET 但给空值）——缺省零行为变化。
        Action restore;
        WithRenderer("", out restore);
        try
        {
            Assert.Equal(ImpellerRenderBackend.Skia, new ImpellerRenderBackendSelector().Decide());
            Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
        }
        finally { restore(); }
    }

    [Fact]
    public void ImpellerRequest_Without_Integration_Degrades_ToSkia_WithReason()
    {
        // 测试宿主里无法保证别车道测试没注册过 integration（进程内静态），
        // 所以先把注册状态摘下来、结束后原样还原：本断言只属于"无注册"的
        // 进程态（与 Initialize_Without_Integration_Throws_Pointed_Message 同因）。
        var savedIntegration = ImpellerBackendDiagnostics.TryGetIntegration();
        ImpellerBackendDiagnostics.RestoreIntegration(null);
        Action restore;
        WithRenderer("impeller", out restore);
        var oldProbe = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, "fast");
        try
        {
            var decision = new ImpellerRenderBackendSelector().Decide();
            Assert.Equal(ImpellerRenderBackend.Skia, decision);
            Assert.NotNull(ImpellerBackendDiagnostics.FallbackReason);
            Assert.NotEqual("", ImpellerBackendDiagnostics.FallbackReason.Trim());
            // 阶梯至少走到了 native 探测那一步并被记录。
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog, l => l.StartsWith("native:"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, oldProbe);
            restore();
            ImpellerBackendDiagnostics.RestoreIntegration(savedIntegration);
        }
    }

    [Fact]
    public void IntegrationRegistration_RoundTrips()
    {
        var saved = ImpellerBackendDiagnostics.TryGetIntegration();
        var integration = new ImpellerRenderIntegration
        {
            Name = "selector-test",
            RenderInterfaceFactory = static () => throw new NotSupportedException("never called here"),
        };
        try
        {
            ImpellerBackendDiagnostics.RegisterIntegration(integration);
            Assert.Same(integration, ImpellerBackendDiagnostics.TryGetIntegration());
        }
        finally
        {
            // 不还原就会把 witness integration 泄漏给后续用例（2026-11-24 实证：
            // 后面的 degrade-to-Skia 断言读到"core available"直接翻红）。
            ImpellerBackendDiagnostics.RestoreIntegration(saved);
        }
    }

    [Fact]
    public void Initialize_Without_Integration_Throws_Pointed_Message()
    {
        // UseImpeller() 的初始化器在缺 core 时必须大声失败（库误用要响），
        // 而"app 永不白屏"由选择器保证——选择器不会在 core 缺席时选中 impeller。
        // 进程内静态注册可能被别的用例留下；先摘下来、结束后原样还原，
        // 让本断言真的跑在"无注册"状态（而不是靠跳过来掩盖）。
        var savedIntegration = ImpellerBackendDiagnostics.TryGetIntegration();
        ImpellerBackendDiagnostics.RestoreIntegration(null);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(ImpellerPlatformBackend.Initialize);
            Assert.Contains("RegisterIntegration", ex.Message);
        }
        finally
        {
            ImpellerBackendDiagnostics.RestoreIntegration(savedIntegration);
        }
    }
}
