using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Impeller.Text;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using NImpeller;
using Xunit;


namespace Avalonia.Impeller.Tests;

/// <summary>
///     ImpellerTextShaper（经 Impeller Paragraph 栈整形）与 ImpellerGlyphRunImpl 的
///     性质断言：方向 / 单调 / 非零，不锚定跨平台会飘的度量魔法数。
/// </summary>
public sealed class ImpellerTextShaperTests
{
    private readonly ITestOutputHelper _log;

    public ImpellerTextShaperTests(ITestOutputHelper log) => _log = log;

    private static GlyphTypeface? TryCreateDefaultTypeface(FontWeight weight = FontWeight.Normal,
        FontStyle style = FontStyle.Normal)
    {
        var mgr = ImpellerFontManager.Shared;
        var family = mgr.GetDefaultFontFamilyName();
        if (string.IsNullOrEmpty(family))
            return null;
        if (!mgr.TryCreateGlyphTypeface(family, style, weight, FontStretch.Normal, out var platform))
            return null;
        return new GlyphTypeface(platform!);
    }

    private static double TotalAdvance(ShapedBuffer buffer) =>
        Enumerable.Range(0, buffer.Length).Sum(i => buffer[i].GlyphAdvance);

    [Fact]
    public void ShapeText_SimpleLatin_ProducesCoherentClusters()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        var shaper = new ImpellerTextShaper();
        const string text = "Hello";
        var buffer = shaper.ShapeText(text.AsMemory(), new TextShaperOptions(typeface, 20d));

        Assert.True(buffer.Length >= 1 && buffer.Length <= text.Length,
            $"cluster 数 {buffer.Length} 应在 [1, {text.Length}]");
        Assert.True(TotalAdvance(buffer) > 0, "总前进量应为正");

