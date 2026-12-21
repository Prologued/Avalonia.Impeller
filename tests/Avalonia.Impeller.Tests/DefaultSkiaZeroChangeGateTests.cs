using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Impeller;
using Xunit;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L13（2026-11-23）——"缺省 Skia 零变化"回归门禁（任务 #3）。
//
// 契约：未启用任何开关时，引用本包**不改变**缺省 Skia 管线的任何可观察面：
//   运行路径零变化 ——
//     ① 选择器：两个请求变量（AVALONIA_IMPELLER_RENDERER / DASHSTUDIO_RENDERER）
//        都未设 → Decide() == Skia，且**一步探测都不跑**（ProbeLog 无 native
//        加载行——impeller.dll 不进进程）；
//     ② AppBuilder：UseSkiaOrImpeller(builder, Skia) 返回**同一个 builder 引用**
//        （恒等——不安装渲染子系统、不碰 Win32 组合/X11 渲染模式覆盖）；
//   构建产物零变化 ——
//     ③ 包不带任何 MSBuild 注入（无 .props/.targets/buildTransitive 文件——
//        引用方构建输出不因本包而变）；
//     ④ 源码扫描：包内无 [ModuleInitializer]（谁加一个，引用方进程就在毫秒
//        级后果里被拉起 impeller.dll）；AvaloniaLocator 的 Bind 只出现在
//        明确授权的三个文件里（渲染初始化器/文本服务/窗口面）——防止有人
//        把"进程级注册"偷进静态构造。
//
// ①在既有 ImpellerBackendSelectorTests.Unset_Requests_Skia_Without_FallbackReason
// 上加码（那条只断言决策与 request 行，这里把"没加载 native"也钉死）；②③④是
// 本文件新增的门。
// ============================================================================

// R37（2026-12-16 恢复轮）：UseSkiaOrImpeller_WithSkiaDecision_IsBuilderIdentity 经
// 反射调 AppBuilder.Configure<TApp>()，与其它 AppBuilder 用例共享全局静态
// （2026-11-18 并发无栈 NRE）→ 并入非并行集合。
[Collection("AppBuilderGlobal")]
public sealed class DefaultSkiaZeroChangeGateTests
{
    private sealed class EnvScope : IDisposable
    {
        private readonly (string Name, string? Value)[] _saved;

        public EnvScope(params string[] names)
        {
            _saved = names.Select(n => (n, Environment.GetEnvironmentVariable(n))).ToArray();
            foreach (var n in names)
                Environment.SetEnvironmentVariable(n, null);
        }

