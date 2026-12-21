using System.IO.Compression;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Media.Imaging;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R3 车道（位图与像素）——像素边界批次（handoff-impeller-r3.md §任务5/§任务6）。
// 覆盖：
//   ① PNG 编码器边界：大图（513×257 渐变）经独立解码器逐字节往返；全透明行
//      的 RGB 必须被清零（PNG 规范语义 + 防止垃圾 RGB 穿透）；中值 alpha 的
//      预乘↔直通往返有界（±1，公式舍入的可证误差）；灰度/565 等非 RGBA 源
//      格式在 PixelConverters 层就被拒（PNG 层只收本后端的 RGBA 预乘——归属
//      已有 PixelConvertersTests，这里只钉 "PNG 输出恒 colortype 6" 的边界）。
//   ② PixelResampler 对称性：x/y 轴互换后重采样结果逐字节相同（双线性可
//      分离 + 权重对称；用 scale=2 的整数友好权重保证浮点精确）。
//   ③ 预乘空间插值正确性：半透明边缘混合的黄金值（红→透明黑 = 半透明红，
//      绝不出现直通空间插值的"暗边"），以及输出逐像素满足预乘不变量 R,G,B ≤ A。
//
// 全部纯 CPU（无 native 调用），可并行。
// ============================================================================

public class R3PngBoundaryTests
{
    /// <summary>确定性测试图案：不透明 RGBA（预乘==直通），覆盖行/列双方向的取模渐变。</summary>
    private static byte[] OpaqueGradient(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                pixels[o] = (byte)(x * 7 % 256);
                pixels[o + 1] = (byte)(y * 11 % 256);
                pixels[o + 2] = (byte)((x + y) * 3 % 256);
                pixels[o + 3] = 255;
            }
        }

        return pixels;
    }

    [Fact]
    public void LargeImage_RoundTripsByteExactThroughIndependentDecoder()
    {
        const int width = 513, height = 257; // 非 2 的幂：顺带钉 stride/行组装无 2 幂假设
        var premul = OpaqueGradient(width, height); // a=255 ⇒ 预乘与直通逐字节相同
        using var output = new MemoryStream();
        ImpellerPngEncoder.Encode(output, premul, width, height);
        var png = output.ToArray();

        // PNG 尺寸走 IHDR 大端 32 位（解码器按它展开行缓冲——长度不符当场红）。
        var (chunks, decoded) = PngDecoder.Decode(png, width, height);
        Assert.Equal(width, PngDecoder.ReadBigEndianInt32(chunks.First(c => c.Type == "IHDR").Data, 0));
        Assert.Equal(height, PngDecoder.ReadBigEndianInt32(chunks.First(c => c.Type == "IHDR").Data, 4));

        // 大图全量逐字节往返（无损编码的可证性质）。
        Assert.Equal(premul.Length, decoded.Length);
        Assert.Equal(premul, decoded);
    }

    [Fact]
    public void FullyTransparentPixels_AreStoredAsZeroRgb()
    {
        // alpha=0 的像素 RGB 带"垃圾"值：编码器必须清零（PNG 直通存储里
        // 隐形像素的 RGB 无意义，但留着会穿过下游缩放/合成产生暗边）。
        var premul = new byte[]
        {
            200, 100, 50, 0, // 隐形像素带垃圾 RGB
            255, 0, 0, 255,
            0, 0, 0, 0,
            10, 20, 30, 255,
        };
        using var output = new MemoryStream();
        ImpellerPngEncoder.Encode(output, premul, 2, 2);
        var (_, decoded) = PngDecoder.Decode(output.ToArray(), 2, 2);

        Assert.Equal(new byte[] { 0, 0, 0, 0, 255, 0, 0, 255, 0, 0, 0, 0, 10, 20, 30, 255 }, decoded);
    }

    [Fact]
    public void MidAlphaRoundTrip_PremulPreservedWithinOneStep()
    {
        // 预乘→直通→再预乘的往返。对**合法预乘数据**（R,G,B ≤ A，合成管线的
        // 输入约定）可证精确：s = (255p + ⌊a/2⌋)//a 落在 [p·255/a, …]，代回
        // (s·a+127)//255 == p（推导见本仓 R3 报告）——断言因此是逐字节严格相等。
        // 输入图案特意满足预乘不变量；乱写 R>A 的"垃圾预乘"不构成编码器契约。
        var premul = new byte[64 * 64 * 4];
        for (var i = 0; i < 64 * 64; i++)
        {
            var o = i * 4;
            var a = i * 5 % 256; // 覆盖 0..255 的 alpha 全谱
            premul[o] = (byte)((i * 13 % 256) % (a + 1));
            premul[o + 1] = (byte)((i * 29 % 256) % (a + 1));
            premul[o + 2] = (byte)((i * 61 % 256) % (a + 1));
            premul[o + 3] = (byte)a;
        }

        using var output = new MemoryStream();
        ImpellerPngEncoder.Encode(output, premul, 64, 64);
        var (_, straight) = PngDecoder.Decode(output.ToArray(), 64, 64);

        for (var i = 0; i < 64 * 64; i++)
        {
            var o = i * 4;
            Assert.Equal(premul[o + 3], straight[o + 3]); // alpha 通道无损（直通存储）
            for (var c = 0; c < 3; c++)
            {
                var expected = (straight[o + c] * straight[o + 3] + 127) / 255; // 文档化预乘公式
                Assert.Equal(premul[o + c], expected);
            }
        }
    }

    [Fact]
    public void BitmapSave_AlwaysWritesRgbaColorType6()
    {
        // 本后端只有 RGBA 预乘一种位图布局；灰度/索引色若混进来必须在
        // PixelConverters 层被拒（PixelConvertersTests 已钉）。这里钉 PNG 层
        // 的对应边界：编码输出恒 colortype 6，永不"降级"成灰度/调色板 PNG。
        using var bitmap = new Avalonia.Impeller.Media.ImpellerBitmapImpl(
            new PixelSize(3, 2), new Vector(96, 96), OpaqueGradient(3, 2));
        using var output = new MemoryStream();
        bitmap.Save(output, options: null);

        var (chunks, _) = PngDecoder.Decode(output.ToArray(), 3, 2);
        Assert.Equal(6, chunks.First(c => c.Type == "IHDR").Data[9]);
    }
}

