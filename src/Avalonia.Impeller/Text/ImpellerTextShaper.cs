using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Text;

/// <summary>
///     Impeller 段落栈的整形器适配层：把 Avalonia 的
///     <see cref="ITextShaperImpl.ShapeText"/> 请求映射成一次 Impeller Paragraph 布局，
///     再从 <c>ImpellerGlyphInfo</c>（grapheme cluster 查询）反提每个 cluster 的前进量。
///     这是 C SDK 提供文本整形的唯一途径：impeller.h 没有裸整形（HarfBuzz 形状）入口，
///     也没有逐字形 advance API；cluster 前进量 = 相邻 cluster 的左缘差，
///     行尾 cluster 用行右缘兜底、再次兜底用 cluster 包围盒宽度。
///     GlyphIndex 不来自 Impeller（SDK 不暴露字形 id），而是用 Avalonia 自产的
///     <see cref="GlyphTypeface"/> cmap（<c>CharacterToGlyphMap</c>）把 cluster 首字符
///     映到字形 id——整形（哪些字符组成一个 cluster、前进多少）交给 Impeller，
///     字形编号交给 Avalonia 的字体解析器，两边各做擅长的事。
///     <para>
///         R4 语义对齐（对照物 = Avalonia.Harfbuzz 12.1.1 的 TextShaperImpl，反编译核对）：
///         ① <see cref="TextShaperOptions.LetterSpacing"/> 逐 cluster 加进前进量；
///         ② '\t' cluster 的字形 = 空格字形、前进量 = IncrementalTabWidth（>0 时），
///         否则 = 4 × 空格前进量 × em 比例；③ 缓冲区按 Impeller 实际产出的 cluster
///         数分配（ZWJ 序列/组合记号合成的 grapheme 不再留下尾部零字形）。
///         已知边界（如实）：FontFeatures 无法传给 Impeller（C SDK 的
///         ImpellerParagraphStyle 没有 font-feature/letter-spacing/word-spacing setter，
///         字节级核实）；字形偏移 Impeller 侧不可得（恒 0）；连字/上下文形式的
///         字形 id 退化为 cluster 首码位的 cmap 映射。
///     </para>
/// </summary>
public sealed class ImpellerTextShaper : ITextShaperImpl
{
    /// <summary>“不换行”的段落宽度：远超任何现实 glyph run，且是有限值（避免原生侧溢出）。</summary>
    private const float NoWrapWidth = 1e9f;

    private static readonly ConditionalWeakTable<GlyphTypeface, ImpellerTextShaperTypeface> TypefaceCache = new();

    public ITextShaperTypeface CreateTypeface(GlyphTypeface glyphTypeface)
    {
        if (glyphTypeface is null)
            throw new ArgumentNullException(nameof(glyphTypeface));
        return TypefaceCache.GetValue(glyphTypeface, tf => new ImpellerTextShaperTypeface(tf));
    }

    /// <summary>取（并缓存）整形器侧 typeface 信息：Impeller 家族别名 + 字重/斜体。</summary>
    internal static ImpellerTextShaperTypeface GetShaperTypeface(GlyphTypeface glyphTypeface)
    {
        return TypefaceCache.GetValue(glyphTypeface, tf => new ImpellerTextShaperTypeface(tf));
    }

