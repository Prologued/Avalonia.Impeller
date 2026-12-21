using Avalonia.Impeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// R3 性能-4（2026-12-01 perf-infra-lite）的证人：GPU 驱动黑名单与回退。
/// 三个层次——表条目匹配（纯函数）、<see cref="ImpellerGpuBlacklist.IsBlocked"/>
/// 判定（collector 测试缝注入假适配器，不碰真系统）、选择器整链
/// （黑名单命中 → Skia，深探测定格不动）。环境变量与测试缝都在 finally
/// 还原（进程内共享）。
/// </summary>
[Collection("ProcessEnvSerial")]
public sealed class ImpellerGpuBlacklistTests : IDisposable
{
    // 产品常量的唯一事实源：名字只在这里定义一次，测试不再硬编码旧前缀。
    private const string ConfigVar = ImpellerGpuBlacklist.ConfigVariable;
    private readonly string? _originalConfig = Environment.GetEnvironmentVariable(ConfigVar);

    public void Dispose() => Environment.SetEnvironmentVariable(ConfigVar, _originalConfig);

    private static ImpellerGpuFacts Facts(string vendor = "", string device = "", string driver = "") =>
        new(vendor, device, driver, "test");

    // ────────────────────────── 表条目匹配 ──────────────────────────

    [Theory]
    [InlineData("Intel", "Intel(R) HD Graphics 3000", "9.17.10.4229")]
    [InlineData("Intel Corporation", "Intel(R) HD Graphics 2500", "8.15.10.2712")]
    public void LegacyIntelIgpu_MatchesBuiltInEntry(string vendor, string device, string driver)
    {
        Assert.Contains(ImpellerGpuBlacklist.DefaultTable, e => e.Matches(Facts(vendor, device, driver)));
    }

    [Fact]
    public void ModernConfigs_DoNotMatchAnyBuiltInEntry()
    {
        ImpellerGpuFacts[] moderns =
        [
            Facts("NVIDIA", "NVIDIA GeForce RTX 4070", "556.12"),
            Facts("AMD", "AMD Radeon RX 7900 XTX", "32.0.11021"),
            Facts("Intel", "Intel(R) Arc(TM) A770 Graphics", "31.0.101.4676"),
            Facts("NVIDIA", "NVIDIA GeForce GTX 1060 6GB", "466.27"),
        ];
        Assert.All(moderns, f =>
            Assert.DoesNotContain(ImpellerGpuBlacklist.DefaultTable, e => e.Matches(f)));
    }

    [Fact]
    public void OldNvidiaDriver_MatchesByDriverVersion()
    {
        // 411.31 < 456 → 驱动版本形状命中，设备名无关（GTX 760 是老卡，
        // 但这条测的是"版本单边命中"）。
        Assert.Contains(ImpellerGpuBlacklist.DefaultTable,
            e => e.Matches(Facts("NVIDIA", "NVIDIA GeForce GTX 760", "411.31")));
    }

    [Fact]
    public void AmdLegacyRadeon_MatchesBuiltInEntry()
    {
        Assert.Contains(ImpellerGpuBlacklist.DefaultTable,
            e => e.Matches(Facts("ATI Technologies Inc.", "AMD Radeon HD 7900 Series", "8.970.100.0")));
    }

    [Fact]
    public void EmptyFieldPattern_IsWildcard()
    {
        var entry = new ImpellerGpuBlacklistEntry("", "Totally Made Up Card", "", "test wildcard");
        Assert.True(entry.Matches(Facts("AnyVendor", "Totally Made Up Card", "1.0")));
        Assert.False(entry.Matches(Facts("AnyVendor", "Something Else", "1.0")));
    }

    [Fact]
    public void InvalidFieldPattern_NeverMatches_NotWildcard()
    {
        // 坏正则必须"永不匹配"而不是退化成通配——通配会把每台机器都拉黑。
        var entry = new ImpellerGpuBlacklistEntry("([", "", "", "test invalid");
        Assert.False(entry.Matches(Facts("Intel", "Intel(R) HD Graphics 3000", "1.0")));
    }

    // ────────────────────────── env 覆盖 ──────────────────────────

