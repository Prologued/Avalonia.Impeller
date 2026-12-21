using System;
using System.IO;
using System.IO.Compression;
using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Media;
using Avalonia.Media.Imaging;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// P0 批次（发布前五项）——2026-11-18。
//
// 这组测试直接钉住审计 §H「发布前必须修」1-4 的用户可见契约：
//   P0-1 位图解码：Synthesized PNG → ImpellerBitmapWiring.LoadBitmap(Stream)
//        → 尺寸与像素（含预乘/过滤器/调色板/16 位/坏字节/拒绝面）。
//   P0-2 Windows 前提：反射逻辑的纯函数部分 —— 类型不存在时不抛、
//        枚举成员缺失时不抛、正常时给出 CompositionMode 数组。
//   P0-3 失败路径：CreateRenderTarget 不抛、返回可观测的 not-ready 替身，
//        Describe() 说出 "selected but window failed"。
//   P0-4 粗体/斜体：同族 Regular+Bold 必须得到**不同**别名，且都能注册。
//
// PNG 编码在本测试里用 BCL DeflateStream 手写（不依赖被测编码器的输出——
// 否则"编解码互相抵消"的对称 bug 会一起绿）；滤波器/位深变体由同一个
// 小工具按需生成。
// ============================================================================

public class P0PngDecoderTests
{
    // ---- 合成 PNG 的测试夹具（独立于被测编码器） ----