    public ShapedBuffer ShapeText(ReadOnlyMemory<char> text, TextShaperOptions options)
    {
        var typeface = options.GlyphTypeface;
        if (typeface is null)
        {
            // 无 typeface 的整形请求退回默认家族（Avalonia 侧 TextShaperOptions 默认值有
            // typeface，但防御直接 default(options) 的调用方）。
            if (!ImpellerFontManager.Shared.TryCreateGlyphTypeface(
                    ImpellerFontManager.Shared.GetDefaultFontFamilyName(),
                    FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var platform))
                throw new InvalidOperationException("Impeller 文本后端没有可用字体（系统字体目录为空？）");
            typeface = new GlyphTypeface(platform);
        }

        var emSize = options.FontRenderingEmSize > 0 ? options.FontRenderingEmSize : 12d;
        var bidiLevel = options.BidiLevel;
        var isLTR = (bidiLevel & 1) == 0;

        if (text.Length == 0)
            return new ShapedBuffer(text, 0, typeface, emSize, bidiLevel);

        var shaperTypeface = GetShaperTypeface(typeface);
        var clusters = new List<ClusterBox>(ClusterCount(text.Span));

        ImpellerTypographyContextCache.WithContext(context =>
        {
            using var style = ImpellerParagraphStyle.New();
            if (style is null)
                throw new InvalidOperationException("ImpellerParagraphStyleNew returned null");
            style.SetFontFamily(shaperTypeface.Alias);
            style.SetFontWeight(shaperTypeface.ImpellerWeight);
            style.SetFontStyle(shaperTypeface.ImpellerStyle);
            style.SetFontSize((float)emSize);
            // Avalonia 在 bidi 划分后按单方向 run 调整形器；方向由调用方 bidiLevel 给出。
            style.SetTextDirection(isLTR
                ? ImpellerTextDirection.kImpellerTextDirectionLTR
                : ImpellerTextDirection.kImpellerTextDirectionRTL);

            using var builder = context.ParagraphBuilderNew();
            if (builder is null)
                throw new InvalidOperationException("ImpellerParagraphBuilderNew returned null");
            builder.PushStyle(style);
            builder.AddText(text.ToString());
            using var paragraph = builder.BuildParagraphNew(NoWrapWidth);
            if (paragraph is null)
                throw new InvalidOperationException("ImpellerParagraphBuilderBuildParagraphNew returned null");

            using var lineMetrics = paragraph.GetLineMetrics();
            var lineLeft = lineMetrics is not null ? lineMetrics.GetLeft(0) : 0d;
            var lineRight = lineLeft + (lineMetrics is not null ? lineMetrics.GetWidth(0) : 0d);

            // 第一遍：逐 cluster 查询（用 GetGraphemeClusterCodeUnitRangeEnd 从 cluster
            // 起点 直接跳到下一个 cluster——native 侧每次查询都新建包装对象+引用计数，
            // 按 code unit 逐查是 O(units) 次原生调用，按 cluster 跳是 O(clusters) 次）。
            var span = text.Span;
            var lastBegin = -1L;
            var i = 0;
            while (i < span.Length)
            {
                using var info = paragraph.CreateGlyphInfoAtCodeUnitIndexNew((ulong)i);
                if (info is null)
                    break; // native 拒答：保住已收集的 cluster，其余按兜底宽度。

                var begin = (long)info.GetGraphemeClusterCodeUnitRangeBegin();
                var end = (long)info.GetGraphemeClusterCodeUnitRangeEnd();
                if (begin != lastBegin)
                {
                    // R4 修正（2026-11-18）：GetGraphemeClusterBounds 返回的是
                    // **cluster 局部**坐标——同一行里每个 cluster 的 X 都等于该行
                    // 首字形的左侧 bearing（实测 Segoe UI 16px 恒为 -0.28125），
                    // 不是段落内的绝对位置。因此"相邻左缘差"永远为 0，旧实现落到
                    // Width 兜底，而**行尾 cluster** 用 lineRight-Left 得到的是
                    // 整行宽度（"seven" 末簇 advance=40.5 而非 9.05，"one two" 末簇
                    // 57.8 而非 9.4）——排版层于是把最后一个字符算成一整行宽。
                    // 实测 Width 本身即该 cluster 的前进量：逐簇 Width 之和精确等于
                    // 行宽（"seven" 40.242、全 W 串 119.56、全 i 串 31）。故只取
                    // Width；lineRight 仅在 Width 缺失时兜底。
                    info.GetGraphemeClusterBounds(out var rect);
                    clusters.Add(new ClusterBox(begin, rect.X, rect.Width));
                    lastBegin = begin;
                }

                // range 区间损坏（end ≤ i）时前进 1，防死循环；正常时跳到区间尾。
                i = end > i ? (int)Math.Min(end, span.Length) : i + 1;
            }

            // 每个 cluster 的前进量 = 它的字形宽（rect.Width；见第一遍的 R4 修正注释）。
            // 只有 native 给出非正宽（空簇/退化数据）时才用行剩余宽度兜底。
            for (var c = 0; c < clusters.Count; c++)
            {
                if (clusters[c].Width > 0)
                {
                    clusters[c] = clusters[c] with { Advance = clusters[c].Width };
                    continue;
                }

                var advance = c + 1 < clusters.Count
                    ? clusters[c + 1].Left - clusters[c].Left
                    : lineRight - clusters[c].Left;
                clusters[c] = clusters[c] with { Advance = advance > 0 ? advance : 0 };
            }

            return 0; // WithContext 泛型占位。
        });

        // RTL run：按视觉序（倒序）回填，对齐 HarfBuzz 的 RTL 输出惯例。
        if (!isLTR)
            clusters.Reverse();

        // R4：缓冲区按 Impeller 实际 cluster 数分配（ZWJ 序列/组合记号被 Impeller
        // 合成一个 grapheme 时，不再留下“glyph=0/advance=0”的尾部僵尸条目）。
        var buffer = new ShapedBuffer(text, clusters.Count, typeface, emSize, bidiLevel);

        var cmap = typeface.CharacterToGlyphMap;
        var s = text.Span;
        var letterSpacing = options.LetterSpacing;
        var tabWidth = options.IncrementalTabWidth;
        var metrics = typeface.Metrics;
        var emScale = emSize / Math.Max(1, (int)metrics.DesignEmHeight);

        for (var i = 0; i < clusters.Count; i++)
        {
            var c = clusters[i];
            var begin = (int)Math.Min(c.Begin, int.MaxValue);
            var codepoint = CodepointAt(s, begin);
            var glyph = cmap.GetGlyph(codepoint);
            var advance = c.Advance;

            if (codepoint == '\t')
            {
                // Avalonia.Harfbuzz 同款 tab 语义：字形=空格，宽度=IncrementalTabWidth
                // 或 4 × 空格前进量（设计单位 × em 比例）。
                glyph = cmap.GetGlyph(' ');
                if (tabWidth > 0)
                {
                    advance = tabWidth;
                }
                else
                {
                    var spaceAdvance = (ushort)0;
                    _ = typeface.TryGetHorizontalGlyphAdvance(glyph, out spaceAdvance);
                    advance = 4 * spaceAdvance * emScale;
                }
            }

            // LetterSpacing 逐 cluster 叠加（Harfbuzz 参照实现同款）。
            buffer[i] = new GlyphInfo(glyph, begin, advance + letterSpacing, default);
        }

        return buffer;
    }

    /// <summary>grapheme cluster 数量（按 code unit 逐个查询的前置近似：代理对按 1 个 cluster 计）。</summary>
    private static int ClusterCount(ReadOnlySpan<char> text)
    {
        var count = 0;
        var i = 0;
        while (i < text.Length)
        {
            count++;
            // 高代理项后跟低代理项 = 一个 cluster（U+10000 以上的码点）。
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i += 2;
            else
                i++;
        }

        return count;
    }

    private static int CodepointAt(ReadOnlySpan<char> text, int index)
    {
        if (index < 0 || index >= text.Length)
            return 0;
        var c = text[index];
        if (char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            return char.ConvertToUtf32(c, text[index + 1]);
        return c;
    }

    /// <summary>一个 grapheme cluster 的段落空间位置（逻辑序）。</summary>
    private record struct ClusterBox(long Begin, double Left, double Width)
    {
        public double Advance { get; set; }
    }
}
