using System;
using System.Reflection;
using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Avalonia.Impeller.Text;
using Avalonia.Media;
using Avalonia.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// P0-2 / P0-3 / P0-4 / P0-5 —— 2026-11-18 发布前批次的其余四条。
//
// 这些测试**不碰 GPU**（deep probe 在 headless 下本来就 Skip）：
//   P0-2 走反射逻辑的纯函数面（TryCreateOptions 对缺失/生病程序集安静降级）；
//   P0-3 走 CreateRenderTarget 的失败替身与 Describe() 的诚实状态；
//   P0-4 走别名生成与真实字体注册（TypographyContext 是 CPU 侧）；
//   P0-5 读构建产物的 csproj/LICENSE（源码级判据，pack 冒烟在报告里）。
// ============================================================================

/// <summary>AppBuilder.Configure 需要具体 Application 类型；它不会被 Initialize。</summary>
public class TestApplication : Application
{
}

[Collection("AppBuilderGlobal")]
public class P0Win32CompositionTests
{
    [Fact]
    public void Apply_OnNonWindows_IsANoop_AndNeverThrows()
    {
        // 在 Linux/macOS CI 上这条直接验证"非 Windows 安静跳过"；Windows 上
        // Apply 会真的尝试反射覆盖（也无害，AppBuilder 是新建的）。
        var builder = AppBuilder.Configure<TestApplication>();
        var result = ImpellerWin32Composition.Apply(builder, out var applied);
        Assert.NotNull(result);
        if (!OperatingSystem.IsWindows())
            Assert.False(applied, "非 Windows 不该声称应用了 Win32 组合模式覆盖");
    }

