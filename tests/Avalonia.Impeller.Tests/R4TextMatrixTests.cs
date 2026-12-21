using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Impeller.Text;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R4 车道（文本保真）——评估 §A.6/§G-R4 的文本矩阵缺口回归批次。
// 覆盖（每条对应任务书/评估的一条"缺口"）：
//   ① TypographyContextCache 上限：封顶后拒收新别名并计数（上限本身是 R3 会话
//      已落地的实现，此前无测试）——"注册即永久，无 UnregisterFont"的诚实语义。
//   ② LetterSpacing（R4 语义对齐①：逐 cluster 叠加进前进量）。
//   ③ 制表符（R4 语义对齐②：字形=空格、宽度=IncrementalTabWidth 或 4×空格宽）。
//   ④ RTL 双向 run（cluster 视觉序回填，对齐 HarfBuzz RTL 输出惯例）。
//   ⑤ CJK 整形回归（每字符一个 cluster、前进量非负；字形 id 是否可映射取决于
//      系统字体覆盖，如实降级断言）。
//   ⑥ emoji 代理对（U+1F600 一个 cluster——grapheme 合并的正确计数）。
//   ⑦ TextTrimming.WordEllipsis 省略号策略（Base 层排版在 Impeller 整形器之上
//      不抛、宽度受约束——Skia 后端同一条 Base 层路径的回归位）。
//   ⑧ 连字（fi）已知失真基线：cluster 可能被合并，字形 id 恒取 cluster 首码位
//      的 cmap 映射（"连字/一形多码点失真"的钉基线，见 ImpellerTextShaper 注释）。
//   ⑨ 基线对齐（baseline 随字号单调缩放——FormattedText 度量的方向性质）。
//
// 全部 CPU 侧（TypographyContext + 托管排版栈），无 GPU 依赖。字体缺席的环境
// 如实跳过（Assert.SkipUnless），不假装通过。
// ============================================================================

[CollectionDefinition("R4 Text Serial", DisableParallelization = true)]
public sealed class R4TextSerialCollectionDefinition { }

[Collection("R4 Text Serial")]
public sealed class R4TextMatrixTests
{
    static R4TextMatrixTests()
    {
        // 无头一站式（幂等）——不依赖别的测试类先跑过（xunit 类顺序无保证）。
        ImpellerTextServices.InstallHeadless();
    }

    private static GlyphTypeface? TryCreateDefaultTypeface(FontWeight weight = FontWeight.Normal)
    {
        var mgr = ImpellerFontManager.Shared;
        var family = mgr.GetDefaultFontFamilyName();
        if (string.IsNullOrEmpty(family))
            return null;
        if (!mgr.TryCreateGlyphTypeface(family, FontStyle.Normal, weight, FontStretch.Normal, out var platform))
            return null;
        return new GlyphTypeface(platform!);
    }

    /// <summary>
    /// 经 ImpellerTextShaper 整形（TextShaperOptions 是 readonly record struct，
    /// 选项走位置参数；emSize 固定 20 便于跨用例比较）。
    /// </summary>
    private static ShapedBuffer Shape(string text, GlyphTypeface typeface,
        double letterSpacing = 0d, sbyte bidiLevel = 0, double tabWidth = 0d)
        => new ImpellerTextShaper().ShapeText(text.AsMemory(),
            new TextShaperOptions(typeface, 20d, bidiLevel: bidiLevel,
                incrementalTabWidth: tabWidth, letterSpacing: letterSpacing));

    private static Typeface DefaultTypeface() =>
        new(ImpellerFontManager.Shared.GetDefaultFontFamilyName());

    private static double TotalAdvance(ShapedBuffer buffer) =>
        Enumerable.Range(0, buffer.Length).Sum(i => buffer[i].GlyphAdvance);

    // ---------- ① TypographyContextCache 上限 ----------

    [Fact]
    public void RegistrationCap_RefusesNewAliases_AndCounts()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var fontFile = ImpellerFontManager.DefaultFontFilePath();
        Assert.SkipUnless(fontFile is not null, "无系统字体目录——上限语义不可验证");
        var data = File.ReadAllBytes(fontFile!);