public class R3ResamplerSymmetryTests
{
    /// <summary>确定性**合法预乘**图案（R,G,B ≤ A——合成管线的输入约定；半透明
    /// 像素混布，触发插值的全部通道）。</summary>
    private static byte[] Pattern(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                var a = 40 + (x * 13 + y * 29) % 200;
                pixels[o] = (byte)Math.Min(x * 61 % 256, a);
                pixels[o + 1] = (byte)Math.Min(y * 47 % 256, a);
                pixels[o + 2] = (byte)Math.Min((x + y) * 23 % 256, a);
                pixels[o + 3] = (byte)a;
            }
        }

        return pixels;
    }

    private static byte[] Transpose(byte[] pixels, int width, int height)
    {
        var result = new byte[pixels.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                Array.Copy(pixels, (y * width + x) * 4, result, (x * height + y) * 4, 4);
            }
        }

        return result;
    }

    [Fact]
    public void Bilinear_IsAxisSymmetric()
    {
        // 双线性是可分离且 x/y 权重对称的：先换轴再重采样 == 重采样后换轴。
        // scale=2（3×2→6×4）让插值权重恰为 0.25/0.75——双精度可精确表示，
        // 两个方向的浮点求和顺序差异为零，断言因此是逐字节严格相等。
        const int width = 3, height = 2;
        var source = Pattern(width, height);
        var direct = PixelResampler.Resample(source, width, height, width * 2, height * 2, nearestNeighbor: false);
        var transposedSource = Transpose(source, width, height);
        var viaTranspose = Transpose(
            PixelResampler.Resample(transposedSource, height, width, height * 2, width * 2, nearestNeighbor: false),
            height * 2, width * 2);

        Assert.Equal(direct, viaTranspose);
    }

    [Fact]
    public void NearestNeighbor_IsAxisSymmetric()
    {
        const int width = 4, height = 3;
        var source = Pattern(width, height);
        var direct = PixelResampler.Resample(source, width, height, width * 2, height * 2, nearestNeighbor: true);
        var viaTranspose = Transpose(
            PixelResampler.Resample(Transpose(source, width, height), height, width, height * 2, width * 2, nearestNeighbor: true),
            height * 2, width * 2);

        Assert.Equal(direct, viaTranspose);
    }

    [Fact]
    public void PremulFade_BlendsToHalfAlphaRed_NoDarkEdge()
    {
        // 经典暗边判例：不透明红 与 透明黑 各占半屏，缩到一半。
        // 预乘空间插值 = (128,0,0,128)（半透明红）；若有人在直通空间
        // 插值预乘数据，会得到 RGB 折半而 alpha 不折的"暗红边"。
        var source = new byte[]
        {
            255, 0, 0, 255,
            0, 0, 0, 0,
        };
        var result = PixelResampler.Resample(source, 2, 1, 1, 1, nearestNeighbor: false);

        Assert.Equal(128, result[0]); // R（Math.Round(127.5) → 128）
        Assert.Equal(0, result[1]);   // G 无渗色
        Assert.Equal(0, result[2]);   // B 无渗色
        Assert.Equal(128, result[3]); // A 折半
        Assert.Equal(result[0], result[3]); // 预乘一致：R == A
    }

    [Fact]
    public void PremulInvariant_OutputChannelsNeverExceedAlpha()
    {
        // 预乘数据的不变量：任意输出像素 R,G,B ≤ A（合成管线的消费假设，
        // ImpellerTextureCreateWithContentsNew 按预乘解读）。半透明图案双线性
        // 上采样后逐像素核验——一旦换轴/换公式产生非法值，这里当场红。
        const int width = 4, height = 4;
        var result = PixelResampler.Resample(Pattern(width, height), width, height, width * 2, height * 2, nearestNeighbor: false);
        for (var i = 0; i < width * 2 * height * 2; i++)
        {
            var o = i * 4;
            Assert.True(result[o] <= result[o + 3], $"R({result[o]}) > A({result[o + 3]}) at {i}");
            Assert.True(result[o + 1] <= result[o + 3], $"G({result[o + 1]}) > A({result[o + 3]}) at {i}");
            Assert.True(result[o + 2] <= result[o + 3], $"B({result[o + 2]}) > A({result[o + 3]}) at {i}");
        }
    }
}

