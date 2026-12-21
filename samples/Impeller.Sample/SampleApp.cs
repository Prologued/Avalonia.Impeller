using Avalonia;
using Avalonia.Controls;
using System.Runtime.InteropServices;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Impeller;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Impeller.Sample;

/// <summary>
/// 无 XAML 的最小 Application：样式在代码里装配（示例保持零 axaml）。
/// 窗口在 Program.Main 的经典桌面生命周期回调里挂
/// （<c>StartWithClassicDesktopLifetime</c>，Avalonia 12.2.1）。
/// </summary>
internal sealed class SampleApp : Application
{
    public override void Initialize()
    {
        Name = "Impeller.Sample";
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        // 标准桌面装配点：平台服务已注册，Window 的构造合法。
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
    }
}

internal sealed class MainWindow : Window
{
    public MainWindow()
    {
        Title = "Impeller.Sample — " + ImpellerBackendDiagnostics.Describe();
        Width = 860;
        Height = 620;
        Content = BuildShell();

        // 首帧后的后端判据（社区/CI 取证用）：窗口打开先打一行，2 秒后再打一行
        // 包含 frame-drawn 的 ProbeLog 尾巴；DASHSTUDIO_IMPELLER_SAMPLE_SMOKE=1
        // （或 YUANSTUDIO_ 新名）时打印完自动关窗，便于脚本判绿。
        Opened += (_, _) => PrintBackendDiagnostics("window-opened");
        DispatcherTimer.RunOnce(() =>
        {
            PrintBackendDiagnostics("first-frames");
            if (Volatile.Read(ref _smokeExitRequested)) Close();
        }, TimeSpan.FromSeconds(2));
    }

    private static volatile bool _smokeExitRequested =
        (Environment.GetEnvironmentVariable("DASHSTUDIO_IMPELLER_SAMPLE_SMOKE")
         ?? Environment.GetEnvironmentVariable("YUANSTUDIO_IMPELLER_SAMPLE_SMOKE")
         ?? "").Trim().Equals("1", StringComparison.Ordinal);

    private static void PrintBackendDiagnostics(string tag)
    {
        Console.WriteLine($"[Impeller.Sample] {tag}: backend='{ImpellerBackendDiagnostics.Describe()}'");
        foreach (var line in ImpellerBackendDiagnostics.ProbeLog)
        {
            if (line.StartsWith("frame-drawn", StringComparison.Ordinal)
                || line.StartsWith("surface-", StringComparison.Ordinal)
                || line.StartsWith("window-target", StringComparison.Ordinal)
                || line.StartsWith("offscreen-context", StringComparison.Ordinal)
                || line.StartsWith("fingerprint", StringComparison.Ordinal))
            {
                Console.WriteLine($"[Impeller.Sample] probe: {line}");
            }
        }
    }

    /// <summary>
    /// 三个页签：① 基础绘制（渐变/文本/位图/阴影）② 离屏渲染与回读
    /// （RenderTargetBitmap → Lock/Save，impeller 模式走 R5 的自建 EGL 上下文 +
    /// glReadPixels）③ 多窗口（两个窗口各自一个 ImpellerContext，互不串纹理）。
    /// 全部走 Avalonia 公共 API——同一份代码在 Skia / Impeller 下都能跑，
    /// 便于对照。
    /// </summary>
    private static Control BuildShell()
    {
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem
        {
            Header = "1 · Draw (gradient / text / bitmap / shadow)",
            Content = new SampleRenderer(),
        });
        tabs.Items.Add(new TabItem
        {
            Header = "2 · Offscreen RenderTargetBitmap (Lock / Save)",
            Content = new OffscreenPage(),
        });
        tabs.Items.Add(new TabItem
        {
            Header = "3 · Multi-window (one context per window)",
            Content = new MultiWindowPage(),
        });
        return tabs;
    }
}

/// <summary>
/// 离屏渲染页：把图形画进 RenderTargetBitmap（离屏），再（a）画回场景、
/// （b）Lock() 读回像素做角点/中心像素自检、（c）Save() 导出 PNG。
/// impeller 模式下离屏像素来自自建 EGL 上下文 + 自建 FBO + glReadPixels；
/// Skia 模式下是它自己的光栅表面——两条路同一份代码，差异只在像素来源。
/// </summary>
internal sealed class OffscreenPage : DockPanel
{
    private readonly OffscreenCanvas _canvas;

