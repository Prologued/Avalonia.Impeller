using System.Reflection;
using Avalonia;
using Avalonia.Impeller;
using Xunit;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Upstream* —— 2026-11-21 上游对齐车道（NImpeller / AvaloniaUI#22886 批次）。
//
// 这些测试钉住的是**公共面的社区契约**，不碰 GPU：
//   - 环境变量别名族（AVALONIA_IMPELLER_*）的常量值与"别名优先"读序；
//   - 别名归因（unknown-value 回落理由点名**实际**被设置的变量——
//     2026-11-21 之前硬编码 DASHSTUDIO_RENDERER，别名用户被指错）；
//   - AppBuilder 扩展的签名形状（上游 NImpeller 只有绑定、没有后端 API，
//     这两个方法名是我们对社区的稳定承诺）；
//   - ImpellerContextBackend 与 impeller.h 三种 context 工厂命名对齐；
//   - csproj 的 ref-assembly 哨兵守卫（ExcludeAssets=compile + lib HintPath）
//     仍在——2026-11-18 起的既定纪律，丢了它第三方后端整个编不过；
//   - 诊断英文化后 ContextFactory.Probe 报告的关键词（兼容旧断言 +
//     新增 "available"/"unavailable"）；
//   - NimpellerBindingsVersion 与进程内 NImpeller 程序集版本一致。
//
// 环境变量一律 finally 还原（进程内共享）；选择器/Diagnostics 是进程级
// 静态，全类串行（"Upstream Serial" 集合），与 P0/Mac 车道同一纪律。
// 本文件由 2026-11-21 车道写入，按批次约定**不在本车道运行**——由主会话
// 统一集成验证（dotnet build + dotnet test）。
// ============================================================================

[CollectionDefinition("Upstream Serial", DisableParallelization = true)]
public sealed class UpstreamSerialCollectionDefinition { }