        public void Dispose()
        {
            foreach (var (name, value) in _saved)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void Unset_Requests_Skia_And_Loads_Nothing()
    {
        using var _ = new EnvScope(
            ImpellerRenderBackendSelector.AliasEnvironmentVariable,
            ImpellerRenderBackendSelector.EnvironmentVariable);
        var probeCountBefore = ImpellerBackendDiagnostics.ProbeLog.Count;
        var decision = new ImpellerRenderBackendSelector().Decide();

        Assert.Equal(ImpellerRenderBackend.Skia, decision);
        Assert.Null(ImpellerBackendDiagnostics.FallbackReason);

        // 默认路径一步探测都不跑：新增的 ProbeLog 行里不得出现 native/angle/
        // probe-* 任何一步（"request: unset → default skia" 与 "decision: Skia"
        // 是仅有的两行）。
        var added = ImpellerBackendDiagnostics.ProbeLog.Skip(probeCountBefore).ToList();
        Assert.All(added, line =>
            Assert.False(
                line.StartsWith("native:", StringComparison.Ordinal)
                || line.StartsWith("angle:", StringComparison.Ordinal)
                || line.StartsWith("probe-", StringComparison.Ordinal)
                || line.StartsWith("platform", StringComparison.Ordinal),
                $"默认路径不该有探测行，却出现：{line}"));
    }

    [Fact]
    public void UseSkiaOrImpeller_WithSkiaDecision_IsBuilderIdentity()
    {
        // Skia 决策下扩展方法必须恒等返回（不装子系统、不碰平台选项）——
        // 12.1 的公共入口是泛型 Configure<TApp>()（App 侧用法同名）——反射
        // MakeGenericMethod 构造最小 builder 验证引用恒等；构造不出（缺平台
        // 服务）的宿主诚实 Skip。
        var builderType = typeof(AppBuilder);
        var configureGeneric = builderType.GetMethods(
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)
            .FirstOrDefault(m => m.Name == "Configure" && m.IsGenericMethodDefinition
                                                  && m.GetParameters().Length == 0);
        Assert.SkipUnless(configureGeneric is not null, "AppBuilder.Configure<TApp>() 不在预期形状（版本漂移？）");

        object builder;
        try
        {
            var closed = configureGeneric!.MakeGenericMethod(typeof(ZeroChangeApp));
            builder = closed.Invoke(null, null)!;
        }
        catch (Exception ex)
        {
            Assert.Skip($"AppBuilder 构造失败（无平台宿主）：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        var returned = ImpellerAppBuilderExtensions.UseSkiaOrImpeller(
            (AppBuilder)builder, ImpellerRenderBackend.Skia);
        Assert.Same(builder, returned); // 恒等 = 一行代码都没在 builder 上执行
    }

    private sealed class ZeroChangeApp : Application
    {
    }

    [Fact]
    public void Package_Contributes_No_MsbuildInjection()
    {
        // 构建产物零变化：包目录里不得有 .props/.targets（NuGet 会把
        // buildTransitive/ 下的它们注入**每一个引用方**的构建）。
        var srcDir = FindPackageSourceDir();
        var injections = Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
                       || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
                       || Path.GetDirectoryName(f)!.Contains("buildTransitive", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
        Assert.True(injections.Count == 0,
            "Avalonia.Impeller 出现了 MSBuild 注入文件（会改所有引用方的构建产物）：" +
            string.Join(", ", injections.Select(Path.GetFileName)));
    }

    [Fact]
    public void Source_HasNo_ModuleInitializer_And_LocatorBinds_OnlyIn_AuthorizedFiles()
    {
        var srcDir = FindPackageSourceDir();
        var csFiles = Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.True(csFiles.Count > 5, $"源文件清点异常（{csFiles.Count} 个）——路径解析错？");

        // ① 无 ModuleInitializer：谁加一个，引用方进程启动即被执行。
        foreach (var file in csFiles)
        {
            var text = File.ReadAllText(file);
            Assert.False(
                text.Contains("ModuleInitializer", StringComparison.Ordinal),
                $"{Path.GetFileName(file)} 含 ModuleInitializer——包会在每个引用方进程里" +
                "无条件执行代码，打破\"缺省零变化\"契约");
        }

        // ② AvaloniaLocator.Bind 只允许出现在三个授权文件（渲染初始化器、
        //   文本安装器、窗口面）——别处出现即"进程级注册被偷进静态构造"。
        var authorized = new[]
        {
            "ImpellerAppBuilderExtensions.cs", // ImpellerPlatformBackend.Initialize（渲染子系统初始化器）
            "ImpellerTextServices.cs",         // ImpellerTextServices.Install（impeller 模式的文本面）
            "ImpellerWindowSurface.cs",        // 窗口 GL 面（impeller 模式）
        };
        var bindPattern = new Regex(@"AvaloniaLocator\.Current\w*\.Bind<");
        foreach (var file in csFiles)
        {
            var name = Path.GetFileName(file);
            if (authorized.Contains(name)) continue;
            var text = File.ReadAllText(file);
            Assert.False(
                bindPattern.IsMatch(text),
                $"{name} 出现 AvaloniaLocator.Bind——进程级注册只允许在 {string.Join("/", authorized)}" +
                "（缺省零变化：别的文件不许碰 locator）");
        }
    }

    /// <summary>包源码目录：由共享仓库根定位 src/Avalonia.Impeller。</summary>
    private static string FindPackageSourceDir()
    {
        var candidate = Path.Combine(RepositoryRoot.Root(), "src", "Avalonia.Impeller");
        if (Directory.Exists(candidate))
            return candidate;
        // 源码树不可达（罕见布局）——按本门禁的语义直接失败比 Skip 诚实：
        // 这条门禁的存在意义就是对着源码树说话。
        throw new InvalidOperationException($"找不到 src/Avalonia.Impeller（从 {AppContext.BaseDirectory} 上探）");
    }
}