    public OffscreenPage()
    {
        _canvas = new OffscreenCanvas();

        var rerender = new Button { Content = "Re-render offscreen", Margin = new Thickness(4) };
        rerender.Click += (_, _) => _canvas.Rerender();

        var save = new Button { Content = "Save PNG", Margin = new Thickness(4) };
        save.Click += (_, _) => _canvas.SavePngToDisk();

        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Margin = new Thickness(8),
            Children = { rerender, save },
        };

        Children.Add(buttons);
        Children.Add(_canvas);
    }
}

internal sealed class OffscreenCanvas : Control
{
    private static readonly Vector Dpi96 = new(96, 96);
    private RenderTargetBitmap? _rtb;
    private string _status = "";
    private int _renderCount;

    public OffscreenCanvas()
    {
        Rebuild();
    }

    private void Rebuild()
    {
        _renderCount++;
        try
        {
            var rtb = new RenderTargetBitmap(new PixelSize(256, 160), Dpi96);
            using (var ctx = rtb.CreateDrawingContext())
            {
                ctx.FillRectangle(Brushes.Transparent, new Rect(0, 0, 256, 160));
                ctx.FillRectangle(new SolidColorBrush(Color.FromRgb(0x1E, 0x25, 0x30)),
                    new Rect(0, 0, 256, 160));
                ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xE7, 0x4C, 0x3C)), null,
                    new RoundedRect(new Rect(24, 24, 120, 80), 10));
                ctx.DrawEllipse(Brushes.Lime, new Pen(Brushes.White, 3), new Rect(150, 40, 80, 80));
            }

            _rtb?.Dispose();
            _rtb = rtb;
            _status = $"RenderTargetBitmap 256x160 rendered (#{_renderCount}) — " +
                      $"Format={rtb.Format?.ToString() ?? "?"} Alpha={rtb.AlphaFormat?.ToString() ?? "?"}";
        }
        catch (Exception ex)
        {
            _rtb = null;
            _status = $"离屏渲染失败：{ex.GetType().Name}: {ex.Message}";
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var family = new Typeface(FontManager.Current.DefaultFontFamily);

        if (_rtb is { } rtb)
        {
            context.DrawImage(rtb, new Rect(24, 16, 384, 240));
        }
        else
        {
            context.FillRectangle(Brushes.Black, new Rect(0, 0, Bounds.Width, Bounds.Height));
        }

        new TextLayout(_status, family, 13d, Brushes.White, TextAlignment.Left, TextWrapping.NoWrap)
            .Draw(context, new Point(24, 272));

        var probe = ProbePixels(_rtb);
        new TextLayout(probe, family, 13d,
            new SolidColorBrush(Color.FromRgb(0x9B, 0xC9, 0xFF)), TextAlignment.Left, TextWrapping.NoWrap)
            .Draw(context, new Point(24, 296));
    }

    private static string ProbePixels(RenderTargetBitmap? rtb)
    {
        if (rtb is null)
            return "pixel probe: n/a (no bitmap)";

        const int w = 256, h = 160;
        try
        {
            var buffer = new byte[w * h * 4];
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                rtb.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), w * 4, w * 4);
            }
            finally
            {
                handle.Free();
            }

            var c = (80 * w + 128) * 4;
            return $"pixel probe via CopyPixels(): topLeft=({buffer[0]},{buffer[1]},{buffer[2]},{buffer[3]}) " +
                   $"center=({buffer[c]},{buffer[c + 1]},{buffer[c + 2]},{buffer[c + 3]}) " +
                   $"stride={w * 4}";
        }
        catch (Exception ex)
        {
            return $"pixel probe: CopyPixels threw {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>重新离屏渲染一帧。</summary>
    internal void Rerender() => Rebuild();

    /// <summary>导出 PNG（离屏位图 → 文件），演示 Save 路径。</summary>
    internal void SavePngToDisk()
    {
        if (_rtb is not { } rtb)
        {
            _status = "没有可导出的离屏位图";
            return;
        }

        var path = Path.Combine(AppContext.BaseDirectory, $"impeller-sample-offscreen-{_renderCount}.png");
        try
        {
            using var file = File.Create(path);
            rtb.Save(file, (BitmapEncoderOptions)null!);
            _status = $"saved {path}";
        }
        catch (Exception ex)
        {
            _status = $"Save 失败：{ex.GetType().Name}: {ex.Message}";
        }

        InvalidateVisual();
    }
}

