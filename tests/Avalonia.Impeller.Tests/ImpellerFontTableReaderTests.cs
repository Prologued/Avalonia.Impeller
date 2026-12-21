using System.IO;
using Avalonia.Impeller.Text;
using Xunit;

namespace Avalonia.Impeller.Tests;

/// <summary>
///     sfnt 表读取器（纯函数，无原生依赖）。字体度量跨平台会飘，
///     断言一律走方向/区间/非空性质。
/// </summary>
public sealed class ImpellerFontTableReaderTests
{
    private static string? GetDefaultFontFile()
    {
        var path = ImpellerFontManager.DefaultFontFilePath();
        return path is not null && File.Exists(path) ? path : null;
    }

    [Fact]
    public void FamilyName_OfRealSystemFont_IsNonEmpty()
    {
        var file = GetDefaultFontFile();
        Assert.SkipWhen(file is null, "无系统字体目录的环境（容器）——扫描路径由 FontManager 测试覆盖");

        var data = File.ReadAllBytes(file!);
        Assert.True(ImpellerFontTableReader.TryReadFamilyName(data, out var family));
        Assert.False(string.IsNullOrWhiteSpace(family));
    }

    [Fact]
    public void Style_OfRealSystemFont_IsInPlausibleRange()
    {
        var file = GetDefaultFontFile();
        Assert.SkipWhen(file is null, "无系统字体目录的环境（容器）");

        var data = File.ReadAllBytes(file!);
        Assert.True(ImpellerFontTableReader.TryReadStyle(data, out var weight, out _));
        Assert.InRange(weight, 100, 900);
    }

    [Fact]
    public void GarbageBytes_AreRejectedByAllReaders()
    {
        var garbage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        Assert.False(ImpellerFontTableReader.TryReadTableDirectory(garbage, out _));
        Assert.False(ImpellerFontTableReader.TryReadFamilyName(garbage, out _));
        Assert.False(ImpellerFontTableReader.TryFindTable(garbage, 0x6E616D65, out _));
    }

    [Fact]
    public void EmptyData_IsRejected()
    {
        Assert.False(ImpellerFontTableReader.TryReadTableDirectory(Array.Empty<byte>(), out _));
        Assert.False(ImpellerFontTableReader.TryReadFamilyName(Array.Empty<byte>(), out _));
    }

    [Fact]
    public void TryReadStyle_MissingOs2Table_FallsBackToRegular()
    {
        // 只有表目录、没有 OS/2 表的最小 sfnt（0x00010000 + numTables=0）。
        // 头 12 字节：magic=0x00010000, numTables=0, 其余 0。
        var data = new byte[]
        {
            0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        };
        Assert.True(ImpellerFontTableReader.TryReadTableDirectory(data, out var tables));
        Assert.Empty(tables);
        Assert.True(ImpellerFontTableReader.TryReadStyle(data, out var weight, out var italic));
        Assert.Equal(400, weight); // 诚实回退：Regular
        Assert.False(italic);
    }

    [Fact]
    public void WeightFromClass_ClampsAndRounds()
    {
        Assert.Equal((Avalonia.Media.FontWeight)400, ImpellerFontManager.WeightFromClass(400));
        Assert.Equal((Avalonia.Media.FontWeight)400, ImpellerFontManager.WeightFromClass(350)); // 就近吸附
        Assert.Equal((Avalonia.Media.FontWeight)100, ImpellerFontManager.WeightFromClass(1));   // 下钳
        Assert.Equal((Avalonia.Media.FontWeight)900, ImpellerFontManager.WeightFromClass(9999)); // 上钳
    }
}