[Collection("Upstream Serial")]
public sealed class UpstreamEnvironmentVariableAliasTests
{
    private static Action SetVars(string? alias, string? legacy)
    {
        var oldAlias = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.AliasEnvironmentVariable);
        var oldLegacy = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasEnvironmentVariable, alias);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, legacy);
        return () =>
        {
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasEnvironmentVariable, oldAlias);
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, oldLegacy);
        };
    }

    [Fact]
    public void CommunityAliasNames_ArePinnedExactly()
    {
        // 社区契约：这些变量名写进了 README 与上游 issue 的复现步骤，
        // 拼错一次，用户照文档设置就全部失效。常量即契约。
        Assert.Equal("AVALONIA_IMPELLER_RENDERER", ImpellerRenderBackendSelector.AliasEnvironmentVariable);
        Assert.Equal("DASHSTUDIO_RENDERER", ImpellerRenderBackendSelector.EnvironmentVariable);
        Assert.Equal("AVALONIA_IMPELLER_PROBE", ImpellerRenderBackendSelector.AliasProbeModeVariable);
        Assert.Equal("DASHSTUDIO_RENDERER_PROBE", ImpellerRenderBackendSelector.ProbeModeVariable);
        Assert.Equal("AVALONIA_IMPELLER_VULKAN", ImpellerRenderBackendSelector.AliasVulkanOptInVariable);
        Assert.Equal("DASHSTUDIO_IMPELLER_VULKAN", ImpellerRenderBackendSelector.VulkanOptInVariable);
    }

    [Fact]
    public void NonEmptyAlias_WinsOverLegacy()
    {
        var restore = SetVars("skia", "impeller");
        try
        {
            var decision = new ImpellerRenderBackendSelector().Decide();
            // 别名说了 skia：不跑探测、显式 Skia；legacy 的 impeller 被压住。
            Assert.Equal(ImpellerRenderBackend.Skia, decision);
            Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
            Assert.Equal("skia", ImpellerBackendDiagnostics.Requested);
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                l => l.StartsWith("request: skia (explicit)", StringComparison.Ordinal));
        }
        finally { restore(); }
    }

    [Fact]
    public void EmptyAlias_CountsAsUnset_AndFallsThroughToLegacy()
    {
        var restore = SetVars("", "skia");
        try
        {
            Assert.Equal(ImpellerRenderBackend.Skia, new ImpellerRenderBackendSelector().Decide());
            Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
            Assert.Equal("skia", ImpellerBackendDiagnostics.Requested);
        }
        finally { restore(); }
    }

    [Fact]
    public void UnknownValue_ViaAlias_FallbackReasonNamesTheAlias()
    {
        // 2026-11-21 修复的归因 bug：走别名输入垃圾值时，回落理由必须点名
        // AVALONIA_IMPELLER_RENDERER——修复前硬编码 DASHSTUDIO_RENDERER，
        // 别名用户被指向一个自己没设过的变量。
        var restore = SetVars("directx", null);
        try
        {
            var decision = new ImpellerRenderBackendSelector().Decide();
            Assert.Equal(ImpellerRenderBackend.Skia, decision);
            Assert.NotNull(ImpellerBackendDiagnostics.FallbackReason);
            Assert.Contains("AVALONIA_IMPELLER_RENDERER", ImpellerBackendDiagnostics.FallbackReason,
                StringComparison.Ordinal);
            Assert.DoesNotContain("DASHSTUDIO_RENDERER", ImpellerBackendDiagnostics.FallbackReason,
                StringComparison.Ordinal);
        }
        finally { restore(); }
    }

    [Fact]
    public void UnknownValue_ViaLegacy_FallbackReasonNamesTheLegacyVariable()
    {
        var restore = SetVars(null, "vulkan");
        try
        {
            Assert.Equal(ImpellerRenderBackend.Skia, new ImpellerRenderBackendSelector().Decide());
            Assert.NotNull(ImpellerBackendDiagnostics.FallbackReason);
            Assert.Contains("DASHSTUDIO_RENDERER", ImpellerBackendDiagnostics.FallbackReason,
                StringComparison.Ordinal);
        }
        finally { restore(); }
    }

    [Fact]
    public void ImpellerRequest_RecordsItsSourceVariableInTheProbeLog()
    {
        // 上游报 bug 需要"用户到底设了哪个开关"；impeller 请求现在会在
        // 阶梯前留一行 request: impeller (via <变量名>)。probe=fast +
        // Vulkan opt-in 清空，保证 headless 宿主不进深探测。
        var oldProbe = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable);
        var oldAliasProbe = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.AliasProbeModeVariable);
        var oldVk = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable);
        var oldAliasVk = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.AliasVulkanOptInVariable);
        var restore = SetVars("impeller", null);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasProbeModeVariable, "fast");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, null);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasVulkanOptInVariable, null);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, null);
        try
        {
            var decision = new ImpellerRenderBackendSelector().Decide();
            // 结果本身随机器（无原生库→Skia 回落；全齐→Impeller）——
            // 本条只钉"请求来源被如实记录"，不钉决策。
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                l => l.StartsWith("request: impeller (via AVALONIA_IMPELLER_RENDERER)", StringComparison.Ordinal));
            _ = decision;
        }
        finally
        {
            restore();
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasProbeModeVariable, oldAliasProbe);
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, oldProbe);
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasVulkanOptInVariable, oldAliasVk);
            Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, oldVk);
        }
    }
}

// R37（2026-12-16 恢复轮）：本类调用 AppBuilder.Configure（见下条 Skia 恒等用例），
// AppBuilder 的全局静态与其它 Configure 用例并发时出过无栈 NRE（2026-11-18）。
// 它原属 "Upstream Serial"，但本类不读写 Upstream 族的环境变量/选择器接缝；
// AppBuilderGlobal 是 DisableParallelization 集合（与任何集合都不并行），
// 移入后隔离比原集合更严。
[Collection("AppBuilderGlobal")]
public sealed class UpstreamPublicSurfaceTests
{
    /// <summary>上游 NImpeller 只有绑定（FooHandle/Foo、New 后缀工厂），
    /// 没有 AppBuilder 面——这两个方法名是我们对社区的稳定承诺，签名
    /// 漂移必须是刻意的（这条测试就是那个"刻意"的证人）。</summary>
    [Fact]
    public void AppBuilderExtensionSignatures_AreStable()
    {
        var type = typeof(ImpellerAppBuilderExtensions);
        var useImpeller = type.GetMethod("UseImpeller",
            BindingFlags.Public | BindingFlags.Static, new[] { typeof(AppBuilder) });
        Assert.NotNull(useImpeller);
        Assert.Equal(typeof(AppBuilder), useImpeller!.ReturnType);

        var useSkiaOrImpeller = type.GetMethod("UseSkiaOrImpeller",
            BindingFlags.Public | BindingFlags.Static,
            new[] { typeof(AppBuilder), typeof(ImpellerRenderBackend) });
        Assert.NotNull(useSkiaOrImpeller);
        Assert.Equal(typeof(AppBuilder), useSkiaOrImpeller!.ReturnType);
    }