/// <summary>
/// 多窗口页：一个按钮开第二扇窗。每扇窗在 impeller 模式下拿到**自己的**
/// ImpellerContext（ImpellerContextLifetime 记账），位图纹理按
/// (位图, context) 缓存——两扇窗画同一张位图时各上传一份，绝不共享 GL 句柄。
/// 页面上直接显示当前存活的窗口 context 数（诊断值，不是装饰）。
/// </summary>
internal sealed class MultiWindowPage : DockPanel
{
    public MultiWindowPage()
    {
        var open = new Button { Content = "Open second window", Margin = new Thickness(4) };
        open.Click += (_, _) => MultiWindowState.Open();

        var close = new Button { Content = "Close extra windows", Margin = new Thickness(4) };
        close.Click += (_, _) => MultiWindowState.CloseAll();

        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Margin = new Thickness(8),
            Children = { open, close },
        };

        Children.Add(buttons);
        Children.Add(new MultiWindowCanvas());
    }
}

internal sealed class MultiWindowCanvas : Control
{
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var family = new Typeface(FontManager.Current.DefaultFontFamily);
        context.FillRectangle(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x22)),
            new Rect(0, 0, Bounds.Width, Bounds.Height));

        new TextLayout("Multi-window / multi-context", family, 20d, Brushes.White,
            TextAlignment.Left, TextWrapping.NoWrap).Draw(context, new Point(24, 16));

        var lines = new[]
        {
            $"extra windows open this session: {MultiWindowState.Count}",
            $"live Impeller contexts (Avalonia.Impeller.Platform.ImpellerContextLifetime.LiveCount): {Avalonia.Impeller.Platform.ImpellerContextLifetime.LiveCount}",
            $"backend: {ImpellerBackendDiagnostics.Describe()}",
            "",
            "Each window owns its own ImpellerContext (ImpellerWindowSurface).",
            "Bitmap textures are cached per (bitmap, context) — two windows drawing",
            "the same bitmap each upload their own texture; nothing crosses contexts.",
            "",
            "In Skia mode the same page works too (LiveCount stays 0 — no Impeller contexts).",
        };
        var y = 56;
        foreach (var line in lines)
        {
            new TextLayout(line, family, 13d,
                new SolidColorBrush(Color.FromRgb(0xBD, 0xC3, 0xC7)), TextAlignment.Left, TextWrapping.NoWrap)
                .Draw(context, new Point(24, y));
            y += 22;
        }
    }
}

internal static class MultiWindowState
{
    private static readonly List<Window> ExtraWindows = new();
    private static int _opened;

    public static int Opened => _opened;

    public static void Open()
    {
        _opened++;
        var window = new Window
        {
            Title = $"Impeller.Sample — extra window #{_opened}",
            Width = 560,
            Height = 420,
            Content = new SampleRenderer(),
        };
        window.Closed += (_, _) =>
        {
            ExtraWindows.Remove(window);
            _opened = Math.Max(0, _opened - 1);
        };
        ExtraWindows.Add(window);
        window.Show();
    }

    public static void CloseAll()
    {
        foreach (var window in ExtraWindows.ToArray())
        {
            window.Close();
        }
    }

    public static int Count => ExtraWindows.Count;
}

/// <summary>
/// 自绘演示面板：渐变 / 文本 / 位图 / 阴影四样，一份代码双后端跑。
/// </summary>
internal sealed class SampleRenderer : Control
{
    private static readonly Vector Dpi96 = new(96, 96);

    private readonly WriteableBitmap? _bitmap;

