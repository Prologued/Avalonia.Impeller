using System.IO.Compression;
using Avalonia.Impeller.Media;
using Avalonia.Platform;
using Xunit;
using AlphaFormat = Avalonia.Platform.AlphaFormat;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// PixelConverters 字节级全覆盖（Lane I2）。期望值全部手算自实现注释里钉死的
/// 舍入公式（预乘 (v*a+127)/255；565 展开 (v*255+15)/31、(v*255+31)/63）——
/// 测试与实现共享公式之外还有字节序事实（Bgra→Rgba 换位等）兜底。
/// </summary>
public class PixelConvertersTests
{
    [Fact]
    public void Bgra8888_Premul_IsByteSwapped()
    {
        // 内存序 B,G,R,A = {10,20,30,128} → RGBA {30,20,10,128}
        var src = new byte[] { 10, 20, 30, 128 };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 1, PixelFormats.Bgra8888, AlphaFormat.Premul);
        Assert.Equal(new byte[] { 30, 20, 10, 128 }, dst);
    }

    [Fact]
    public void Rgba8888_Premul_IsPassThrough()
    {
        var src = new byte[] { 1, 2, 3, 4 };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 1, PixelFormats.Rgba8888, AlphaFormat.Premul);
        Assert.Equal(src, dst);
        Assert.True(PixelConverters.IsPassThrough(PixelFormats.Rgba8888, AlphaFormat.Premul));
    }

    [Fact]
    public void Rgba8888_Unpremul_PremultipliesWithDocumentedRounding()
    {
        // (200*128+127)/255=100, (100*128+127)/255=50, (50*128+127)/255=25
        var src = new byte[] { 200, 100, 50, 128 };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 1, PixelFormats.Rgba8888, AlphaFormat.Unpremul);
        Assert.Equal(new byte[] { 100, 50, 25, 128 }, dst);
    }

    [Fact]
    public void Unpremul_ZeroAlpha_YieldsZeroRgb()
    {
        var src = new byte[] { 200, 100, 50, 0 };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 1, PixelFormats.Rgba8888, AlphaFormat.Unpremul);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, dst);
    }

    [Fact]
    public void Opaque_ForcesAlpha255_RegardlessOfAlphaByte()
    {
        var src = new byte[] { 10, 20, 30, 0 };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 1, PixelFormats.Bgra8888, AlphaFormat.Opaque);
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, dst);
    }

    [Fact]
    public void Rgb32_IsRgbxMemoryOrder_AlphaByteIgnored()
    {
        // Avalonia.Rgb32 = Skia Rgb888x：内存序 R,G,B,X
        var src = new byte[] { 1, 2, 3, 99, 4, 5, 6, 200 };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 8, 2, 1, PixelFormats.Rgb32, AlphaFormat.Unpremul);
        Assert.Equal(new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }, dst);
    }

    [Fact]
    public void Bgr32_IgnoresAlphaByte()
    {
        var src = new byte[] { 10, 20, 30, 42 };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 1, PixelFormats.Bgr32, AlphaFormat.Premul);
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, dst);
    }

    [Theory]
    [InlineData(new byte[] { 0x00, 0xF8 }, new byte[] { 255, 0, 0, 255 })]     // 565 0xF800 纯红
    [InlineData(new byte[] { 0xE0, 0x07 }, new byte[] { 0, 255, 0, 255 })]     // 565 0x07E0 纯绿
    [InlineData(new byte[] { 0x1F, 0x00 }, new byte[] { 0, 0, 255, 255 })]     // 565 0x001F 纯蓝
    public void Rgb565_ExpandsLittleEndianChannels(byte[] src, byte[] expected)
    {
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 2, 1, 1, PixelFormats.Rgb565, AlphaFormat.Premul);
        Assert.Equal(expected, dst);
    }

    [Fact]
    public void Rgb565_MixedValue_UsesDocumentedRounding()
    {
        // v=0xAB45 = 1010 1011 0100 0101：r5=10101=21、g6=011010=26、b5=00101=5。
        // (21*255+15)/31=173，(26*255+31)/63=105，(5*255+15)/31=41。
        var src = new byte[] { 0x45, 0xAB };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 2, 1, 1, PixelFormats.Rgb565, AlphaFormat.Premul);
        Assert.Equal(new byte[] { 173, 105, 41, 255 }, dst);
    }

    [Fact]
    public void Rgb24_And_Bgr24_ThreeByteRows()
    {
        var rgb = PixelConverters.ToRgba8888Premultiplied(new byte[] { 1, 2, 3 }, 3, 1, 1, PixelFormats.Rgb24, AlphaFormat.Premul);
        Assert.Equal(new byte[] { 1, 2, 3, 255 }, rgb);
        var bgr = PixelConverters.ToRgba8888Premultiplied(new byte[] { 1, 2, 3 }, 3, 1, 1, PixelFormats.Bgr24, AlphaFormat.Premul);
        Assert.Equal(new byte[] { 3, 2, 1, 255 }, bgr);
    }

    [Fact]
    public void Stride_PadsRows_AndOutputIsTightlyPacked()
    {
        // 2x2 Bgr24：行 6 字节，stride 8（每行垫 2 字节垃圾）。
        var src = new byte[]
        {
            1, 2, 3, 4, 5, 6, 0xAA, 0xBB, // row0 + padding
            7, 8, 9, 10, 11, 12, 0xCC, 0xDD, // row1 + padding
        };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 8, 2, 2, PixelFormats.Bgr24, AlphaFormat.Premul);
        Assert.Equal(2 * 2 * 4, dst.Length);
        Assert.Equal(new byte[] { 3, 2, 1, 255, 6, 5, 4, 255, 9, 8, 7, 255, 12, 11, 10, 255 }, dst);
    }

    [Fact]
    public void MultiRow_Bgra8888_KeepsPerPixelByteOrder()
    {
        var src = new byte[]
        {
            10, 20, 30, 40,
            50, 60, 70, 80,
        };
        var dst = PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 2, PixelFormats.Bgra8888, AlphaFormat.Premul);
        Assert.Equal(new byte[] { 30, 20, 10, 40, 70, 60, 50, 80 }, dst);
    }

    [Fact]
    public void ZeroHeight_ProducesEmptyOutput()
    {
        var dst = PixelConverters.ToRgba8888Premultiplied(Array.Empty<byte>(), 4, 1, 0, PixelFormats.Rgba8888, AlphaFormat.Premul);
        Assert.Empty(dst);
    }

    [Fact]
    public void UnsupportedFormat_Throws()
    {
        Assert.Throws<NotSupportedException>(() =>
            PixelConverters.ToRgba8888Premultiplied(new byte[2], 2, 1, 1, PixelFormats.Gray8, AlphaFormat.Premul));
        Assert.Throws<NotSupportedException>(() => PixelConverters.GetBytesPerPixel(PixelFormats.Rgba64));
    }

    [Theory]
    [InlineData(true, nameof(PixelFormats.Rgba8888))]
    [InlineData(true, nameof(PixelFormats.Bgra8888))]
    [InlineData(true, nameof(PixelFormats.Rgb32))]
    [InlineData(true, nameof(PixelFormats.Rgb565))]
    [InlineData(true, nameof(PixelFormats.Bgr24))]
    [InlineData(true, nameof(PixelFormats.Rgb24))]
    [InlineData(true, nameof(PixelFormats.Bgr32))]
    [InlineData(false, nameof(PixelFormats.Gray8))]
    [InlineData(false, nameof(PixelFormats.Rgba64))]
    [InlineData(false, nameof(PixelFormats.Bgr565))]
    [InlineData(false, nameof(PixelFormats.Bgr555))]
    public void IsSupported_MatchesSkiaParityPlus24bpp(bool expected, string formatName)
    {
        var format = (PixelFormat)typeof(PixelFormats).GetProperty(formatName)!.GetValue(null)!;
        Assert.Equal(expected, PixelConverters.IsSupported(format));
    }

    [Fact]
    public void TooSmallStride_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            PixelConverters.ToRgba8888Premultiplied(new byte[8], 2, 2, 1, PixelFormats.Rgba8888, AlphaFormat.Premul));
    }

    [Fact]
    public void SourceShorterThanStrideTimesHeight_Throws()
    {
        // h=2、stride=12、w=1：末行只需 4 字节，总需 12+4=16 > 4 → 必须抛。
        Assert.Throws<ArgumentException>(() =>
            PixelConverters.ToRgba8888Premultiplied(new byte[4], 12, 1, 2, PixelFormats.Rgba8888, AlphaFormat.Premul));
    }

    [Fact]
    public void DestinationLengthMismatch_Throws()
    {
        var src = new byte[4];
        Assert.Throws<ArgumentException>(() =>
            PixelConverters.ToRgba8888Premultiplied(src, 4, 1, 1, PixelFormats.Rgba8888, AlphaFormat.Premul, new byte[3]));
    }

    [Fact]
    public void NegativeDimensions_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PixelConverters.ToRgba8888Premultiplied(Array.Empty<byte>(), 0, -1, 1, PixelFormats.Rgba8888, AlphaFormat.Premul));
    }
}

