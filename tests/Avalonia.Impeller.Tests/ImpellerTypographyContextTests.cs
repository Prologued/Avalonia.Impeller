using System.IO;
using System.Linq;
using Avalonia.Impeller.Text;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

/// <summary>
///     进程级 TypographyContext 与字体注册（CPU 侧，无需 GPU/图形上下文——
///     impeller.h：TypographyContextNew() 不接收 ImpellerContext）。
/// </summary>
public sealed class ImpellerTypographyContextTests
{
    [Fact]
    public void TypographyContext_CanBeCreated_Headless()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var context = ImpellerTypographyContextCache.Context;
        Assert.NotNull(context);
    }

    [Fact]
    public void RegisterFont_WithRealFont_SucceedsAndIsIdempotent()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var file = ImpellerFontManager.DefaultFontFilePath();
        Assert.SkipWhen(file is null, "无字体目录的环境");

        var data = File.ReadAllBytes(file!);
        var alias = "test-idem-" + Path.GetFileNameWithoutExtension(file);
        Assert.True(ImpellerTypographyContextCache.TryRegisterFont(data, alias));
        Assert.True(ImpellerTypographyContextCache.TryRegisterFont(data, alias)); // 幂等
        Assert.True(ImpellerTypographyContextCache.IsRegistered(alias));
    }

    [Fact]
    public void RegisterFont_WithGarbage_FailsCleanly()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        Assert.False(ImpellerTypographyContextCache.TryRegisterFont(
            new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01, 0x02, 0x03 }, "test-garbage"));
        Assert.False(ImpellerTypographyContextCache.TryRegisterFont(Array.Empty<byte>(), "test-empty"));
        Assert.False(ImpellerTypographyContextCache.TryRegisterFont(new byte[16], null!));
    }

    [Fact]
    public void WithContext_ExecutesUnderLock_AndReturnsValue()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        var version = ImpellerTypographyContextCache.WithContext(c => 42);
        Assert.Equal(42, version);
    }

    [Fact]
    public void ParagraphRoundTrip_BuildLayoutAndQueryGlyphs()
    {
        TypographyGuard.RequireNativeTypography();  // Linux headless 挂死门（见 TypographyGuard）

        // 端到端 CPU 侧冒烟：注册真实字体 → 建段落（builder+style）→
        // 度量/字形查询都给出非退化结果。这是 ImpellerTextShaper 的地基。
        var file = ImpellerFontManager.DefaultFontFilePath();
        Assert.SkipWhen(file is null, "无字体目录的环境");

        var data = File.ReadAllBytes(file!);
        var alias = "roundtrip-" + Path.GetFileNameWithoutExtension(file);
        if (!ImpellerTypographyContextCache.TryRegisterFont(data, alias))
        {
            Assert.Fail("真实系统字体注册失败：" + file);
            return;
        }

        ImpellerTypographyContextCache.WithContext(context =>
        {
            using var style = ImpellerParagraphStyle.New();
            Assert.NotNull(style);
            style.SetFontFamily(alias);
            style.SetFontSize(20f);

            using var builder = context.ParagraphBuilderNew();
            Assert.NotNull(builder);
            builder.PushStyle(style);
            builder.AddText("Hello, Impeller!");
            using var paragraph = builder.BuildParagraphNew(1e6f);
            Assert.NotNull(paragraph);

            // 度量方向断言（跨平台字体度量会飘，不锚定魔法数）。
            Assert.True(paragraph.GetHeight() > 0f, "段落高度应为正");
            Assert.True(paragraph.GetLongestLineWidth() > 0f, "最长行宽应为正");
            Assert.True(paragraph.GetMaxIntrinsicWidth() >= paragraph.GetMinIntrinsicWidth(),
                "无换行固有宽不应小于最小固有宽");
            Assert.True(paragraph.GetAlphabeticBaseline() > 0f, "字母基线应在段落顶之下");

            using var glyphInfo = paragraph.CreateGlyphInfoAtCodeUnitIndexNew(0);
            Assert.NotNull(glyphInfo);
            Assert.True(glyphInfo.GetGraphemeClusterCodeUnitRangeEnd()
                        > glyphInfo.GetGraphemeClusterCodeUnitRangeBegin(),
                "首 cluster 的码元区间应为非空区间");
            return 0;
        });
    }

    [Fact]
    public void FontManager_IndexesSystemFonts_AndFindsDefaultFamily()
    {
        var manager = ImpellerFontManager.Shared;
        var names = manager.GetInstalledFontFamilyNames(checkForUpdates: false);
        Assert.SkipWhen(names.Length == 0, "容器等无字体环境");

        Assert.Contains(names, n => !string.IsNullOrWhiteSpace(n));
        Assert.All(names, n => Assert.False(string.IsNullOrWhiteSpace(n)));

        var defaultFamily = manager.GetDefaultFontFamilyName();
        Assert.False(string.IsNullOrWhiteSpace(defaultFamily));
        Assert.Contains(defaultFamily, names);

        // 默认家族按定义能造出平台 typeface。
        Assert.True(manager.TryCreateGlyphTypeface(
            defaultFamily,
            Avalonia.Media.FontStyle.Normal,
            Avalonia.Media.FontWeight.Normal,
            Avalonia.Media.FontStretch.Normal,
            out var platform));
        Assert.NotNull(platform);
        Assert.Equal(defaultFamily, platform.FamilyName, ignoreCase: true);
    }

    [Fact]
    public void FontManager_TryCreateGlyphTypeface_FromStream()
    {
        var file = ImpellerFontManager.DefaultFontFilePath();
        Assert.SkipWhen(file is null, "无字体目录的环境");

        using var stream = File.OpenRead(file!);
        Assert.True(ImpellerFontManager.Shared.TryCreateGlyphTypeface(
            stream, Avalonia.Media.FontSimulations.None, out var platform));
        Assert.NotNull(platform);

        // IFontMemory 契约：任意 sfnt 表都能切出来（挑 'cmap'）。
        Assert.True(platform.TryGetTable(
            new Avalonia.Media.Fonts.OpenTypeTag(0x636D6170), out var cmap)); // 'cmap'
        Assert.True(cmap.Length > 0);
    }

    [Fact]
    public void FontManager_GarbageStream_IsRejected()
    {
        using var stream = new MemoryStream(new byte[] { 1, 2, 3, 4, 5 });
        Assert.False(ImpellerFontManager.Shared.TryCreateGlyphTypeface(
            stream, Avalonia.Media.FontSimulations.None, out _));
    }
}
