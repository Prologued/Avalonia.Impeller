using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Text;

/// <summary>
///     Impeller 后端的 <see cref="IGlyphRunImpl"/>。
///     度量侧（<see cref="Bounds"/>）用 GlyphTypeface 的设计单位度量 × em 比例近似——
///     C SDK 的 Paragraph 只有行级度量，没有 run 级 ink bounds，这里诚实给“行盒近似”。
///     绘制侧：impeller.h 的绘制入口是
///     <c>ImpellerDisplayListBuilderDrawParagraph(paragraph, point)</c>——段落级、
///     无 paint 参数（颜色经 ParagraphStyle.SetForeground 烘进段落），且 SDK 没有按
///     字形 id 渲染的能力，所以这里用 GlyphTypeface 的 cmap 反查每个字形 id 的
///     代表码点、拼回字符串重建段落（简单脚本的 cmap 基本双射，重建文本与原文
///     一致；连字/一形多码点会取首个代表码点——已知失真，注释于此）。
///     <see cref="GetIntersections"/> 缺字形轮廓信息，返回前进量前缀边界
///     （字形分界 x 位）——文档语义模糊（XML doc 只说 upper/lower limit），此为
///     Skia 行为的合理近似，仅供装饰线分段使用。
/// </summary>
public sealed class ImpellerGlyphRunImpl : IGlyphRunImpl
{
    /// <summary>与 <see cref="ImpellerTextShaper"/> 一致的不换行宽度。</summary>
    private const float NoWrapWidth = 1e9f;

    private static readonly ConditionalWeakTable<GlyphTypeface, Dictionary<ushort, int>> ReverseGlyphMaps = new();

    private (ImpellerColor Color, string? GradientKey, ImpellerParagraph Paragraph, float Dx, float Dy)? _cachedParagraph;

    public ImpellerGlyphRunImpl(
        GlyphTypeface glyphTypeface,
        double fontRenderingEmSize,
        IReadOnlyList<GlyphInfo> glyphInfos,
        Point baselineOrigin)
    {
        GlyphTypeface = glyphTypeface ?? throw new ArgumentNullException(nameof(glyphTypeface));
        GlyphInfos = glyphInfos ?? Array.Empty<GlyphInfo>();
        FontRenderingEmSize = fontRenderingEmSize;
        BaselineOrigin = baselineOrigin;
        foreach (var g in GlyphInfos)
            AdvanceWidth += g.GlyphAdvance;
    }

    /// <summary>I1 的 IPlatformRenderInterface.CreateGlyphRun 工厂应转调这里。</summary>
    public static ImpellerGlyphRunImpl Create(
        GlyphTypeface glyphTypeface, double fontRenderingEmSize,
        IReadOnlyList<GlyphInfo> glyphInfos, Point baselineOrigin)
        => new(glyphTypeface, fontRenderingEmSize, glyphInfos, baselineOrigin);

    public GlyphTypeface GlyphTypeface { get; }

    public IReadOnlyList<GlyphInfo> GlyphInfos { get; }

    /// <summary>前进量总和（缓存，绘制/求交都用）。</summary>
    public double AdvanceWidth { get; private set; }

    public Point BaselineOrigin { get; }

    public double FontRenderingEmSize { get; }

    /// <summary>近似行盒：x∈[0,Σadvance]，y 按设计单位 ascent/descent × em 比例。</summary>
    public Rect Bounds
    {
        get
        {
            var metrics = GlyphTypeface.Metrics;
            var scale = FontRenderingEmSize / Math.Max(1, (int)metrics.DesignEmHeight);
            var ascent = metrics.Ascent * scale;   // Ascent 为负的设计单位
            var descent = metrics.Descent * scale; // Descent 为正的设计单位
            return new Rect(0, ascent, Math.Max(0, AdvanceWidth), descent - ascent);
        }
    }

    public IReadOnlyList<float> GetIntersections(float lowerLimit, float upperLimit)
    {
        // 无字形轮廓：给字形分界 x 位（0、a0、a0+a1、…、Σadvance）。
        var result = new List<float>(GlyphInfos.Count + 1);
        var acc = 0f;
        result.Add(0f);
        foreach (var g in GlyphInfos)
        {
            acc += (float)g.GlyphAdvance;
            result.Add(acc);
        }

        return result;
    }