/// <summary>
/// ImpellerPngEncoder 往返验证：测试端自带一个**独立**的最小 PNG 解析器
/// （签名/IHDR 字段/chunk 遍历/CRC 复核 + DeflateStream 解压 + filter=None 反滤波），
/// 与实现不共享代码路径；预乘→直通的手算期望值钉死舍入公式。
/// </summary>
public class ImpellerPngEncoderTests
{
    [Fact]
    public void EncodeRoundTrips_PixelsThroughIndependentDecoder()
    {
        // 2x2 预乘像素（含半透明像素触发 unpremul 路径）。
        var premul = new byte[]
        {
            255, 0, 0, 255,
            128, 64, 32, 128, // straight = (255,128,64,128)
            0, 0, 0, 0,
            10, 20, 30, 255,
        };
        using var output = new MemoryStream();
        ImpellerPngEncoder.Encode(output, premul, 2, 2);
        var png = output.ToArray();

        var (header, chunks) = ParsePng(png);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header);

        var ihdr = chunks.First(c => c.Type == "IHDR");
        Assert.Equal(2, ReadBigEndianInt32(ihdr.Data, 0));
        Assert.Equal(2, ReadBigEndianInt32(ihdr.Data, 4));
        Assert.Equal(8, ihdr.Data[8]);   // bit depth
        Assert.Equal(6, ihdr.Data[9]);   // color type RGBA
        Assert.Equal(0, ihdr.Data[10]);  // deflate
        Assert.Equal(0, ihdr.Data[11]);  // filter
        Assert.Equal(0, ihdr.Data[12]);  // no interlace