    [Fact]
    public void TryCreateOptions_NullAssembly_DegradesWithoutThrowing()
    {
        // P0-2 的核心性质：类型不存在时不抛（旧实现在 App.Program.cs 里靠
        // 外层 catch 兜，库内版本把这条件变成可断言的事实）。
        var ok = ImpellerWin32Composition.TryCreateOptions(
            null, out var options, out var optionsType, out var reason);
        Assert.False(ok);
        Assert.Null(options);
        Assert.Null(optionsType);
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void TryCreateOptions_ForeignAssemblyWithoutWin32Types_DegradesWithoutThrowing()
    {
        // 一个真实的、**没有** Win32 类型的程序集（被测库自身）。
        var ok = ImpellerWin32Composition.TryCreateOptions(
            typeof(ImpellerWin32Composition).Assembly, out var options, out _, out var reason);
        Assert.False(ok);
        Assert.Null(options);
        Assert.True(reason.Contains("Win32PlatformOptions", StringComparison.Ordinal));
    }

    [Fact]
    public void TryCreateOptions_RealWin32Assembly_ProvidesCompositionModeArray()
    {
        // 只有部署了 Avalonia.Win32 的桌面 Windows 测试宿主才走这一段；否则 Skip
        // （不是假绿——"类型不存在时不抛"已由上一条覆盖）。
        Assembly? win32;
        try
        {
            win32 = Assembly.Load("Avalonia.Win32");
        }
        catch (Exception)
        {
            win32 = null;
        }

        Assert.SkipUnless(win32 is not null,
            "测试宿主未部署 Avalonia.Win32（无头/非桌面）——覆盖成功路径不可验证");

        var ok = ImpellerWin32Composition.TryCreateOptions(win32, out var options, out var type, out var reason);
        Assert.True(ok, $"真实 Avalonia.Win32 应能构造覆盖选项：{reason}");
        Assert.NotNull(options);
        Assert.NotNull(type);

        var composition = type!.GetProperty("CompositionMode")!.GetValue(options) as Array;
        Assert.NotNull(composition);
        Assert.Equal(2, composition!.Length);
        Assert.Equal(ImpellerWin32Composition.PreferredCompositionMode, composition.GetValue(0)!.ToString());
        Assert.Equal(ImpellerWin32Composition.FallbackCompositionMode, composition.GetValue(1)!.ToString());
    }

    [Fact]
    public void Apply_WithUnloadableWin32Assembly_ReturnsTheSameBuilder()
    {
        // 测试接缝：把程序集加载器换成"永远 null"，模拟无 Avalonia.Win32 的宿主。
        // 判据：返回同一个 builder 实例（可继续链式调用）、不抛、诊断里有记录。
        var original = ImpellerWin32Composition.AssemblyLoaderForTests;
        try
        {
            ImpellerWin32Composition.AssemblyLoaderForTests = _ => null;
            var builder = AppBuilder.Configure<TestApplication>();
            var result = ImpellerWin32Composition.Apply(builder, out var applied);
            Assert.Same(builder, result);
            Assert.False(applied);
        }
        finally
        {
            ImpellerWin32Composition.AssemblyLoaderForTests = original;
        }
    }
}

// ---------------------------------------------------------------------------

[Collection("P0 Serial")]
[CollectionDefinition("P0 Serial", DisableParallelization = true)]
public sealed class P0SerialCollectionDefinition { }

// R30（2026-12-16 集合卫生）：AppBuilderGlobal 此前只有名字没有定义。本程序集
// 没有 xunit.runner.json（集合默认并行），无定义时两个成员类只彼此串行，仍可
// 与别的集合并行——而 P0X11GlRenderingTests 的注释记的正是与其它
// AppBuilder.Configure 用例并发导致的无栈 NRE（2026-11-18）。DisableParallelization
// 把该集合与全部集合并行隔离，兑现注释里的「消除竞态」。
// R37（2026-12-16 恢复轮）：集合外调用 AppBuilder.Configure 的类已收编——
// UpstreamPublicSurfaceTests（原 "Upstream Serial"）与
// DefaultSkiaZeroChangeGateTests 现属本集合。VulkanSelectorLadderTests 仍属
// "Vulkan Serial"，但该集合定义自带 DisableParallelization = true
// （VulkanSurfaceDispatchTests.cs），与任何集合都不并行，已获得同等互斥保证，
// 无需挪动。目的：AppBuilder 的全局静态（2026-11-18 无栈 NRE）在整个程序集内
// 只有一个串行执行者。
[CollectionDefinition("AppBuilderGlobal", DisableParallelization = true)]
public sealed class AppBuilderGlobalCollectionDefinition { }

[Collection("P0 Serial")]
public sealed class P0WindowFailureDiagnosticsTests
{
    [Fact]
    public void Describe_SelectedButWindowFailed_SaysSoInsteadOfClaimingImpeller()
    {
        // P0-3 的可观测出口：Describe() 此前在激活后恒报 "Impeller"，窗口失败
        // 时状态栏与日志都在说谎。这里直接造出"选中 + 已激活 + 窗口失败"的
        // 状态，断言用户可见文案。
        ImpellerBackendDiagnostics.RecordDecision(
            ImpellerRenderBackend.Impeller, "impeller", fallbackReason: null);
        ImpellerBackendDiagnostics.MarkActivated("ImpellerRenderInterface");
        ImpellerBackendDiagnostics.RecordWindowFailure("no IGlPlatformSurface in surfaces=[WinUiCompositedWindowSurface]");

        var description = ImpellerBackendDiagnostics.Describe();
        Assert.StartsWith("Impeller (selected but window failed:", description);
        Assert.True(description.Contains("IGlPlatformSurface", StringComparison.Ordinal));

        // 一次性的失败记录不会被后续重复调用改写（compositor 每帧重试）。
        ImpellerBackendDiagnostics.RecordWindowFailure("second failure");
        Assert.True(ImpellerBackendDiagnostics.Describe().Contains("IGlPlatformSurface", StringComparison.Ordinal));

        // 新决策重置状态（不是"一旦失败永远失败"）。
        ImpellerBackendDiagnostics.RecordDecision(
            ImpellerRenderBackend.Skia, "skia", fallbackReason: null);
        Assert.Equal("Skia", ImpellerBackendDiagnostics.Describe());
        Assert.Null(ImpellerBackendDiagnostics.WindowFailureReason);
    }

    [Fact]
    public void Describe_HealthyActivatedStaysPlainImpeller()
    {
        ImpellerBackendDiagnostics.RecordDecision(
            ImpellerRenderBackend.Impeller, "impeller", fallbackReason: null);
        ImpellerBackendDiagnostics.MarkActivated("ImpellerRenderInterface");
        Assert.Equal("Impeller", ImpellerBackendDiagnostics.Describe());

        // 复位（下一个用例不该继承本用例的状态）。
        ImpellerBackendDiagnostics.RecordDecision(
            ImpellerRenderBackend.Skia, null, fallbackReason: null);
    }

