using System;
using System.Globalization;
using Avalonia.Impeller.Text;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Xunit;


namespace Avalonia.Impeller.Tests;

/// <summary>
///     Avalonia 12.1.1 的 FormattedText/TextLayout 是**纯 Base 层**实现（平台侧没有
///     IFormattedTextImpl——12.1.1 已删除该接口，反射实证），其正确性完全落在
///     IFontManagerImpl + ITextShaperImpl 两个平台服务上。这里用 Impeller 文本后端
///     装配后跑真实 FormattedText/TextLayout：Measure 单调性、约束换行、命中边界。
/// </summary>
public sealed class ImpellerFormattedTextTests
{
    private readonly ITestOutputHelper _log;

    public ImpellerFormattedTextTests(ITestOutputHelper log)
    {
        _log = log;
        // 无头一站式：字体/整形器 + IAssetLoader + IPlatformRenderInterface（含文本
        // Hooks）——Base 层 FormattedText/TextLayout 排版全链路就绪（库侧幂等）。
        ImpellerTextServices.InstallHeadless();
    }

    private static Typeface? TryCreateTypeface()
    {
        var family = Avalonia.Media.FontManager.Current.DefaultFontFamily?.Name
                     ?? ImpellerFontManager.Shared.GetDefaultFontFamilyName();
        if (string.IsNullOrEmpty(family))
            return null;
        var tf = new Typeface(family);
        return string.IsNullOrEmpty(tf.FontFamily.Name) ? null : tf;
    }

    [Fact]
    public void FormattedText_MeasuresNonEmpty()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceNullable = TryCreateTypeface();
        if (typefaceNullable is null)
        {
            _log.WriteLine("SKIP：无可用字体");
            Assert.Skip("无可用字体");
        }

        Typeface typeface = typefaceNullable.Value;

        var ft = new FormattedText(
            "Measure me", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, 20d, Brushes.Black);
        Assert.True(ft.Width > 0, "宽度应为正");
        Assert.True(ft.Height > 0, "高度应为正");
        Assert.True(ft.Baseline > 0 && ft.Baseline < ft.Height, "基线应在文本盒内");
    }

    [Fact]
    public void FormattedText_WidthIsMonotonicInTextLength()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceNullable = TryCreateTypeface();
        Assert.SkipWhen(typefaceNullable is null, "无可用字体");
        Typeface typeface = typefaceNullable!.Value;

        FormattedText Make(string s) => new(
            s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 20d, Brushes.Black);

        var shortFt = Make("Hi");
        var longFt = Make("Hi there, much longer line");
        Assert.True(longFt.Width > shortFt.Width, "更长文本的宽度应严格更大");
    }

    [Fact]
    public void FormattedText_ConstraintWrapsAndGrowsHeight()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceNullable = TryCreateTypeface();
        Assert.SkipWhen(typefaceNullable is null, "无可用字体");
        Typeface typeface = typefaceNullable!.Value;

        var wrapped = new FormattedText(
            "The quick brown fox jumps over the lazy dog",
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 16d, Brushes.Black)
        {
            MaxTextWidth = 40d
        };
        var unwrapped = new FormattedText(
            "The quick brown fox jumps over the lazy dog",
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 16d, Brushes.Black);

        Assert.True(wrapped.Width <= 40d + 0.5d, "约束宽内的实际宽度不应显著超出 MaxTextWidth");
        Assert.True(wrapped.Height > unwrapped.Height, "换行后的高度应大于单行");
    }

    [Fact]
    public void FormattedText_MaxLineCountCapsHeight()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceNullable = TryCreateTypeface();
        Assert.SkipWhen(typefaceNullable is null, "无可用字体");
        Typeface typeface = typefaceNullable!.Value;

        var capped = new FormattedText(
            "one two three four five six seven eight nine ten",
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 16d, Brushes.Black)
        {
            MaxTextWidth = 48d,
            MaxLineCount = 1
        };
        var uncapped = new FormattedText(
            "one two three four five six seven eight nine ten",
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 16d, Brushes.Black)
        {
            MaxTextWidth = 48d
        };
        Assert.True(capped.Height < uncapped.Height, "单行上限的高度应小于全换行");
    }

    [Fact]
    public void TextLayout_WrapsUnderConstraint()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceNullable = TryCreateTypeface();
        Assert.SkipWhen(typefaceNullable is null, "无可用字体");
        Typeface typeface = typefaceNullable!.Value;

        var layout = new TextLayout(
            "The quick brown fox jumps over the lazy dog", typeface, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.Wrap, maxWidth: 60d);
        var single = new TextLayout(
            "The quick brown fox jumps over the lazy dog", typeface, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.NoWrap);

        Assert.True(layout.TextLines.Count > 1, "60px 约束下应多行");
        Assert.Single(single.TextLines);
        Assert.True(layout.Height > single.Height / Math.Max(1, layout.TextLines.Count),
            "多行高度应超过单行的均摊");
    }

    [Fact]
    public void TextLayout_HitTestBoundaries()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceNullable = TryCreateTypeface();
        Assert.SkipWhen(typefaceNullable is null, "无可用字体");
        Typeface typeface = typefaceNullable!.Value;

        const string text = "Hit test boundaries";
        var layout = new TextLayout(
            text, typeface, 20d, Brushes.Black, TextAlignment.Left, TextWrapping.NoWrap);

        // 首字符矩形贴左缘；末字符矩形不超总宽。
        var first = layout.HitTestTextPosition(0);
        Assert.True(Math.Abs(first.Left) < 1.5d, $"首字符左缘应≈0（实际 {first.Left}）");

        var last = layout.HitTestTextPosition(text.Length - 1);
        Assert.True(last.Right <= layout.Width + 1.5d, "末字符右缘不应超出布局宽");

        // 左端命中的位置不应晚于右端命中。
        var leftPoint = new Avalonia.Point(0d, layout.Baseline);
        var rightPoint = new Avalonia.Point(layout.Width + 10d, layout.Baseline);
        var atLeft = layout.HitTestPoint(in leftPoint);
        var atRight = layout.HitTestPoint(in rightPoint);
        Assert.True(atLeft.TextPosition <= atRight.TextPosition, "左端命中的字符位置应 ≤ 右端命中");
        Assert.InRange(atLeft.TextPosition, 0, text.Length);
    }

    [Fact]
    public void TextLayout_LineIndexLookup()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceNullable = TryCreateTypeface();
        Assert.SkipWhen(typefaceNullable is null, "无可用字体");
        Typeface typeface = typefaceNullable!.Value;

        var layout = new TextLayout(
            "first line second line third", typeface, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.Wrap, maxWidth: 50d);
        if (layout.TextLines.Count < 2)
            Assert.Skip("字体极窄时可能单行——性质只在多行时验证");

        var lastLineIndex = layout.TextLines.Count - 1;
        var lastLine = layout.TextLines[lastLineIndex];
        var end = lastLine.FirstTextSourceIndex + lastLine.Length - 1;
        Assert.InRange(layout.GetLineIndexFromCharacterIndex(end, trailingEdge: false), 0, lastLineIndex);
    }
}