    /// <summary>
    ///     取（或重建）绘制用段落；颜色或渐变指纹变才重建（DrawParagraph 无 paint
    ///     参数，颜色/着色源烘在 ParagraphStyle 里）。返回值为绘制点相对
    ///     BaselineOrigin 的偏移（x 减行左缘、y 减 alphabetic baseline——
    ///     DrawParagraph 的 point 是段落左上角）。
    ///     <para>
    ///     渐变路径（2026-11-19 渐变文字批次）：<paramref name="colorSource"/> 非空时
    ///     额外 <c>paint.SetColorSource</c>——ParagraphStyle 前景与 DrawingContext 的
    ///     填充共用同一套 Paint 装配语义（纯色 SetColor / 渐变 SetColorSource，见
    ///     PaintMapper.ApplyCommon）。此时 <paramref name="color"/> 应为调用方算好的
    ///     "White × 不透明度"（Skia 语义：shader 采样 × paint alpha）。
    ///     <paramref name="gradientKey"/> 是 PaintMapper.GradientFingerprint 的内容
    ///     指纹——颜色相等 + 指纹相等才命中缓存；停止点/渐变几何的原地改动靠它
    ///     触发重建，绝不吐陈旧段落。null = 纯色路径（与历史行为一致）。
    ///     </para>
    /// </summary>
    internal (ImpellerParagraph Paragraph, float Dx, float Dy) GetOrCreateParagraph(
        in ImpellerColor color, ImpellerColorSource? colorSource = null, string? gradientKey = null)
    {
        if (_cachedParagraph is { } cached
            && ColorsEqual(in cached.Color, in color)
            && cached.GradientKey == gradientKey)
            return (cached.Paragraph, cached.Dx, cached.Dy);

        var text = BuildDrawText();
        var shaperTypeface = ImpellerTextShaper.GetShaperTypeface(GlyphTypeface);
        var colorCopy = color; // CS1628：in 参数不能进 lambda，拷贝一份。

        var built = ImpellerTypographyContextCache.WithContext(context =>
        {
            using var paint = ImpellerPaint.New();
            paint.SetColor(colorCopy);
            if (colorSource is not null)
                paint.SetColorSource(colorSource);

            using var style = ImpellerParagraphStyle.New();
            if (style is null)
                throw new InvalidOperationException("ImpellerParagraphStyleNew returned null");
            style.SetForeground(paint);
            style.SetFontFamily(shaperTypeface.Alias);
            style.SetFontWeight(shaperTypeface.ImpellerWeight);
            style.SetFontStyle(shaperTypeface.ImpellerStyle);
            style.SetFontSize((float)FontRenderingEmSize);
            style.SetTextDirection(ImpellerTextDirection.kImpellerTextDirectionLTR); // 绘制串按视觉序拼装（见 BuildDrawText）。

            using var builder = context.ParagraphBuilderNew();
            builder.PushStyle(style);
            builder.AddText(text);
            var paragraph = builder.BuildParagraphNew(NoWrapWidth);
            if (paragraph is null)
                throw new InvalidOperationException("ImpellerParagraphBuilderBuildParagraphNew returned null");

            using var lm = paragraph.GetLineMetrics();
            var dx = lm is not null ? -(float)lm.GetLeft(0) : 0f;
            var dy = -paragraph.GetAlphabeticBaseline();
            return (paragraph, dx, dy);
        });

        // 替换单条缓存；旧段落原地 Dispose（不可变对象，无人再引用）。
        _cachedParagraph?.Paragraph.Dispose();
        _cachedParagraph = (color, gradientKey, built.paragraph, built.dx, built.dy);
        return built;
    }

    private void EnsureAdvanceWidth()
    {
        // AdvanceWidth 已在构造器里算好；保留方法作为幂等防御。
        if (GlyphInfos.Count == 0)
            AdvanceWidth = 0;
    }

    /// <summary>
    ///     反查 cmap 把字形 id 序列拼成可绘制字符串（每字形取一个代表码点，
    ///     按 run 顺序 = 视觉序）。连字/一形多码点取首个码点（失真点，见类注释）。
    /// </summary>
    private string BuildDrawText()
    {
        if (GlyphInfos.Count == 0)
            return string.Empty;

        var map = ReverseGlyphMaps.GetValue(GlyphTypeface, BuildReverseGlyphMap);
        var sb = new StringBuilder(GlyphInfos.Count);
        foreach (var g in GlyphInfos)
        {
            if (map.TryGetValue(g.GlyphIndex, out var cp))
                sb.Append(char.ConvertFromUtf32(cp));
            else
                sb.Append(' '); // 该字形无代表码点（罕见）：空格占位，保持宽度近似。
        }

        return sb.ToString();
    }

    private static bool ColorsEqual(in ImpellerColor a, in ImpellerColor b)
        => a.Red == b.Red && a.Green == b.Green && a.Blue == b.Blue && a.Alpha == b.Alpha;

    /// <summary>
    ///     全码位扫一遍 cmap，建 字形id→首个代表码点 反查表（每 typeface 一次，
    ///     ConditionalWeakTable 缓存）。用 CharacterToGlyphMap 的批量 GetGlyphs，
    ///     全程约 1.1M 次查表（毫秒级）。
    /// </summary>
    private static Dictionary<ushort, int> BuildReverseGlyphMap(GlyphTypeface typeface)
    {
        var map = new Dictionary<ushort, int>();
        var cmap = typeface.CharacterToGlyphMap;
        const int batchSize = 4096;
        var codePoints = new int[batchSize];
        var glyphIds = new ushort[batchSize];
        for (var start = 0; start <= 0x10FFFF; start += batchSize)
        {
            var n = Math.Min(batchSize, 0x110000 - start);
            for (var i = 0; i < n; i++)
                codePoints[i] = start + i;
            cmap.GetGlyphs(codePoints.AsSpan(0, n), glyphIds);
            for (var i = 0; i < n; i++)
            {
                if (glyphIds[i] != 0 && !map.ContainsKey(glyphIds[i]))
                    map[glyphIds[i]] = codePoints[i];
            }
        }

        return map;
    }

    public void Dispose()
    {
        _cachedParagraph?.Paragraph.Dispose();
        _cachedParagraph = null;
    }
}
