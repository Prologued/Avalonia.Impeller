using System;
using System.Buffers.Binary;
using System.Text;

namespace Avalonia.Impeller.Text;

/// <summary>
///     只读解析 sfnt（.ttf/.otf/.ttc 首个 face）字体文件的最小表目录与 'name'/'OS/2' 表。
///     Avalonia 12.1.1 的 <see cref="Media.GlyphTypeface"/> 自己解析字体度量（经
///     <see cref="Media.IPlatformTypeface"/>/<see cref="Media.IFontMemory.TryGetTable"/>），
///     这里只解析字形运行车道需要的两件事：家族名（字体发现/索引）与
///     usWeightClass/fsSelection（家族内粗细/斜体匹配）。
///     解析不到的字段诚实回退（家族名 null、weight 400、非斜体）。
/// </summary>
public static class ImpellerFontTableReader
{
    /// <summary>sfnt 表记录：tag/offset/length。</summary>
    public readonly record struct TableEntry(uint Tag, uint Offset, uint Length);

    /// <summary>
    ///     读取表目录。支持 0x00010000 / 'OTTO' / 'true' / 'ttcf'（取第一个 face）。
    ///     数据不足或幻数不符返回 false。
    /// </summary>
    public static bool TryReadTableDirectory(ReadOnlySpan<byte> data, out TableEntry[] tables)
    {
        tables = Array.Empty<TableEntry>();
        if (data.Length < 12)
            return false;

        uint baseOffset = 0;
        var magic = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0, 4));
        if (magic == 0x74746366) // 'ttcf'
        {
            if (data.Length < 16)
                return false;
            // TTC: tag, version, numFonts, offsets[numFonts] —— 取第一个 face。
            baseOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
            if (baseOffset + 12 > (uint)data.Length)
                return false;
            magic = BinaryPrimitives.ReadUInt32BigEndian(data.Slice((int)baseOffset, 4));
        }

        if (magic is not (0x00010000 or 0x4F54544F or 0x74727565)) // 1.0 / 'OTTO' / 'true'
            return false;

        var numTables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice((int)baseOffset + 4, 2));
        if (numTables > 1024)
            return false; // 0 张表是合法（虽然没用）的目录——调用方按“找不到表”处理。

        var dirStart = (int)baseOffset + 12;
        if (dirStart + numTables * 16 > data.Length)
            return false;

        var result = new TableEntry[numTables];
        for (var i = 0; i < numTables; i++)
        {
            var rec = dirStart + i * 16;
            result[i] = new TableEntry(
                BinaryPrimitives.ReadUInt32BigEndian(data.Slice(rec, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(data.Slice(rec + 8, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(data.Slice(rec + 12, 4)));
        }

        tables = result;
        return true;
    }

    /// <summary>在表目录中定位指定 tag（如 'name'=0x6E616D65、'OS/2'=0x4F532F32）。</summary>
    public static bool TryFindTable(ReadOnlySpan<byte> data, uint tag, out Range range)
    {
        range = default;
        if (!TryReadTableDirectory(data, out var tables))
            return false;

        foreach (var t in tables)
        {
            if (t.Tag != tag)
                continue;
            if (t.Offset > (uint)data.Length || t.Offset + t.Length > (uint)data.Length)
                return false;
            range = Range.StartAt((int)t.Offset);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     读取家族名（name 表 nameID=1）。优先 Windows 平台 (3,1) 的 UTF-16BE 记录，
    ///     回退 Macintosh (1,0) 的 Latin-1 记录。读取失败返回 false（调用方以此判定
    ///     该文件不是可用字体）。
    /// </summary>
    public static bool TryReadFamilyName(ReadOnlySpan<byte> data, out string familyName)
    {
        familyName = string.Empty;
        if (!TryFindTable(data, 0x6E616D65, out var nameRange))
            return false;
        var (nameOffset, nameLen) = nameRange.GetOffsetAndLength(data.Length);
        if (nameLen < 6)
            return false;

        var nameTable = data.Slice(nameOffset, nameLen);
        var count = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(2, 2));
        var stringOffset = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(4, 2));
        if (6 + count * 12 > nameLen)
            return false;

        string? windows = null, mac = null;
        for (var i = 0; i < count && (windows is null || mac is null); i++)
        {
            var rec = nameTable.Slice(6 + i * 12, 12);
            var platform = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(0, 2));
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(2, 2));
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(6, 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(8, 2));
            var offset = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(10, 2));
            if (nameId != 1 || stringOffset + offset + length > nameLen)
                continue;

            var value = nameTable.Slice(stringOffset + offset, length);
            if (platform == 3 && (encoding == 1 || encoding == 10) && windows is null)
                windows = Encoding.BigEndianUnicode.GetString(value);
            else if (platform == 1 && encoding == 0 && mac is null)
                mac = Encoding.Latin1.GetString(value);
        }

        var picked = windows ?? mac;
        if (string.IsNullOrWhiteSpace(picked))
            return false;
        familyName = picked.Trim();
        return true;
    }

    /// <summary>
    ///     读取 OS/2 的 usWeightClass（偏移 4）与 fsSelection 的 italic 位（偏移 62，bit0）。
    ///     OS/2 缺失或过短时回退 weight=400 / 非斜体并返回 true（PostScript 'OTTO' 无 OS/2
    ///     的场景罕见但存在）；仅当表目录都读不出来时返回 false。
    /// </summary>
    public static bool TryReadStyle(ReadOnlySpan<byte> data, out ushort weightClass, out bool italic)
    {
        weightClass = 400;
        italic = false;
        if (!TryFindTable(data, 0x4F532F32, out var os2Range))
            return true;

        var os2 = data[os2Range];
        if (os2.Length >= 6)
        {
            var w = BinaryPrimitives.ReadUInt16BigEndian(os2.Slice(4, 2));
            if (w is >= 100 and <= 1000)
                weightClass = w;
        }

        if (os2.Length >= 64)
            italic = (BinaryPrimitives.ReadUInt16BigEndian(os2.Slice(62, 2)) & 1) != 0;

        return true;
    }

    // ---- cmap 覆盖解析（R4：Skia 式逐字符字体回退的数据面） ---------------------
    //
    // 动机：Avalonia.Skia 的 FontManagerImpl.TryMatchCharacter 走
    // SKFontManager.MatchCharacter（按 cmap 覆盖跨字体挑 face）。Impeller C SDK
    // 没有系统字体枚举/按字符匹配，本后端自扫字体目录后只能靠自己的 cmap 解析
    // 提供同等语义——这里实现最常见的 format 4（BMP 分段）与 format 12
    // （全码位分组）两张子表，外加 format 6（稀疏表）兜底；format 0（单字节）
    // 只可能出现在老 Mac (1,0) 记录上，碰到就换下一张候选子表。

    /// <summary>
    ///     从完整字体字节里解析 cmap 覆盖。候选子表优先级：Windows (3,10) →
    ///     (3,1) → Unicode (0,*) → Macintosh (1,0)；每档内取第一张能解析的。
    ///     无可解析子表返回 false。
    /// </summary>
    public static bool TryReadCmapCoverage(ReadOnlySpan<byte> data, out CmapCoverage? coverage)
    {
        coverage = null;
        if (!TryFindTable(data, 0x636D6170, out var cmapRange)) // 'cmap'
            return false;

        var (offset, length) = cmapRange.GetOffsetAndLength(data.Length);
        return CmapCoverage.TryCreate(data.Slice(offset, length), out coverage);
    }

    /// <summary>
    ///     流式版本：只读文件头 + 表目录 + cmap 表本身（<see cref="TryReadCmapCoverage"/>
    ///     要求整份字体在内存——逐字体回退扫描要摸遍整个字体目录，CJK 字体动辄
    ///     20MB，全量读一遍不可接受；这里用 Seek 只取 KB 级的 cmap）。
    ///     流必须可寻（FileStream 天然可寻）。
    /// </summary>
    public static bool TryReadCmapCoverage(Stream stream, out CmapCoverage? coverage)
    {
        coverage = null;
        if (!stream.CanSeek)
            return false;
        try
        {
            // 头 12 字节：tag/version/numTables；ttcf 再读第一个 face 偏移。
            Span<byte> head = stackalloc byte[16];
            if (ReadExact(stream, head.Slice(0, 12)) < 12)
                return false;
            uint baseOffset = 0;
            var magic = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(0, 4));
            if (magic == 0x74746366) // 'ttcf'
            {
                if (ReadExact(stream, head.Slice(12, 4)) < 4)
                    return false;
                baseOffset = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(12, 4));
                stream.Position = baseOffset;
                if (ReadExact(stream, head.Slice(0, 12)) < 12)
                    return false;
                magic = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(0, 4));
            }

            if (magic is not (0x00010000 or 0x4F54544F or 0x74727565))
                return false;

            var numTables = BinaryPrimitives.ReadUInt16BigEndian(head.Slice(4, 2));
            if (numTables > 1024)
                return false;

            // 表目录里找 'cmap'。
            var dir = new byte[numTables * 16];
            if (ReadExact(stream, dir) < dir.Length)
                return false;
            uint cmapOffset = 0, cmapLength = 0;
            for (var i = 0; i < numTables; i++)
            {
                if (BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(i * 16, 4)) == 0x636D6170)
                {
                    cmapOffset = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(i * 16 + 8, 4));
                    cmapLength = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(i * 16 + 12, 4));
                    break;
                }
            }

            if (cmapOffset == 0 || cmapLength == 0 || cmapLength > 8 * 1024 * 1024)
                return false;

            stream.Position = baseOffset + cmapOffset;
            var cmap = new byte[cmapLength];
            if (ReadExact(stream, cmap) < cmap.Length)
                return false;

            return CmapCoverage.TryCreate(cmap, out coverage);
        }
        catch (Exception)
        {
            return false; // IO 异常/损坏文件——按“无覆盖”处理，扫描继续。
        }
    }

    private static int ReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer.Slice(total));
            if (read <= 0)
                break;
            total += read;
        }

        return total;
    }

    /// <summary>
    ///     一张（或 0 张）已解析 cmap 子表的码位覆盖查询：format 4 / 12 / 6。
    ///     <see cref="TryGetGlyph"/> 与 OpenType 语义一致——未覆盖返回 glyph 0。
    /// </summary>
    public sealed class CmapCoverage
    {
        // format 4 分段（endCode/startCode/idDelta/idRangeOffset 已解析成段的
        // start/end/delta/startGlyphArray 三元组；idRangeOffset≠0 的段展开成逐码位例外）。
        private readonly (int Start, int End, int Delta)[]? _segments;
        private readonly Dictionary<int, ushort>? _exceptions;

        // format 12 分组（start/end/glyph 递增，二分查）。
        private readonly (uint Start, uint End, uint Glyph)[]? _groups;

        private CmapCoverage(
            (int Start, int End, int Delta)[]? segments,
            Dictionary<int, ushort>? exceptions,
            (uint Start, uint End, uint Glyph)[]? groups)
        {
            _segments = segments;
            _exceptions = exceptions;
            _groups = groups;
        }

        public bool Covers(int codepoint) => TryGetGlyph(codepoint, out var glyph) && glyph != 0;

        public bool TryGetGlyph(int codepoint, out ushort glyph)
        {
            glyph = 0;
            if (codepoint < 0 || codepoint > 0x10FFFF)
                return false;

            if (_groups is not null)
                return TryGetGlyphFormat12((uint)codepoint, out glyph);

            if (_exceptions is not null && _exceptions.TryGetValue(codepoint, out var ex))
            {
                glyph = ex;
                return true;
            }

            if (_segments is null)
                return false;

            var cp = (uint)codepoint;
            foreach (var (start, end, delta) in _segments)
            {
                if (cp < (uint)start)
                    break; // 段按 start 升序，越过即不存在。
                if (cp > (uint)end)
                    continue;
                glyph = (ushort)((cp + (uint)delta) & 0xFFFF);
                return true;
            }

            return false;
        }

        private bool TryGetGlyphFormat12(uint cp, out ushort glyph)
        {
            glyph = 0;
            var groups = _groups!;
            var lo = 0;
            var hi = groups.Length - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var g = groups[mid];
                if (cp < g.Start)
                    hi = mid - 1;
                else if (cp > g.End)
                    lo = mid + 1;
                else
                {
                    // 截到 ushort：Avalonia 的字形 id 面是 16 位（CharacterToGlyphMap 同款）。
                    glyph = (ushort)(g.Glyph + (cp - g.Start));
                    return true;
                }
            }

            return false;
        }

        internal static bool TryCreate(ReadOnlySpan<byte> cmap, out CmapCoverage? coverage)
        {
            coverage = null;
            if (cmap.Length < 4)
                return false;
            var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
            if (count == 0 || 4 + count * 8 > cmap.Length)
                return false;

            // 候选平台/编码按优先级排序后逐个尝试（见 TryReadCmapCoverage 注释）。
            const int maxTries = 64;
            var tried = 0;
            foreach (var (platform, encoding) in CandidateRecords())
            {
                if (tried++ > maxTries)
                    break;
                for (var i = 0; i < count; i++)
                {
                    var rec = cmap.Slice(4 + i * 8, 8);
                    if (BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(0, 2)) != platform
                        || BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(2, 2)) != encoding)
                        continue;

                    var subOffset = BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(4, 4));
                    if (subOffset + 2 > (uint)cmap.Length)
                        continue;
                    var format = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice((int)subOffset, 2));
                    switch (format)
                    {
                        case 4 when TryParseFormat4(cmap.Slice((int)subOffset), out coverage):
                            return true;
                        case 12 when TryParseFormat12(cmap.Slice((int)subOffset), out coverage):
                            return true;
                        case 6 when TryParseFormat6(cmap.Slice((int)subOffset), out coverage):
                            return true;
                    }
                }
            }

            return false;
        }

        private static IEnumerable<(ushort Platform, ushort Encoding)> CandidateRecords()
        {
            yield return (3, 10); // Windows UCS-4（format 12）——全码位。
            yield return (3, 1);  // Windows BMP（format 4）。
            yield return (0, 4);
            yield return (0, 6);
            yield return (0, 3);
            yield return (0, 2);
            yield return (0, 1);
            yield return (0, 0);
            yield return (1, 0); // Mac Roman（format 0/6）——最后手段。
        }

        private static bool TryParseFormat4(ReadOnlySpan<byte> sub, out CmapCoverage? coverage)
        {
            coverage = null;
            if (sub.Length < 14)
                return false;
            var segCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2)) / 2;
            if (segCount == 0 || 16 + segCount * 8 > sub.Length)
                return false;

            var endCodes = (int)14;
            var startCodes = endCodes + segCount * 2 + 2; // 跳过 reservedPad。
            var idDeltas = startCodes + segCount * 2;
            var idRangeOffsets = idDeltas + segCount * 2;

            var segments = new List<(int, int, int)>(segCount);
            Dictionary<int, ushort>? exceptions = null;
            for (var i = 0; i < segCount; i++)
            {
                var end = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(endCodes + i * 2, 2));
                var start = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(startCodes + i * 2, 2));
                var delta = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(idDeltas + i * 2, 2));
                var rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(idRangeOffsets + i * 2, 2));
                if (start == 0xFFFF && end == 0xFFFF)
                    break; // 哨兵段，真实段到此为止。

                if (rangeOffset == 0)
                {
                    segments.Add((start, end, delta));
                    continue;
                }

                // idRangeOffset≠0 的段：glyphIdArray 基址 = 本段 rangeOffset 槽位 +
                // rangeOffset 字节数；逐码位取 16 位字形 id，非零再补 delta（掩 16 位）。
                exceptions ??= new Dictionary<int, ushort>();
                for (var cp = start; cp <= end; cp++)
                {
                    var glyphSlot = idRangeOffsets + i * 2 + rangeOffset + (cp - start) * 2;
                    if (glyphSlot + 2 > sub.Length)
                        break;
                    var g = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(glyphSlot, 2));
                    if (g != 0)
                        g = (ushort)((g + delta) & 0xFFFF);
                    exceptions[cp] = g;
                }
            }

            if (segments.Count == 0 && exceptions is not { Count: > 0 })
                return false;

            coverage = new CmapCoverage(segments.ToArray(), exceptions, groups: null);
            return true;
        }

        private static bool TryParseFormat12(ReadOnlySpan<byte> sub, out CmapCoverage? coverage)
        {
            coverage = null;
            if (sub.Length < 16)
                return false;
            var nGroups = BinaryPrimitives.ReadInt32BigEndian(sub.Slice(12, 4));
            if (nGroups <= 0 || 16 + nGroups * 12 > sub.Length)
                return false;

            var groups = new (uint Start, uint End, uint Glyph)[nGroups];
            for (var i = 0; i < nGroups; i++)
            {
                var rec = sub.Slice(16 + i * 12, 12);
                groups[i] = (
                    BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(0, 4)),
                    BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(4, 4)),
                    BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(8, 4)));
            }

            coverage = new CmapCoverage(segments: null, exceptions: null, groups: groups);
            return true;
        }

        private static bool TryParseFormat6(ReadOnlySpan<byte> sub, out CmapCoverage? coverage)
        {
            coverage = null;
            if (sub.Length < 10)
                return false;
            var firstCode = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
            var entryCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
            if (entryCount == 0 || 10 + entryCount * 2 > sub.Length)
                return false;

            var exceptions = new Dictionary<int, ushort>(entryCount);
            for (var i = 0; i < entryCount; i++)
                exceptions[firstCode + i] =
                    BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10 + i * 2, 2));

            coverage = new CmapCoverage(segments: null, exceptions: exceptions, groups: null);
            return true;
        }
    }
}