    [Fact]
    public void CreateRenderTarget_ForUnsupportedPlatformSurface_ReturnsNotReadyTarget_NotException()
    {
        // P0-3 主干：窗口面缺失时 CreateRenderTarget 不抛（Avalonia 的渲染循环
        // 只捕获 RenderTargetNotReady/Corrupted，其它异常每帧进 RenderCore 的
        // "Exception when rendering" 日志），返回的替身报 NotReady（compositor
        // 的等待分支）而不是 Corrupted（每帧 Dispose+重建）。
        using var api = new ImpellerRenderInterface(probeForContext: false);
        using var backend = api.CreateBackendContext(null);
        using var target = backend.CreateRenderTarget(
            Array.Empty<Avalonia.Platform.Surfaces.IPlatformRenderSurface>());

        Assert.False(target.PlatformRenderTargetState.IsReady);
        Assert.False(target.PlatformRenderTargetState.IsCorrupted);
        Assert.False(target.PlatformRenderTargetState.WillWakeUpRenderLoopWhenReady);
        Assert.False(target.Properties.RetainsPreviousFrameContents);
    }

    [Fact]
    public void SerialWindowFailureState_IsRecordedByCreateRenderTarget()
    {
        ImpellerBackendDiagnostics.ClearWindowFailureForTests();
        using var api = new ImpellerRenderInterface(probeForContext: false);
        using var backend = api.CreateBackendContext(null);
        using (backend.CreateRenderTarget(Array.Empty<Avalonia.Platform.Surfaces.IPlatformRenderSurface>()))
        {
        }

        Assert.False(string.IsNullOrEmpty(ImpellerBackendDiagnostics.WindowFailureReason),
            "窗口目标创建失败必须留下可观测状态（状态栏/日志/测试的同一个出口）");
        ImpellerBackendDiagnostics.ClearWindowFailureForTests();
    }
}

// ---------------------------------------------------------------------------

[Collection("R4 Text Serial")]
public sealed class P0TypefaceAliasTests
{
    [Fact]
    public void BuildAlias_DifferentWeights_ProduceDifferentAliases()
    {
        // P0-4 核心：旧实现按家族名生成别名 → Regular 与 Bold 同别名 → 第二次
        // 注册被幂等短路 → Bold 静默退化成 Regular。唯一别名是这条修复的地基。
        var regular = ImpellerTextShaperTypeface.BuildAlias("Segoe UI", FontWeight.Normal, FontStyle.Normal);
        var bold = ImpellerTextShaperTypeface.BuildAlias("Segoe UI", FontWeight.Bold, FontStyle.Normal);
        var italic = ImpellerTextShaperTypeface.BuildAlias("Segoe UI", FontWeight.Normal, FontStyle.Italic);
        var boldItalic = ImpellerTextShaperTypeface.BuildAlias("Segoe UI", FontWeight.Bold, FontStyle.Italic);

        Assert.NotEqual(regular, bold);
        Assert.NotEqual(regular, italic);
        Assert.NotEqual(bold, boldItalic);
        Assert.Equal(4, new[] { regular, bold, italic, boldItalic }.Distinct().Count());

        // 结构：前缀 + 家族 + '#' + 数值 weight + ';' + style。
        Assert.StartsWith(ImpellerTextShaperTypeface.AliasPrefix, regular);
        Assert.True(regular.Contains("#400;", StringComparison.Ordinal));
        Assert.True(bold.Contains("#700;", StringComparison.Ordinal));
        Assert.EndsWith(";Italic", italic, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildAlias_SameFace_IsStable_AndSeparatorCharsAreNeutralized()
    {
        var a = ImpellerTextShaperTypeface.BuildAlias("A#700;Bold", FontWeight.Normal, FontStyle.Normal);
        Assert.Equal(a, ImpellerTextShaperTypeface.BuildAlias("A#700;Bold", FontWeight.Normal, FontStyle.Normal));
        // 家族名里的别名分隔符不能造成与 weight/style 段的歧义。
        Assert.False(a.Contains("A#700", StringComparison.Ordinal));
        // 结构分隔符仍各出现一次（weight 与 style 各一段）。
        Assert.Equal(1, a.Count(c => c == '#'));
        Assert.Equal(1, a.Count(c => c == ';'));
    }

    [Fact]
    public void SameFamilyRegularAndBold_GetDistinctAliases_AndBothRegister()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        // 端到端（CPU 侧）：同族两张真脸 → 两个不同别名 → 都真的进了
        // TypographyContext（旧实现第二个注册会被幂等短路，IsRegistered 仍为
        // true——所以判据必须比对**别名不同** + 注册成功，光看返回值会假绿）。
        var regularFile = ImpellerFontManager.DefaultFontFilePath();
        Assert.SkipUnless(regularFile is not null, "无系统字体目录——注册路径不可验证");

        var manager = ImpellerFontManager.Shared;
        var family = manager.GetDefaultFontFamilyName();
        Assert.SkipUnless(!string.IsNullOrEmpty(family), "无默认字体家族");

        var hasRegular = manager.TryCreateGlyphTypeface(
            family!, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var regularPlatform);
        var hasBold = manager.TryCreateGlyphTypeface(
            family!, FontStyle.Normal, FontWeight.Bold, FontStretch.Normal, out var boldPlatform);
        Assert.SkipUnless(hasRegular && hasBold, $"{family} 没有同时提供 Regular 与 Bold");

        var regular = new GlyphTypeface(regularPlatform!);
        var bold = new GlyphTypeface(boldPlatform!);

        var regularShaper = ImpellerTextShaper.GetShaperTypeface(regular);
        var boldShaper = ImpellerTextShaper.GetShaperTypeface(bold);

        Assert.NotEqual(regularShaper.Alias, boldShaper.Alias);
        Assert.True(ImpellerTypographyContextCache.IsRegistered(regularShaper.Alias));
        Assert.True(ImpellerTypographyContextCache.IsRegistered(boldShaper.Alias));

        // 同族 Bold 的 ParagraphStyle 走 Bold 档位（不是退化成 400）。
        if (bold.Weight >= FontWeight.SemiBold)
            Assert.True((int)boldShaper.ImpellerWeight > (int)regularShaper.ImpellerWeight);
    }
}

/// <summary>
/// X11 渲染模式覆盖（2026-11-18 WSL2 真机批次）：与 Win32 组合模式同形的
/// 反射纯函数面——生病/缺失程序集安静降级、Apply 永不抛。
/// <para><b>[Collection("AppBuilderGlobal")] 的理由</b>：Apply 的真实 With 链
/// 会触发 <c>AppBuilder.With(new X11PlatformOptions)</c>——与 xUnit **并行宿主**
/// 里其他 <c>AppBuilder.Configure</c> 测试的全局静态并发时出过无栈 NRE
/// （2026-11-18：FATAL Catastrophic failure、testhost 挂死 rc=124；独立进程里
/// 同一条链实测 OK）。同 Collection 的测试类串行执行，消除竞态；测试保真度
/// 不降（真 Configure + 真反射链）。真链路的端到端验证另归真机
/// （DashStudio WSL2 全链路，验证协议见 README）。</para>
/// </summary>
[Collection("AppBuilderGlobal")]
public class P0X11GlRenderingTests
{
    [Fact]
    public void Apply_OnNonLinux_IsANoop_AndNeverThrows()
    {
        var builder = AppBuilder.Configure<TestApplication>();
        var result = ImpellerX11GlRendering.Apply(builder, out var applied);
        Assert.NotNull(result);
        if (!OperatingSystem.IsLinux())
            Assert.False(applied, "非 Linux 不该声称应用了 X11 渲染模式覆盖");
    }