    [Fact]
    public void ConfigUnset_YieldsBuiltInTable()
    {
        Environment.SetEnvironmentVariable(ConfigVar, null);
        Assert.Same(ImpellerGpuBlacklist.DefaultTable, ImpellerGpuBlacklist.LoadTable());
    }

    [Fact]
    public void ConfigOff_DisablesBlacklist()
    {
        foreach (var value in new[] { "off", "none", "0" })
        {
            Environment.SetEnvironmentVariable(ConfigVar, value);
            Assert.Empty(ImpellerGpuBlacklist.LoadTable());
        }
    }

    [Fact]
    public void ConfigToken_MatchesCombinedFactsLine()
    {
        Environment.SetEnvironmentVariable(ConfigVar, "Radeon.*HD");
        var table = ImpellerGpuBlacklist.LoadTable();

        var entry = Assert.Single(table);
        Assert.Contains("user blacklist", entry.Reason);
        Assert.True(entry.Matches(Facts("AMD", "AMD Radeon HD 7900 Series", "8.97")));
        // 单 token 是对整行（vendor | device | driver）做正则：任一字段都能点着。
        Assert.True(entry.Matches(Facts("AMD", "RX 9000", "Radeon HD fake-driver-shape 1.0")));
        Assert.False(entry.Matches(Facts("NVIDIA", "GeForce RTX 4070", "556.12")));
    }

    [Fact]
    public void ConfigInvalidToken_IsIgnoredNotWildcard()
    {
        Environment.SetEnvironmentVariable(ConfigVar, "([");
        var table = ImpellerGpuBlacklist.LoadTable();

        Assert.Single(table); // 条目在，但永不匹配
        Assert.False(table[0].Matches(Facts("Intel", "Intel(R) HD Graphics 3000", "1.0")));
    }

    // ────────────────────────── IsBlocked 判定 ──────────────────────────

    [Fact]
    public void BlacklistedAdapter_Blocks_WithReasonNamingEntryAndFacts()
    {
        ImpellerGpuBlacklist.CollectorOverrideForTests = () =>
            (new[] { Facts("Intel", "Intel(R) HD Graphics 3000", "9.17") }, HasReader: true);
        try
        {
            Assert.True(ImpellerGpuBlacklist.IsBlocked(out var reason));
            Assert.True(reason.Contains("blacklisted GPU driver", StringComparison.Ordinal));
            Assert.True(reason.Contains("Sandy", StringComparison.Ordinal));   // 家族原因入文
            Assert.True(reason.Contains("HD Graphics 3000", StringComparison.Ordinal)); // 命中的适配器入文
        }
        finally { ImpellerGpuBlacklist.CollectorOverrideForTests = null; }
    }

    [Fact]
    public void IdentityUnavailable_OnPlatformWithReader_FailsSafe()
    {
        // 有读取器却一个适配器都没读到：无法排除黑名单 → 宁可回退也不赌。
        ImpellerGpuBlacklist.CollectorOverrideForTests = () => (Array.Empty<ImpellerGpuFacts>(), HasReader: true);
        try
        {
            Assert.True(ImpellerGpuBlacklist.IsBlocked(out var reason));
            Assert.True(reason.Contains("unknown", StringComparison.Ordinal));
            Assert.True(reason.Contains(ConfigVar, StringComparison.Ordinal)); // 逃生门写进原因
        }
        finally { ImpellerGpuBlacklist.CollectorOverrideForTests = null; }
    }

    [Fact]
    public void NoReaderPlatform_SkipsBlacklist()
    {
        ImpellerGpuBlacklist.CollectorOverrideForTests = () => (Array.Empty<ImpellerGpuFacts>(), HasReader: false);
        try
        {
            Assert.False(ImpellerGpuBlacklist.IsBlocked(out var reason));
            Assert.Equal("", reason);
        }
        finally { ImpellerGpuBlacklist.CollectorOverrideForTests = null; }
    }

    [Fact]
    public void DisabledTable_BlocksNothing_EvenForKnownBadAdapter()
    {
        // 逃生门本身要有证人：off 之后明知是问题形状的适配器也放行。
        Environment.SetEnvironmentVariable(ConfigVar, "off");
        ImpellerGpuBlacklist.CollectorOverrideForTests = () =>
            (new[] { Facts("Intel", "Intel(R) HD Graphics 3000", "9.17") }, HasReader: true);
        try
        {
            Assert.False(ImpellerGpuBlacklist.IsBlocked(out var reason));
            Assert.Equal("", reason);
        }
        finally { ImpellerGpuBlacklist.CollectorOverrideForTests = null; }
    }