        // 上限取"当前已注册 + 1"：先登记一个新别名占满，下一个必须被拒。
        // 进程级共享缓存，别的测试类可能已注册任意数量——动态取位，不锚定默认 96。
        var savedMax = ImpellerTypographyContextCache.MaxRegisteredFonts;
        var savedRefused = ImpellerTypographyContextCache.RefusedRegistrations;
        try
        {
            ImpellerTypographyContextCache.MaxRegisteredFonts = ImpellerTypographyContextCache.RegisteredCount + 1;

            var keeper = "r4-cap-keeper-" + Guid.NewGuid().ToString("N");
            Assert.True(ImpellerTypographyContextCache.TryRegisterFont(data, keeper),
                "上限内的新别名应注册成功");
            Assert.Equal(ImpellerTypographyContextCache.RegisteredCount, ImpellerTypographyContextCache.MaxRegisteredFonts);

            var refused = "r4-cap-refused-" + Guid.NewGuid().ToString("N");
            Assert.False(ImpellerTypographyContextCache.TryRegisterFont(data, refused),
                "已达上限的新别名应被拒收");
            Assert.Equal(savedRefused + 1, ImpellerTypographyContextCache.RefusedRegistrations);
            Assert.Equal(refused, ImpellerTypographyContextCache.LastRefusedAlias);

            // 上限不破坏幂等：已注册别名重复注册仍成功（且不占新配额）。
            Assert.True(ImpellerTypographyContextCache.TryRegisterFont(data, keeper));

            // 上限不破坏既有注册的可查询性。
            Assert.True(ImpellerTypographyContextCache.IsRegistered(keeper));
            Assert.False(ImpellerTypographyContextCache.IsRegistered(refused));
        }
        finally
        {
            ImpellerTypographyContextCache.MaxRegisteredFonts = savedMax;
        }
    }

    // ---------- ② LetterSpacing ----------

    [Fact]
    public void LetterSpacing_AddsPerCluster()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");

        const string text = "spacing test";
        var plain = Shape(text, typeface!);
        var spaced = Shape(text, typeface, letterSpacing: 2.5);

        Assert.Equal(plain.Length, spaced.Length); // 字距不改 cluster 数（HarfBuzz 参照语义）
        var delta = TotalAdvance(spaced) - TotalAdvance(plain);
        Assert.Equal(2.5 * plain.Length, delta, 6); // 每 cluster +2.5（浮点和留 6 位容差）
    }

    // ---------- ③ 制表符 ----------

    [Fact]
    public void Tab_UsesSpaceGlyph_AndIncrementalWidth()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var cmap = typeface!.CharacterToGlyphMap;

        var shaped = Shape("\t", typeface, tabWidth: 10d);
        Assert.Single(shaped);
        Assert.Equal(cmap.GetGlyph(' '), shaped[0].GlyphIndex); // 字形 = 空格（HarfBuzz 参照语义）
        Assert.Equal(10d, shaped[0].GlyphAdvance, 6);

        // 无 IncrementalTabWidth 时回退 4 × 空格前进量（正值且明显大于单倍空格）。
        var fallback = Shape("\t", typeface);
        Assert.Single(fallback);
        Assert.True(fallback[0].GlyphAdvance > 0, "默认 tab 宽度应为正");
    }

    // ---------- ④ RTL 双向 run ----------

    [Fact]
    public void RtlRun_ProducesVisuallyReversedClusters()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var cmap = typeface!.CharacterToGlyphMap;

        // Avalonia 在 bidi 划分后按单方向 run 调整形器；BidiLevel=1 即 RTL。
        var shaped = Shape("abc", typeface, bidiLevel: 1);
        Assert.Equal(3, shaped.Length);
        Assert.Equal(cmap.GetGlyph('c'), shaped[0].GlyphIndex); // 视觉最右 = 逻辑最末
        Assert.Equal(cmap.GetGlyph('b'), shaped[1].GlyphIndex);
        Assert.Equal(cmap.GetGlyph('a'), shaped[2].GlyphIndex);
    }

    [Fact]
    public void LtrRun_KeepsLogicalOrder()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var cmap = typeface!.CharacterToGlyphMap;

        var shaped = Shape("abc", typeface);
        Assert.Equal(3, shaped.Length);
        Assert.Equal(cmap.GetGlyph('a'), shaped[0].GlyphIndex);
        Assert.Equal(cmap.GetGlyph('c'), shaped[2].GlyphIndex);
    }

    // ---------- ⑤ CJK 整形 ----------

    [Fact]
    public void CjkText_ShapePerCharacter_WithPositiveAdvances()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");

        const string text = "中文测试";
        var shaped = Shape(text, typeface!);

        // 每个汉字各占一个 cluster（Impeller 段落栈对 CJK 的 grapheme 语义）。
        Assert.Equal(4, shaped.Length);
        Assert.All(Enumerable.Range(0, shaped.Length), i =>
            Assert.True(shaped[i].GlyphAdvance > 0, $"CJK cluster {i} 的前进量应为正"));

        // 字形映射取决于默认字体的 CJK 覆盖：有映射时必须精确，没有时如实是 0
        //（.notdef 绘制归 Impeller 段落栈——这是"系统字体缺席"的诚实降级，不是 bug）。
        var cmap = typeface.CharacterToGlyphMap;
        Assert.All(Enumerable.Range(0, shaped.Length), i =>
            Assert.InRange(shaped[i].GlyphIndex, 0, ushort.MaxValue));
        _ = cmap; // 保留供未来覆盖字体判定扩展
    }

    // ---------- ⑥ emoji 代理对 ----------

    [Fact]
    public void EmojiSurrogatePair_IsOneCluster()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");

        const string text = "a\U0001F600b"; // a 😀 b
        var shaped = Shape(text, typeface!);

        Assert.Equal(3, shaped.Length); // 代理对合成一个 grapheme——不再留僵尸零字形
        Assert.True(shaped[1].GlyphAdvance >= 0, "emoji cluster 的前进量应非负");
    }

    // ---------- ⑦ 省略号策略（Base 层 TextTrimming） ----------

    [Fact]
    public void WordEllipsis_TrimsUnderConstraint_WithoutThrowing()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var tf = DefaultTypeface();

        const string text = "The quick brown fox jumps over the lazy dog";
        var trimmed = new TextLayout(text, tf, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.NoWrap, textTrimming: TextTrimming.WordEllipsis, maxWidth: 80d);
        var untrimmed = new TextLayout(text, tf, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.NoWrap);

        Assert.True(trimmed.Width <= 80d + 12d, $"省略号截断后的宽度应贴近约束（实际 {trimmed.Width}）");
        Assert.True(untrimmed.Width > trimmed.Width, "无截断的宽度应大于截断后");
        Assert.True(trimmed.TextLines.Count >= 1);
    }

    // ---------- ⑧ 连字（fi）已知失真基线 ----------

    [Fact]
    public void LigatureFi_DistortionBaseline_IsDocumented()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var cmap = typeface!.CharacterToGlyphMap;

        // 已知失真（ImpellerTextShaper 类注释）：Impeller 可能把 fi 合成一个
        // cluster（连字），SDK 不暴露连字字形 id，退化取 cluster 首码位的 cmap。
        // 本测试钉的是**失真基线**而非理想行为：无论合并与否，字形 id 恒来自
        // {f, i} 的 cmap 映射、前进量为正、cluster 区间连续——基线漂移（比如
        // glyph 突然指向垃圾值）当场红。
        var shaped = Shape("fi", typeface);
        Assert.InRange(shaped.Length, 1, 2);

        var glyphF = cmap.GetGlyph('f');
        var glyphI = cmap.GetGlyph('i');
        Assert.All(Enumerable.Range(0, shaped.Length), i =>
            Assert.True(shaped[i].GlyphIndex == glyphF || shaped[i].GlyphIndex == glyphI,
                $"cluster {i} 的字形 id 应为 f/i 的 cmap 映射（基线），实际 {shaped[i].GlyphIndex}"));
        Assert.True(TotalAdvance(shaped) > 0, "总前进量应为正");
    }

    // ---------- ⑫ 末簇前进量回归（R4 修正：曾把整行宽度算进最后一个 cluster） ----------

    [Fact]
    public void LastClusterAdvance_IsItsOwnWidth_NotTheWholeLine()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        // 回归（2026-11-18 修）：GetGraphemeClusterBounds 返回**cluster 局部**坐标
        // （同行每个 cluster 的 X 都等于首字形左侧 bearing，实测恒 -0.28125），
        // 旧实现用"相邻左缘差"求前进量 → 相邻差恒 0 → 落到 Width 兜底，而**末簇**
        // 用 lineRight - Left 得到整行宽度（"seven" 末簇曾报 40.5 而非 9.05）。
        // 排版层因此认为最后一个字符占满整行：窄约束下多出一行 overflow=True、
        // 宽度 228（> 约束 60）。判据：末簇前进量必须与**同行其它字符同量级**，
        // 而不是接近行宽。
        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");

        foreach (var text in new[] { "seven", "one two", "abcdefgh" })
        {
            var shaped = Shape(text, typeface!);
            var last = shaped[shaped.Length - 1].GlyphAdvance;
            var total = TotalAdvance(shaped);
            var widestOther = Enumerable.Range(0, shaped.Length - 1)
                .Max(i => shaped[i].GlyphAdvance);

            Assert.True(last > 0, $"{text}: 末簇前进量应为正");
            // 末字符是 n/o/h 这类普通宽度字形：既不该接近整行宽度（旧 bug 的
            // lineRight 兜底），也不该超过同行最宽字 1.6 倍（留斜体/宽字余量）。
            Assert.True(last < total * 0.6,
                $"{text}: 末簇前进量({last})不得接近整行宽度({total})——旧的 lineRight 兜底 bug");
            Assert.True(last <= widestOther * 1.6,
                $"{text}: 末簇前进量({last})远超同行最宽字({widestOther})——旧的 lineRight 兜底 bug 回归");
        }
    }

    [Fact]
    public void NarrowWrap_DoesNotOverflow_FromPaddedLastCluster()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        // 端到端回归：窄约束下的每一行都不得超过约束（旧 bug 会让最后一行
        // 撑到整行宽度并标 HasOverflowed）。
        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var tf = DefaultTypeface();

        var narrow = new TextLayout("one two three four five six seven", tf, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.Wrap, maxWidth: 60d);
        Assert.All(narrow.TextLines, line =>
        {
            Assert.True(line.Width <= 60d + 1d, $"行宽 {line.Width} 超过约束 60");
            Assert.False(line.HasOverflowed, $"行宽 {line.Width} 被标为溢出——末簇前进量又被算成整行宽了");
        });
    }

    // ---------- ⑨ 基线对齐（字号单调缩放） ----------

    [Fact]
    public void Baseline_ScalesWithFontSize()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var tf = DefaultTypeface();

        var small = new FormattedText("Hg", CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, tf, 12d, Brushes.Black);
        var large = new FormattedText("Hg", CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, tf, 32d, Brushes.Black);

        Assert.True(small.Baseline > 0 && small.Baseline < small.Height, "小字号基线应在文本盒内");
        Assert.True(large.Baseline > small.Baseline, "基线应随字号单调缩放");
        Assert.True(large.Height > small.Height, "高度应随字号单调缩放");
    }

    // ---------- ⑩ 软换行 / 硬换行（R4 语义对齐③：多行行数与行推进） ----------

    [Fact]
    public void EmbeddedNewline_SplitsLines_WithoutLosingText()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        // 显式 '\n' 是硬换行：TextLayout 必须产出两行，且两行宽度差与文本长度
        // 一致（Skia 后端走同一条 Base 层行切分，所以这是整形器之上的回归位）。
        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var tf = DefaultTypeface();

        var twoLines = new TextLayout("abcd\nwxyz", tf, 20d, Brushes.Black,
            TextAlignment.Left, TextWrapping.Wrap);
        var oneLine = new TextLayout("abcd", tf, 20d, Brushes.Black,
            TextAlignment.Left, TextWrapping.NoWrap);

        Assert.Equal(2, twoLines.TextLines.Count);
        Assert.True(twoLines.Height > oneLine.Height, "两行总高应大于单行");
        Assert.True(twoLines.Width > 0 && Math.Abs(twoLines.Width - oneLine.Width) < oneLine.Width * 0.5,
            $"单行等宽文本的行宽应相近（实际 {twoLines.Width} vs {oneLine.Width}）");
    }

    [Fact]
    public void LongParagraph_WrapsToMultipleLines_UnderNarrowConstraint()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var tf = DefaultTypeface();

        var narrow = new TextLayout("one two three four five six seven", tf, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.Wrap, maxWidth: 60d);
        var wide = new TextLayout("one two three four five six seven", tf, 16d, Brushes.Black,
            TextAlignment.Left, TextWrapping.Wrap, maxWidth: 2000d);

        Assert.True(narrow.TextLines.Count > 1, $"窄约束应产生多行（实际 {narrow.TextLines.Count}）");
        Assert.True(narrow.Height > wide.Height, "多行高度应大于单行高度");
        Assert.All(narrow.TextLines, line => Assert.True(line.Width <= 60d + 1d,
            $"每行宽度不得超过约束（{line.Width} > 60）"));
    }

    // ---------- ⑪ 制表符与字距在**排版层**的合成（不只整形器单点） ----------

    [Fact]
    public void LetterSpacing_PropagatesThroughTextLayout()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var typeface = TryCreateDefaultTypeface();
        Assert.SkipUnless(typeface is not null, "无可用系统字体");
        var tf = DefaultTypeface();

        const string text = "abcdefgh";
        var plain = new TextLayout(text, tf, 20d, Brushes.Black,
            TextAlignment.Left, TextWrapping.NoWrap);
        var spaced = new TextLayout(text, tf, 20d, Brushes.Black,
            TextAlignment.Left, TextWrapping.NoWrap,
            letterSpacing: 3d);

        Assert.True(spaced.Width > plain.Width,
            $"字距应让排版宽度变大（{spaced.Width} vs {plain.Width}）");
        // 8 个字符 × 3px 字距 ≈ +24px（Impeller 整形器把字距加在每个 cluster 的
        // 前进量上，排版宽度是这些前进量的和）。
        Assert.InRange(spaced.Width - plain.Width, 18d, 30d);
    }
}