        var clusters = Enumerable.Range(0, buffer.Length).Select(i => buffer[i].GlyphCluster).ToArray();
        Assert.True(clusters.SequenceEqual(clusters.OrderBy(c => c)), "LTR cluster 应按逻辑序单调不减");
    }

    [Fact]
    public void ShapeText_AdvancesAreNonNegative()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        var buffer = new ImpellerTextShaper().ShapeText(
            "AVatar 0123 waV".AsMemory(), new TextShaperOptions(typeface, 16d));
        for (var i = 0; i < buffer.Length; i++)
            Assert.True(buffer[i].GlyphAdvance >= 0, $"第 {i} 个 cluster 前进量不应为负");
    }

    [Fact]
    public void ShapeText_EmptyText_EmptyBuffer()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        var buffer = new ImpellerTextShaper().ShapeText(
            string.Empty.AsMemory(), new TextShaperOptions(typeface, 20d));
        Assert.Equal(0, buffer.Length);
    }

    [Fact]
    public void ShapeText_LongerTextHasLargerTotalAdvance()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        var shaper = new ImpellerTextShaper();
        var shortWidth = TotalAdvance(shaper.ShapeText("Hello".AsMemory(), new TextShaperOptions(typeface, 20d)));
        var longWidth = TotalAdvance(shaper.ShapeText(
            "Hello world and more words".AsMemory(), new TextShaperOptions(typeface, 20d)));
        Assert.True(longWidth > shortWidth, "更长文本的总前进量应严格更大");
    }

    [Fact]
    public void ShapeText_AdvanceScalesWithFontSize()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        var shaper = new ImpellerTextShaper();
        var small = TotalAdvance(shaper.ShapeText("Scaling".AsMemory(), new TextShaperOptions(typeface, 12d)));
        var large = TotalAdvance(shaper.ShapeText("Scaling".AsMemory(), new TextShaperOptions(typeface, 24d)));
        Assert.True(large > small * 1.5d, "字号翻倍的总前进量应显著更大（方向断言，留容差）");
    }

    [Fact]
    public void ShapeText_BoldIsWiderThanRegular_WhenFamilyHasBothWeights()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var regular = TryCreateDefaultTypeface(FontWeight.Normal);
        var bold = TryCreateDefaultTypeface(FontWeight.Bold);
        if (regular is null || bold is null)
        {
            _log.WriteLine("SKIP：默认家族没有独立粗体 face（或无字体目录）");
            Assert.Skip("默认家族没有独立粗体 face（或无字体目录）");
        }

        var shaper = new ImpellerTextShaper();
        var wRegular = TotalAdvance(shaper.ShapeText("Warm Wavy".AsMemory(), new TextShaperOptions(regular, 20d)));
        var wBold = TotalAdvance(shaper.ShapeText("Warm Wavy".AsMemory(), new TextShaperOptions(bold, 20d)));
        // 家族两档权重解析到同一 face 时（合成粗体缺失），宽度可能相等——只断言不反向。
        Assert.True(wBold >= wRegular * 0.99d, "粗体总前进量不应显著小于常规体");
    }

    [Fact]
    public void ShapeText_SurrogatePairIsOneCluster()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        // U+1D11E（音乐谱号 G）是一个代理对 = 一个 grapheme cluster。
        var buffer = new ImpellerTextShaper().ShapeText("\U0001D11E".AsMemory(), new TextShaperOptions(typeface, 20d));
        Assert.Equal(1, buffer.Length);
    }

    [Fact]
    public void GlyphRunImpl_BoundsAndIntersectionsAreCoherent()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        var buffer = new ImpellerTextShaper().ShapeText(
            "Intersections".AsMemory(), new TextShaperOptions(typeface, 20d));
        var glyphInfos = Enumerable.Range(0, buffer.Length).Select(i => buffer[i]).ToArray();
        var run = ImpellerGlyphRunImpl.Create(typeface, 20d, glyphInfos, new Point(0, 20));

        Assert.Equal(20d, run.FontRenderingEmSize);
        Assert.Equal(new Point(0, 20), run.BaselineOrigin);

        // 近似行盒：宽=Σadvance，上为负（基线上方），下为正。
        var bounds = run.Bounds;
        Assert.True(bounds.Width > 0);
        Assert.True(bounds.Top < 0, "Bounds.Top（ascent）应在基线上方（负）");
        Assert.True(bounds.Bottom > 0, "Bounds.Bottom（descent）应在基线下方（正）");

        // 分界序列：0 起、单调不减、长度 = 字形数+1。
        var cuts = run.GetIntersections(0f, 100f);
        Assert.Equal(glyphInfos.Length + 1, cuts.Count);
        Assert.True(MathF.Abs(cuts[0]) < 0.01f, "首分界应为 0");
        for (var i = 1; i < cuts.Count; i++)
            Assert.True(cuts[i] >= cuts[i - 1], $"分界 {i} 应单调不减");
        Assert.True(MathF.Abs(cuts[^1] - (float)run.AdvanceWidth) < 0.01f, "末分界应=Σadvance");
    }

    [Fact]
    public void GlyphRunImpl_DrawGlyphRun_RecordsIntoDisplayList()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typefaceOrNull = TryCreateDefaultTypeface();
        Assert.SkipWhen(typefaceOrNull is null, "无可用字体");
        var typeface = typefaceOrNull!;

        var buffer = new ImpellerTextShaper().ShapeText(
            "Draw me".AsMemory(), new TextShaperOptions(typeface, 16d));
        var glyphInfos = Enumerable.Range(0, buffer.Length).Select(i => buffer[i]).ToArray();
        var run = ImpellerGlyphRunImpl.Create(typeface, 16d, glyphInfos, new Point(2, 18));

        ImpellerDisplayList? captured = null;
        using (var ctx = new global::Avalonia.Impeller.Platform.ImpellerDrawingContextImpl(
                   new PixelSize(160, 40), dl => captured = dl))
        {
            ctx.DrawGlyphRun(Brushes.Black, run);

            // 换色再画一次：段落缓存按色重建（DrawParagraph 无 paint 参数的必然形态）。
            ctx.DrawGlyphRun(Brushes.Red, run);
        }

        Assert.NotNull(captured); // Dispose 时真把 DL 建出来了——绘制路径全程未抛
    }
}