    [Fact]
    public void UseSkiaOrImpeller_WithSkia_ReturnsTheSameBuilderUntouched()
    {
        var builder = AppBuilder.Configure<TestApplication>();
        Assert.Same(builder, builder.UseSkiaOrImpeller(ImpellerRenderBackend.Skia));
    }

    /// <summary>ImpellerContextBackend 是 impeller.h 三种 context 工厂
    /// （CreateVulkanNew / CreateOpenGLESNew / CreateMetalNew）的托管镜像
    /// ——枚举成员名与 C API 命名一一对应（None 是托管哨兵）。</summary>
    [Fact]
    public void ContextBackendEnum_MirrorsImpellerCApiContextKinds()
    {
        Assert.Equal(new[] { "None", "Vulkan", "OpenGLES", "Metal" },
            Enum.GetNames<ImpellerContextBackend>());
    }

    [Fact]
    public void NimpellerBindingsVersion_MatchesTheLoadedBindingsAssembly()
    {
        // 上游 issue（NImpeller#7、Avalonia#22886）的模板都问"哪个引擎构建"
        // ——版本读数必须和进程内真实加载的 NImpeller 程序集一致且非空。
        var version = ImpellerBackendDiagnostics.NimpellerBindingsVersion;
        Assert.False(string.IsNullOrEmpty(version));
        var expected = typeof(NImpeller.ImpellerContext).Assembly.GetName().Version?.ToString() ?? "?";
        Assert.Equal(expected, version);
    }

    /// <summary>ContextFactory.Probe 报告英文化（2026-11-21）后：旧断言的
    /// 三个后端关键词仍在，新的 available/unavailable 措辞也在。</summary>
    [Fact]
    public void ContextFactoryProbeReport_UsesUpstreamEnglishWording()
    {
        var report = ImpellerContextFactory.Probe();
        Assert.True(report.Contains("Vulkan", StringComparison.Ordinal));
        Assert.True(report.Contains("OpenGLES", StringComparison.Ordinal));
        Assert.True(report.Contains("Metal", StringComparison.Ordinal));
        Assert.True(report.Contains("available", StringComparison.Ordinal));
        Assert.True(report.Contains("unavailable", StringComparison.Ordinal));
        Assert.True(report.Contains("GLES threading", StringComparison.Ordinal));
    }

    /// <summary>原生库探测成功时，native 步行必须带上 nimpeller= 版本
    /// （上游报 bug 的第一条信息）。无原生库的宿主按仓库纪律诚实跳过。</summary>
    [Fact]
    public void NativeProbeNote_CarriesNimpellerVersion_WhenLibraryLoads()
    {
        var loaded = ImpellerRenderBackendSelector.ProbeNativeLibrary(out _);
        Assert.SkipUnless(loaded,
            "测试宿主未部署 impeller 原生库——native 版本注记不可验证（非假绿）");
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("native:", StringComparison.Ordinal)
                 && l.Contains("nimpeller=", StringComparison.Ordinal));
    }
}

[Collection("Upstream Serial")]
public sealed class UpstreamRefAssemblyGuardTests
{
    /// <summary>2026-11-18 起的编译期守卫：Avalonia 12.1 的 ref 程序集把
    /// 渲染契约成员标 internal（"第三方不可实现"），本工程靠
    /// ExcludeAssets="compile" + lib HintPath 绕过。守卫丢了，整个第三方
    /// 后端编不过（CS9044/CS0535）——源码级断言，读仓库里的 csproj。</summary>
    [Fact]
    public void Csproj_StillCompilesAgainstLibAssemblies_NotRefSentinels()
    {
        var csproj = Path.GetFullPath(Path.Combine(RepositoryRoot.Root(), "src", "Avalonia.Impeller", "Avalonia.Impeller.csproj"));
        Assert.SkipUnless(File.Exists(csproj),
            $"找不到 {csproj}——仓库布局变了？守卫断言需要源码树");

        var text = File.ReadAllText(csproj);
        Assert.True(text.Contains("ExcludeAssets=\"compile\"", StringComparison.Ordinal));
        // lib HintPath 是绕过的另一半：只掐 ref 而不指 lib 同样编不过。
        Assert.True(text.Contains("""lib\net10.0\Avalonia.Base.dll""", StringComparison.Ordinal));
        // NImpeller 版本窗（上游 C SDK 无稳定性保证，钉死范围是纪律）。
        Assert.True(text.Contains("""[3.50.0.5,3.51.0)""", StringComparison.Ordinal));
    }
}
