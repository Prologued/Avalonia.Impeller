using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Impeller;

namespace Impeller.Sample;

// ============================================================================
// Impeller 渲染后端最小示例（Lane R4）。演示四件事，全部走**后端无关**的
// Avalonia 公共 API——同一份绘制代码在 Skia / Impeller 两种模式下跑：
//   1. 线性渐变矩形（画刷映射）
//   2. 文本（TextLayout 排版 → Draw；字体/整形由 impeller 模式下的
//      ImpellerFontManager + ImpellerTextShaper 提供）
//   3. 位图（WriteableBitmap 写一帧 → DrawImage；impeller 模式走
//      ImpellerWriteableBitmapImpl → 按 (位图, context) 缓存的纹理上传）
//   4. BoxShadow 矩形（impeller 模式走 R1 的 Skia 逐行镜像实现）
//
// 后端切换：DASHSTUDIO_RENDERER=impeller / skia（未设 = skia，零行为变化）。
// 与 DashStudio.App 同一套装配顺序：集成注册 → selector.Decide() →
// UseSkiaOrImpeller →（仅 Windows+impeller）组合模式反射覆盖。
// ============================================================================

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            // 经典桌面生命周期（Avalonia 12.2.1）。窗口在 SampleApp 的
            // OnFrameworkInitializationCompleted 里挂——生命周期回调跑在平台
            // 初始化**之前**，那里 new Window() 会因缺 IWindowingPlatform 抛。
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(
                args, Avalonia.Controls.ShutdownMode.OnMainWindowClose);
            // 走到这里 = 生命周期已退出（正常关窗，或本会话没有可用的交互桌面）。
            Console.WriteLine("[Impeller.Sample] lifetime exited");
        }
        catch (Exception ex)
        {
            // 样例是社区入口：启动失败必须留下可读的栈，而不是静默退出 0。
            Console.Error.WriteLine($"[Impeller.Sample] startup failed: {ex}");
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<SampleApp>()
            .UsePlatformDetect()
            .LogToTrace();

        // impeller 被请求时才组合注册渲染核心（App 即组合根——与 DashStudio.App
        // 的 Program.cs 同款顺序；库侧只留 ImpellerRenderIntegration 接缝）。
        // 读序与选择器一致：社区别名 AVALONIA_IMPELLER_RENDERER 优先，旧名
        // DASHSTUDIO_RENDERER 兜底（2026-12-20：此前只认旧名，按 README 用别名
        // 启动会因"integration: missing"静默回落到 Skia）。
        var requested = (Environment.GetEnvironmentVariable(
                ImpellerRenderBackendSelector.AliasEnvironmentVariable) ?? "").Trim();
        if (requested.Length == 0)
            requested = (Environment.GetEnvironmentVariable(
                ImpellerRenderBackendSelector.EnvironmentVariable) ?? "").Trim();
        if (requested.Equals("impeller", StringComparison.OrdinalIgnoreCase))
        {
            ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
            {
                Name = "Impeller.Sample (R4 minimal demo)",
                RenderInterfaceFactory = static () =>
                {
                    var ri = new Avalonia.Impeller.ImpellerRenderInterface();
                    ri.TextHooks = Avalonia.Impeller.ImpellerTextServices.CreateDefaultTextHooks();
                    ri.BitmapHooks = Avalonia.Impeller.Media.ImpellerBitmapWiring.CreateDefaultHooks(ri.Context);
                    return ri;
                },
            });
        }

        // 探测阶梯（原生库 → 平台门 → 核心注册 → 真 GL 深探；带 7 天 PASS 缓存）。
        // 任何一步失败：Impeller 不被启用、Skia 原样保留、原因可读。
        var decision = new ImpellerRenderBackendSelector().Decide();
        builder = builder.UseSkiaOrImpeller(decision);

        if (decision == ImpellerRenderBackend.Impeller
            && OperatingSystem.IsWindows())
        {
            builder = WithWindowsGlComposition(builder);
        }

        Console.WriteLine(
            $"[Impeller.Sample] requested='{(requested.Length == 0 ? "(default/skia)" : requested)}' " +
            $"backend='{ImpellerBackendDiagnostics.Describe()}'");
        foreach (var line in ImpellerBackendDiagnostics.ProbeLog)
        {
            Console.WriteLine($"[Impeller.Sample] probe: {line}");
        }

        return builder;
    }

    /// <summary>
    /// Windows 专用：Impeller 呈现包的是窗口的 ANGLE GL 表面（wrapped FBO），
    /// 而 Avalonia 12.1 默认的 WinUI 组合窗口只暴露 WinUiCompositedWindowSurface
    /// （Skia 的私有 D3D 互操作面），没有 IGlPlatformSurface。反射切到
    /// LowLatencyDxgiSwapChain→RedirectionSurface 组合路径后窗口才暴露 GL 表面。
    /// 反射是因为 Win32 选项类型在 12.x 里搬过家（编译期零依赖）；失败安静跳过
    /// ——impeller 呈现随后会以"no IGlPlatformSurface"如实报告，不会假装成功。
    /// </summary>
    private static AppBuilder WithWindowsGlComposition(AppBuilder builder)
    {
        try
        {
            var win32 = System.Reflection.Assembly.Load("Avalonia.Win32");
            var optType = win32.GetType("Avalonia.Win32PlatformOptions")
                ?? win32.GetTypes().FirstOrDefault(t => t?.Name == "Win32PlatformOptions");
            var modeType = win32.GetType("Avalonia.Win32CompositionMode")
                ?? win32.GetTypes().FirstOrDefault(t => t?.Name == "Win32CompositionMode");
            if (optType is null || modeType is null)
            {
                Console.WriteLine("[Impeller.Sample] composition override skipped: types not found");
                return builder;
            }

            var modes = Array.CreateInstance(modeType, 2);
            modes.SetValue(Enum.Parse(modeType, "LowLatencyDxgiSwapChain"), 0);
            modes.SetValue(Enum.Parse(modeType, "RedirectionSurface"), 1);
            var options = Activator.CreateInstance(optType);
            optType.GetProperty("CompositionMode")!.SetValue(options, modes);
            return builder.With((dynamic)options);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Impeller.Sample] composition override failed: {ex.Message}");
            return builder;
        }
    }
}
