using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Impeller.Android.Probe;

public sealed class ProbeApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            singleView.MainView = new ProbeView();
        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>
/// 探针画面：一次 Render 里画满屏底色 + 黄色矩形 + 绿色圆形 + 中英文字。
/// 根底色可见而其余缺失 = compositor 子视觉/图层问题；全部可见 = 绘制与呈现通。
/// </summary>
public sealed class ProbeView : Control
{
    public override void Render(DrawingContext context)
    {
        var b = Bounds;
        context.FillRectangle(Brushes.DarkSlateBlue, new Rect(0, 0, b.Width, b.Height));

        var center = new Rect(
            Math.Max(0, b.Width / 2 - 320),
            Math.Max(0, b.Height / 2 - 200),
            640,
            300);
        context.DrawRectangle(Brushes.Yellow, new Pen(Brushes.White, 6), center);

        var circle = new Rect(
            Math.Max(0, b.Width / 2 - 100),
            Math.Max(0, b.Height / 2 + 80),
            200,
            200);
        context.DrawEllipse(Brushes.Lime, new Pen(Brushes.White, 4), circle);

        var text = new FormattedText(
            "IMPELLER VULKAN PROBE 你好",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Roboto"),
            52,
            Brushes.White);
        context.DrawText(text, new Point(
            Math.Max(0, (b.Width - text.Width) / 2),
            Math.Max(0, b.Height / 2 - 120)));
    }
}