    public SampleRenderer()
    {
        _bitmap = CreateDemoBitmap();
    }

    /// <summary>写一帧 64×64 的四象限位图（斜向渐入的 alpha 演示预乘语义）。</summary>
    private static WriteableBitmap CreateDemoBitmap()
    {
        var bitmap = new WriteableBitmap(new PixelSize(64, 64), Dpi96,
            PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        using (var frame = bitmap.Lock())
        {
            // 不用 unsafe：写入托管缓冲再拷进帧（Media 层同款约定）。
            var buffer = new byte[frame.Size.Height * frame.RowBytes];
            for (var y = 0; y < frame.Size.Height; y++)
            {
                for (var x = 0; x < frame.Size.Width; x++)
                {
                    var o = y * frame.RowBytes + x * 4;
                    bool rightTop = x >= 32 && y < 32;
                    bool leftBottom = x < 32 && y >= 32;
                    // BGRA8888 预乘：alpha 斜向渐入，RGB 按 alpha 预乘（v*a/255）。
                    var a = 80 + (x + y) * 150 / 64;
                    buffer[o] = (byte)(rightTop || leftBottom ? 40 * a / 255 : 255 * a / 255); // B
                    buffer[o + 1] = (byte)(rightTop || leftBottom ? 160 * a / 255 : 80 * a / 255); // G
                    buffer[o + 2] = (byte)(rightTop || leftBottom ? 40 * a / 255 : 220 * a / 255); // R
                    buffer[o + 3] = (byte)a; // A
                }
            }

            Marshal.Copy(buffer, 0, frame.Address, buffer.Length);
        }

        return bitmap;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        // 1) 渐变底。
        var gradient = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x1E, 0x25, 0x30), 0),
                new GradientStop(Color.FromRgb(0x2E, 0x86, 0xC1), 0.6),
                new GradientStop(Color.FromRgb(0x9B, 0x59, 0xB6), 1),
            },
        };
        context.FillRectangle(gradient, new Rect(0, 0, Bounds.Width, Bounds.Height));

        // 2) 文本（TextLayout 是 Base 层管线——双后端同一条路）。
        var family = new Typeface(FontManager.Current.DefaultFontFamily);
        var title = new TextLayout("Impeller renderer demo", family, 26d, Brushes.White,
            TextAlignment.Left, TextWrapping.NoWrap);
        title.Draw(context, new Point(48, 20));

        // 3) BoxShadow 卡片（impeller 模式 = R1 的 Skia 逐行镜像实现）。
        var shadow = new BoxShadows(new BoxShadow
        {
            OffsetX = 0,
            OffsetY = 10,
            Blur = 24,
            Spread = 0,
            Color = Color.FromArgb(160, 0, 0, 0),
            IsInset = false,
        });
        context.DrawRectangle(
            new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFA)), null,
            new Rect(48, 72, 320, 96), radiusX: 12, radiusY: 12, boxShadows: shadow);

        var note = new TextLayout("gradient + text + bitmap + box-shadow in one code path", family, 14d,
            new SolidColorBrush(Color.FromRgb(0x2C, 0x3E, 0x50)),
            TextAlignment.Left, TextWrapping.NoWrap);
        note.Draw(context, new Point(64, 104));

        // 4) 位图（原尺寸 + 2× 放大——impeller 模式走纹理上传路径）。
        if (_bitmap is { } bitmap)
        {
            context.DrawImage(bitmap, new Rect(48, 200, 64, 64));
            context.DrawImage(bitmap, new Rect(128, 200, 128, 128));
        }

        // 5) 半透明叠加（评估 B-10 的预乘语义在双后端下应肉眼一致）。
        context.FillRectangle(
            new SolidColorBrush(Color.FromArgb(110, 0xE7, 0x4C, 0x3C)),
            new Rect(48, 344, 208, 64));

        // 状态行：正在跑哪个后端（标题栏同源）。
        var footer = new TextLayout("backend: " + ImpellerBackendDiagnostics.Describe(),
            family, 12d, Brushes.White, TextAlignment.Left, TextWrapping.NoWrap);
        footer.Draw(context, new Point(8, Bounds.Height - 20));
    }
}