        var decoded = DecodeIdatPixels(chunks, 2, 2);
        Assert.Equal(
            new byte[]
            {
                255, 0, 0, 255,
                255, 128, 64, 128, // unpremul 手算：(128*255+64)/128=255, (64*255+64)/128=128, (32*255+64)/128=64
                0, 0, 0, 0,
                10, 20, 30, 255,
            },
            decoded);
    }

    [Fact]
    public void Encode_RejectsNonPositiveSize()
    {
        Assert.Throws<NotSupportedException>(() => ImpellerPngEncoder.Encode(new MemoryStream(), new byte[4], 0, 1));
        Assert.Throws<NotSupportedException>(() => ImpellerPngEncoder.Encode(new MemoryStream(), new byte[4], 1, 0));
    }

    [Fact]
    public void Encode_RejectsWrongPixelLength()
    {
        Assert.Throws<ArgumentException>(() => ImpellerPngEncoder.Encode(new MemoryStream(), new byte[3], 1, 1));
    }

    private static (byte[] Header, List<(string Type, byte[] Data)> Chunks) ParsePng(byte[] png)
    {
        var header = png[..8];
        var chunks = new List<(string, byte[])>();
        var offset = 8;
        while (offset < png.Length)
        {
            var length = ReadBigEndianInt32(png, offset);
            var type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png[(offset + 8)..(offset + 8 + length)];
            var storedCrc = (uint)ReadBigEndianInt32(png, offset + 8 + length);
            Assert.Equal(Crc32(type, data), storedCrc); // 每块 CRC 独立复核
            chunks.Add((type, data));
            offset += 12 + length;
            if (type == "IEND")
            {
                break;
            }
        }

        return (header, chunks);
    }

    private static byte[] DecodeIdatPixels(List<(string Type, byte[] Data)> chunks, int width, int height)
    {
        var idat = chunks.Where(c => c.Type == "IDAT").SelectMany(c => c.Data).ToArray();
        using var zlib = new MemoryStream(idat);
        zlib.ReadByte(); // CMF
        zlib.ReadByte(); // FLG
        using var deflate = new DeflateStream(zlib, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        deflate.CopyTo(raw);
        var rows = raw.ToArray();
        Assert.Equal(height * (width * 4 + 1), rows.Length);

        var result = new byte[height * width * 4];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(0, rows[y * (width * 4 + 1)]); // filter = None
            Array.Copy(rows, y * (width * 4 + 1) + 1, result, y * width * 4, width * 4);
        }

        // Adler-32 独立复核。
        var adlerOffset = idat.Length - 4;
        var stored = ((uint)idat[adlerOffset] << 24) | ((uint)idat[adlerOffset + 1] << 16) | ((uint)idat[adlerOffset + 2] << 8) | idat[adlerOffset + 3];
        Assert.Equal(Adler32(rows), stored);
        return result;
    }

    private static int ReadBigEndianInt32(byte[] data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static uint Adler32(byte[] data)
    {
        const uint mod = 65521;
        uint a = 1, b = 0;
        foreach (var t in data)
        {
            a = (a + t) % mod;
            b = (b + a) % mod;
        }

        return (b << 16) | a;
    }

    private static uint Crc32(string type, byte[] data)
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        var crc = 0xFFFFFFFFu;
        foreach (var t in System.Text.Encoding.ASCII.GetBytes(type).Concat(data))
        {
            crc = table[(crc ^ t) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }
}

/// <summary>PixelResampler 双线性/最近邻重采样（Lane I2）。</summary>
public class PixelResamplerTests
{
    [Fact]
    public void SameSize_Bilinear_IsIdentity()
    {
        var pixels = new byte[] { 10, 20, 30, 40, 50, 60, 70, 80 };
        var result = PixelResampler.Resample(pixels, 2, 1, 2, 1, nearestNeighbor: false);
        Assert.Equal(pixels, result);
    }

    [Fact]
    public void Upscale1x1To2x2_ReplicatesPixel()
    {
        var result = PixelResampler.Resample(new byte[] { 9, 8, 7, 6 }, 1, 1, 2, 2, nearestNeighbor: false);
        Assert.Equal(new byte[] { 9, 8, 7, 6, 9, 8, 7, 6, 9, 8, 7, 6, 9, 8, 7, 6 }, result);
    }

    [Fact]
    public void Bilinear2x1To1x1_AveragesNeighbors()
    {
        // srcX = (0.5)*2 - 0.5 = 0.5 → 两像素均值（Math.Round 银行家舍入：
        // (10+50)/2=30、(20+60)/2=40、(30+70)/2=50、(40+80)/2=60）。
        var result = PixelResampler.Resample(new byte[] { 10, 20, 30, 40, 50, 60, 70, 80 }, 2, 1, 1, 1, nearestNeighbor: false);
        Assert.Equal(new byte[] { 30, 40, 50, 60 }, result);
    }

    [Fact]
    public void Nearest2x1To1x1_PicksFirstPixel()
    {
        var result = PixelResampler.Resample(new byte[] { 10, 20, 30, 40, 50, 60, 70, 80 }, 2, 1, 1, 1, nearestNeighbor: true);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, result);
    }

    [Fact]
    public void Bilinear_ClampsAtEdges()
    {
        // 2x2 → 4x4：边缘采样点越界时钳到边界像素，不抛不越界读。
        var pixels = new byte[]
        {
            255, 0, 0, 255, 0, 255, 0, 255,
            0, 0, 255, 255, 255, 255, 255, 255,
        };
        var result = PixelResampler.Resample(pixels, 2, 2, 4, 4, nearestNeighbor: false);
        Assert.Equal(4 * 4 * 4, result.Length);
        Assert.All(result, b => Assert.InRange(b, 0, 255));
    }

    [Fact]
    public void InvalidSize_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PixelResampler.Resample(new byte[4], 1, 1, 0, 1, false));
        Assert.Throws<ArgumentException>(() => PixelResampler.Resample(new byte[3], 1, 1, 1, 1, false));
    }
}