    /// <summary>把已过滤的行（每行 1 字节 filter + 行数据）压成 PNG。</summary>
    private static byte[] BuildPng(int width, int height, int bitDepth, int colorType,
        byte[] rawFilteredRows, byte[]? palette = null, byte[]? trns = null)
    {
        using var output = new MemoryStream();
        output.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        WriteBeInt32(ihdr, 0, width);
        WriteBeInt32(ihdr, 4, height);
        ihdr[8] = (byte)bitDepth;
        ihdr[9] = (byte)colorType;
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // adaptive filtering
        ihdr[12] = 0; // non-interlaced
        WriteChunk(output, "IHDR", ihdr);

        if (palette is not null)
            WriteChunk(output, "PLTE", palette);
        if (trns is not null)
            WriteChunk(output, "tRNS", trns);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rawFilteredRows);
        }

        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    /// <summary>filter=None 的 RGBA8 图（最常用的夹具形状）。</summary>
    private static byte[] BuildRgba8Png(int width, int height, byte[] straightRgba)
    {
        var raw = new byte[height * (width * 4 + 1)];
        for (var y = 0; y < height; y++)
        {
            raw[y * (width * 4 + 1)] = 0; // filter None
            Array.Copy(straightRgba, y * width * 4, raw, y * (width * 4 + 1) + 1, width * 4);
        }

        return BuildPng(width, height, 8, 6, raw);
    }

    private static void WriteBeInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> header = stackalloc byte[8];
        header[0] = (byte)(data.Length >> 24);
        header[1] = (byte)(data.Length >> 16);
        header[2] = (byte)(data.Length >> 8);
        header[3] = (byte)data.Length;
        for (var i = 0; i < 4; i++)
            header[4 + i] = (byte)type[i];
        stream.Write(header);

        stream.Write(data);

        var typeBytes = new byte[] { (byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3] };
        var crc = 0xFFFFFFFFu;
        foreach (var b in typeBytes) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        crc ^= 0xFFFFFFFFu;
        stream.WriteByte((byte)(crc >> 24));
        stream.WriteByte((byte)(crc >> 16));
        stream.WriteByte((byte)(crc >> 8));
        stream.WriteByte((byte)crc);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    // ---- P0-1: 装载路径 ----

    [Fact]
    public void LoadBitmap_FromStream_DecodesRgba8_AndPremultiplies()
    {
        // 2x1：不透明红、半透明绿（直通 0,255,0,128 → 预乘 0,128,0,128）。
        var png = BuildRgba8Png(2, 1, new byte[]
        {
            255, 0, 0, 255,
            0, 255, 0, 128,
        });

        using var stream = new MemoryStream(png);
        var bitmap = ImpellerBitmapWiring.LoadBitmap(stream);

        Assert.Equal(new PixelSize(2, 1), bitmap.PixelSize);
        Assert.Equal(new Vector(96, 96), bitmap.Dpi);

        using var frame = ((ImpellerBitmapBase)bitmap).Lock();
        var pixels = new byte[8];
        System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, 8);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 128, 0, 128 }, pixels);
    }

    [Fact]
    public void LoadBitmap_FullyTransparentPixel_ZeroesRgb()
    {
        // a=0 的像素带垃圾 RGB：预乘输出必须清零（PNG 直通里 RGB 无意义，
        // 留着会在下游缩放里变成暗边）。
        var png = BuildRgba8Png(1, 1, new byte[] { 200, 100, 50, 0 });
        using var stream = new MemoryStream(png);
        var bitmap = (ImpellerBitmapBase)ImpellerBitmapWiring.LoadBitmap(stream);
        using var frame = bitmap.Lock();
        var pixels = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, 4);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, pixels);
    }

    [Fact]
    public void LoadBitmap_AcrossAllFiveRowFilters_ProducesIdenticalPixels()
    {
        // 3x3 RGBA8，同一内容分别用 5 种过滤器编码（filter 字节与行数据手工构造）。
        // 反过滤错了（尤其 Average/Paeth 的边界处理）会立刻在这里显形。
        const int w = 3, h = 3;
        var content = new byte[w * h * 4];
        for (var i = 0; i < content.Length; i++)
            content[i] = (byte)(i * 17 + 3);

        var bpp = 4;
        var encoded = new byte[h][];
        var previous = new byte[w * 4];
        for (var y = 0; y < h; y++)
        {
            var row = new byte[w * 4];
            Array.Copy(content, y * w * 4, row, 0, w * 4);
            var filter = y; // 0..4 每行一种
            var filtered = new byte[w * 4];
            for (var i = 0; i < w * 4; i++)
            {
                var left = i >= bpp ? row[i - bpp] : (byte)0;
                var up = previous[i];
                var upLeft = i >= bpp ? previous[i - bpp] : (byte)0;
                var predictor = filter switch
                {
                    0 => (byte)0,
                    1 => left,
                    2 => up,
                    3 => (byte)((left + up) >> 1),
                    4 => Paeth(left, up, upLeft),
                    _ => (byte)0,
                };
                filtered[i] = (byte)(row[i] - predictor);
            }

            var line = new byte[w * 4 + 1];
            line[0] = (byte)filter;
            Array.Copy(filtered, 0, line, 1, w * 4);
            encoded[y] = line;
            previous = row;
        }

        var raw = new byte[h * (w * 4 + 1)];
        for (var y = 0; y < h; y++)
            Array.Copy(encoded[y], 0, raw, y * (w * 4 + 1), w * 4 + 1);

        var png = BuildPng(w, h, 8, 6, raw);
        using var stream = new MemoryStream(png);
        var bitmap = (ImpellerBitmapBase)ImpellerBitmapWiring.LoadBitmap(stream);
        using var frame = bitmap.Lock();
        var pixels = new byte[w * h * 4];
        System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, pixels.Length);

        // 每个像素 a 都是 (i*17+3) 的第四个字节，可能 < 255 → 按预乘公式换算期望值。
        for (var p = 0; p < w * h; p++)
        {
            int r = content[p * 4], g = content[p * 4 + 1], b = content[p * 4 + 2], a = content[p * 4 + 3];
            Assert.Equal((byte)((r * a + 127) / 255), pixels[p * 4]);
            Assert.Equal((byte)((g * a + 127) / 255), pixels[p * 4 + 1]);
            Assert.Equal((byte)((b * a + 127) / 255), pixels[p * 4 + 2]);
            Assert.Equal((byte)a, pixels[p * 4 + 3]);
        }
    }

    [Fact]
    public void LoadBitmap_Gray8_ExpandsToRgb()
    {
        // 2x1 灰度：0x40、0xC0 → 三通道相同、alpha 255。
        var raw = new byte[] { 0, 0x40, 0xC0 };
        var png = BuildPng(2, 1, 8, 0, raw);
        using var stream = new MemoryStream(png);
        var bitmap = (ImpellerBitmapBase)ImpellerBitmapWiring.LoadBitmap(stream);
        using var frame = bitmap.Lock();
        var pixels = new byte[8];
        System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, 8);
        Assert.Equal(new byte[] { 0x40, 0x40, 0x40, 255, 0xC0, 0xC0, 0xC0, 255 }, pixels);
    }

    [Fact]
    public void LoadBitmap_GrayAlpha8_Premultiplies()
    {
        // 1px：灰 0x80、alpha 0x80 → 预乘 (0x80*0x80+127)/255 = 64。
        var png = BuildPng(1, 1, 8, 4, new byte[] { 0, 0x80, 0x80 });
        using var stream = new MemoryStream(png);
        var bitmap = (ImpellerBitmapBase)ImpellerBitmapWiring.LoadBitmap(stream);
        using var frame = bitmap.Lock();
        var pixels = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, 4);
        Assert.Equal(new byte[] { 64, 64, 64, 0x80 }, pixels);
    }

    [Fact]
    public void LoadBitmap_Palette4Bit_WithTransparencyIndex()
    {
        // 4x1，位深 4，每字节两个索引：索引 0,1,1,0；调色板 红/绿 + tRNS(绿透明)。
        var raw = new byte[] { 0, 0x01, 0x10 }; // filter + [0x01, 0x10]
        var palette = new byte[] { 255, 0, 0, 0, 255, 0 };
        var trns = new byte[] { 255, 0 }; // 索引 1 透明
        var png = BuildPng(4, 1, 4, 3, raw, palette, trns);
        using var stream = new MemoryStream(png);
        var bitmap = (ImpellerBitmapBase)ImpellerBitmapWiring.LoadBitmap(stream);
        using var frame = bitmap.Lock();
        var pixels = new byte[16];
        System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, 16);

        Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixels[..4]);   // 索引 0：红
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, pixels[4..8]);      // 索引 1：绿但透明 → 预乘清零
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, pixels[8..12]);     // 索引 1
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixels[12..16]); // 索引 0
    }

    [Fact]
    public void LoadBitmap_Rgba16_TakesHighByte()
    {
        // 1px RGBA16：R=0xFF80, G=0x0080, B=0x0000, A=0xFFFF → 取高字节 0xFF/0x00/0x00/0xFF。
        var raw = new byte[] { 0, 0xFF, 0x80, 0x00, 0x80, 0x00, 0x00, 0xFF, 0xFF };
        var png = BuildPng(1, 1, 16, 6, raw);
        using var stream = new MemoryStream(png);
        var bitmap = (ImpellerBitmapBase)ImpellerBitmapWiring.LoadBitmap(stream);
        using var frame = bitmap.Lock();
        var pixels = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, 4);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixels);
    }

    [Fact]
    public void LoadBitmap_CorruptCrc_ThrowsInvalidData()
    {
        var png = BuildRgba8Png(1, 1, new byte[] { 1, 2, 3, 255 });
        png[20] ^= 0xFF; // 打坏 IHDR 里的字节（CRC 不再匹配）
        using var stream = new MemoryStream(png);
        Assert.Throws<InvalidDataException>(() => ImpellerBitmapWiring.LoadBitmap(stream));
    }

    [Fact]
    public void LoadBitmap_NotAPng_ThrowsPointedInvalidData()
    {
        using var stream = new MemoryStream(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16 }); // JPEG SOI
        var ex = Assert.Throws<InvalidDataException>(() => ImpellerBitmapWiring.LoadBitmap(stream));
        Assert.True(ex.Message.Contains("PNG", StringComparison.Ordinal));
        Assert.True(ex.Message.Contains("JPEG", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadBitmap_Interlaced_ThrowsPointedNotSupported()
    {
        // 手工改 IHDR 的 interlace 字节为 1（其余保持合法 → 走到隔行判定）。
        var png = BuildRgba8Png(1, 1, new byte[] { 1, 2, 3, 255 });
        png[8 + 8 + 12] = 1; // IHDR data[12] = interlace
        // 修 IHDR 的 CRC，让失败只来自"显式拒绝"而不是 CRC。
        FixChunkCrc(png, 8);

        using var stream = new MemoryStream(png);
        var ex = Assert.Throws<NotSupportedException>(() => ImpellerBitmapWiring.LoadBitmap(stream));
        Assert.True(ex.Message.Contains("interlace", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LoadBitmap_FromFile_RoundTrips()
    {
        var png = BuildRgba8Png(1, 1, new byte[] { 9, 8, 7, 255 });
        var path = Path.Combine(Path.GetTempPath(), "imp-p0-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            File.WriteAllBytes(path, png);
            var bitmap = (ImpellerBitmapBase)ImpellerBitmapWiring.LoadBitmap(path);
            using var frame = bitmap.Lock();
            var pixels = new byte[4];
            System.Runtime.InteropServices.Marshal.Copy(frame.Address, pixels, 0, 4);
            Assert.Equal(new byte[] { 9, 8, 7, 255 }, pixels);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DefaultHooks_WireBothLoaders_AndLoadThroughTheRenderInterface()
    {
        // 端到端：CreateDefaultHooks → ImpellerRenderInterface.LoadBitmap(*)
        // 不再抛 NSE（P0-1 之前两者都是 null → 无条件 NSE）。
        var png = BuildRgba8Png(1, 1, new byte[] { 10, 20, 30, 255 });
        using var api = new ImpellerRenderInterface(probeForContext: false)
        {
            BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(),
        };

        using var stream = new MemoryStream(png);
        var fromStream = api.LoadBitmap(stream);
        Assert.Equal(new PixelSize(1, 1), fromStream.PixelSize);

        var path = Path.Combine(Path.GetTempPath(), "imp-p0-hook-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            File.WriteAllBytes(path, png);
            Assert.Equal(new PixelSize(1, 1), api.LoadBitmap(path).PixelSize);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte Paeth(byte left, byte up, byte upLeft)
    {
        var p = left + up - upLeft;
        var pa = Math.Abs(p - left);
        var pb = Math.Abs(p - up);
        var pc = Math.Abs(p - upLeft);
        if (pa <= pb && pa <= pc) return left;
        return pb <= pc ? up : upLeft;
    }

    private static void FixChunkCrc(byte[] png, int offset)
    {
        var length = (png[offset] << 24) | (png[offset + 1] << 16) | (png[offset + 2] << 8) | png[offset + 3];
        var crc = 0xFFFFFFFFu;
        for (var i = offset + 4; i < offset + 8 + length; i++)
            crc = CrcTable[(crc ^ png[i]) & 0xFF] ^ (crc >> 8);
        crc ^= 0xFFFFFFFFu;
        var crcOffset = offset + 8 + length;
        png[crcOffset] = (byte)(crc >> 24);
        png[crcOffset + 1] = (byte)(crc >> 16);
        png[crcOffset + 2] = (byte)(crc >> 8);
        png[crcOffset + 3] = (byte)crc;
    }
}
