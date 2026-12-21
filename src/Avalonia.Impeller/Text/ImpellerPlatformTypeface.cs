using System;
using System.IO;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace Avalonia.Impeller.Text;

/// <summary>
///     Impeller 后端的 <see cref="IPlatformTypeface"/>：把一份完整字体文件字节包成
///     Avalonia 12.1.1 的平台字体句柄。Avalonia 的 <see cref="GlyphTypeface"/> 构造器
///     会经 <see cref="TryGetTable"/> 读取任意 sfnt 表自行解析 cmap/OS/2/hmtx 等度量，
///     因此这里只做表目录定位与切片，不做度量解释。
///     同一份字节也被注册进进程 Impeller TypographyContext（见
///     <see cref="ImpellerTextShaperTypeface"/>），保证整形与绘制用同一个 face。
/// </summary>
public sealed class ImpellerPlatformTypeface : IPlatformTypeface
{
    private readonly byte[] _data;
    private readonly ImpellerFontTableReader.TableEntry[] _tables;
    private ImpellerFontTableReader.CmapCoverage? _cmapCoverage;
    private bool _cmapParsed;

    /// <summary>已解析的身份（供家族索引与 Impeller ParagraphStyle 匹配使用）。</summary>
    public string FamilyName { get; }

    public FontSimulations FontSimulations { get; }

    public FontStretch Stretch { get; }

    public FontStyle Style { get; }

    public FontWeight Weight { get; }

    public ImpellerPlatformTypeface(
        byte[] data,
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        FontSimulations fontSimulations)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        FamilyName = familyName;
        Style = style;
        Weight = weight;
        Stretch = stretch;
        FontSimulations = fontSimulations;

        if (!ImpellerFontTableReader.TryReadTableDirectory(data, out _tables))
            _tables = Array.Empty<ImpellerFontTableReader.TableEntry>();
    }

    /// <summary>底层字体字节（注册进 Impeller TypographyContext 时使用）。</summary>
    public byte[] FontData => _data;

    /// <summary>打开整个字体文件的只读流。</summary>
    public bool TryGetStream(out Stream stream)
    {
        stream = new MemoryStream(_data, writable: false);
        return true;
    }

    /// <summary>按 sfnt tag 切出表数据（Avalonia Base 的表解析器入口）。</summary>
    public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
    {
        table = default;
        var tagValue = TagToUInt(tag.ToString());
        foreach (var t in _tables)
        {
            if (t.Tag != tagValue)
                continue;
            if (t.Offset > (uint)_data.Length || t.Offset + t.Length > (uint)_data.Length)
                return false;
            table = new ReadOnlyMemory<byte>(_data, (int)t.Offset, (int)t.Length);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     该 face 的 cmap 是否覆盖指定码位（惰性解析一次；解析失败按不覆盖）。
    ///     FontManager 的逐字符回退（Skia MatchCharacter 等价物）用。
    /// </summary>
    public bool CoversCodepoint(int codepoint)
    {
        if (!_cmapParsed)
        {
            _cmapParsed = true;
            _ = ImpellerFontTableReader.TryReadCmapCoverage(_data, out _cmapCoverage);
        }

        return _cmapCoverage?.Covers(codepoint) ?? false;
    }

    // OpenTypeTag 没有公开的数值 getter（12.1.1 反射核实），ToString() 给出 4 字符
    // tag（如 "name"/"OS/2"），转回大端 uint 与表目录比对。
    private static uint TagToUInt(string tag)
    {
        uint v = 0;
        for (var i = 0; i < 4 && i < tag.Length; i++)
            v = (v << 8) | tag[i];
        return v << ((4 - Math.Min(4, tag.Length)) * 8);
    }


    public void Dispose()
    {
        // 字体字节由 TypographyContextCache 钉住、由 GlyphTypeface 共享；无逐实例资源。
    }
}