    [Fact]
    public void Apply_WithUnloadableAssembly_NeverThrows_AndSkips()
    {
        // 测试接缝：喂一个必然加载失败的程序集名，验证"诊断不可失败"。
        ImpellerX11GlRendering.AssemblyLoaderForTests = _ => null;
        try
        {
            var builder = AppBuilder.Configure<TestApplication>();
            var result = ImpellerX11GlRendering.Apply(builder, out var applied);
            Assert.NotNull(result);
            Assert.False(applied, "程序集不可用时不该声称应用了覆盖");
        }
        finally
        {
            ImpellerX11GlRendering.AssemblyLoaderForTests = null;
        }
    }

    [Fact]
    public void Apply_NullBuilder_ThrowsArgumentNull_BeforeAnyReflection()
    {
        // 永不抛的契约只覆盖"反射链"；编程错误（null builder）仍应响亮。
        Assert.Throws<ArgumentNullException>(
            () => ImpellerX11GlRendering.Apply(null!));
    }

    [Fact]
    public void TryCreateOptions_WithNullAssembly_FailsWithReason()
    {
        var ok = ImpellerX11GlRendering.TryCreateOptions(
            null, out var options, out var optionsType, out var reason);
        Assert.False(ok);
        Assert.Null(options);
        Assert.Null(optionsType);
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void TryCreateOptions_WithWrongAssembly_FailsNamingTheMissingTypes()
    {
        // 本测试程序集里没有 X11PlatformOptions/X11RenderingMode。
        var ok = ImpellerX11GlRendering.TryCreateOptions(
            typeof(ImpellerX11GlRendering).Assembly, out var options, out _, out var reason);
        Assert.False(ok);
        Assert.Null(options);
        Assert.True(reason.Contains("X11PlatformOptions", StringComparison.Ordinal));
    }
}