/// <summary>
/// 测试端独立的最小 PNG 解析器（与 PixelConvertersTests 里的那份互不共享——
/// 每份金样判据自带自己的解码路径；本份只做本文件需要的：chunk 遍历 + CRC 复核
/// + Deflate 解压 + filter=None 反滤波）。
/// </summary>
internal static class PngDecoder
{
    public static (List<(string Type, byte[] Data)> Chunks, byte[] Pixels) Decode(byte[] png, int width, int height)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        var chunks = new List<(string Type, byte[] Data)>();
        var offset = 8;
        while (offset < png.Length)
        {
            var length = ReadBigEndianInt32(png, offset);
            var type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png[(offset + 8)..(offset + 8 + length)];
            Assert.Equal(Crc32(type, data), (uint)ReadBigEndianInt32(png, offset + 8 + length));
            chunks.Add((type, data));
            offset += 12 + length;
            if (type == "IEND")
            {
                break;
            }
        }

        var idat = chunks.Where(c => c.Type == "IDAT").SelectMany(c => c.Data).ToArray();
        using var zlib = new MemoryStream(idat);
        zlib.ReadByte(); // CMF
        zlib.ReadByte(); // FLG
        using var deflate = new DeflateStream(zlib, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        deflate.CopyTo(raw);
        var rows = raw.ToArray();
        Assert.Equal(height * (width * 4 + 1), rows.Length);

        var pixels = new byte[height * width * 4];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(0, rows[y * (width * 4 + 1)]); // 本编码器恒 filter=None
            Array.Copy(rows, y * (width * 4 + 1) + 1, pixels, y * width * 4, width * 4);
        }

        return (chunks, pixels);
    }

    public static int ReadBigEndianInt32(byte[] data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static uint Crc32(string type, byte[] data)
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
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