    // ────────────────────────── 选择器整链 ──────────────────────────

    [Fact]
    public void Selector_BlacklistHit_FallsBackToSkia_BeforeAnyDeepProbe()
    {
        ImpellerGpuBlacklist.CollectorOverrideForTests = () =>
            (new[] { Facts("Intel", "Intel(R) HD Graphics 3000", "9.17") }, HasReader: true);
        var oldRenderer = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        var oldProbe = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable);
        var oldIntegration = ImpellerBackendDiagnostics.TryGetIntegration();
        var probeLogBefore = ImpellerBackendDiagnostics.ProbeLog.Count;
        var deepProbeRan = false;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = () => { deepProbeRan = true; return true; };
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, "deep");
        ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
        {
            Name = "gpu-blacklist-test",
            RenderInterfaceFactory = static () => throw new NotSupportedException("never called here"),
        });
        try
        {
            var decision = new ImpellerRenderBackendSelector().Decide();

            Assert.Equal(ImpellerRenderBackend.Skia, decision);
            Assert.True((ImpellerBackendDiagnostics.FallbackReason ?? "").Contains("blacklisted GPU driver", StringComparison.Ordinal));
            Assert.False(deepProbeRan); // 深探测定格不动——黑名单先于一切真上下文
            // 本次决策没有新增任何 probe-gl / probe-vk 阶梯步骤（快照对比，
            // 不受同进程早前测试的旧日志行干扰）。
            var probeLogAfter = ImpellerBackendDiagnostics.ProbeLog;
            Assert.DoesNotContain(probeLogAfter.Skip(probeLogBefore),
                l => l.StartsWith("probe-gl:", StringComparison.Ordinal));
            Assert.DoesNotContain(probeLogAfter.Skip(probeLogBefore),
                l => l.StartsWith("probe-vk:", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerRenderBackendSelector.DeepProbeRunnerOverride = null;
            ImpellerGpuBlacklist.CollectorOverrideForTests = null;
            ImpellerBackendDiagnostics.RestoreIntegration(oldIntegration);
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, oldRenderer);
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, oldProbe);
        }
    }

    [Fact]
    public void Selector_BlacklistHit_OverridesFreshProbeCache()
    {
        // 探测缓存挡不住黑名单：cached PASS 也不许跳过驱动闸。
        // （缓存文件走 PathOverrideForTests 指到本测试的临时文件。）
        var cachePath = Path.Combine(Path.GetTempPath(), "ds-gpu-blk-cache-" + Guid.NewGuid().ToString("N"));
        ImpellerProbeCache.PathOverrideForTests = () => cachePath;
        ImpellerGpuBlacklist.CollectorOverrideForTests = () =>
            (new[] { Facts("NVIDIA", "NVIDIA GeForce GTX 760", "411.31") }, HasReader: true);
        var oldRenderer = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        var oldIntegration = ImpellerBackendDiagnostics.TryGetIntegration();
        try
        {
            ImpellerProbeCache.RecordPass("gl");
            Assert.True(ImpellerProbeCache.TryTakeCachedPass(out _)); // 前置：缓存确实是新鲜的
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
            ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
            {
                Name = "gpu-blacklist-cache-test",
                RenderInterfaceFactory = static () => throw new NotSupportedException("never called here"),
            });

            var decision = new ImpellerRenderBackendSelector().Decide();

            Assert.Equal(ImpellerRenderBackend.Skia, decision);
            Assert.True((ImpellerBackendDiagnostics.FallbackReason ?? "").Contains("blacklisted GPU driver", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerProbeCache.PathOverrideForTests = null;
            ImpellerGpuBlacklist.CollectorOverrideForTests = null;
            ImpellerBackendDiagnostics.RestoreIntegration(oldIntegration);
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, oldRenderer);
            try { File.Delete(cachePath); } catch { /* 尽力而为 */ }
        }
    }
}
