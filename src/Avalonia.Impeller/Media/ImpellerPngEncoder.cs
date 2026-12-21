using System.Buffers.Binary;
using System.IO.Compression;

namespace Avalonia.Impeller.Media;

/// <summary>
/// 无损 PNG 编码器（Lane I2 自带，避免为 Save 引入 SkiaSharp/System.Drawing 依赖）。
///
/// 诚实边界：只输出 **RGBA8888、8bit、非隔行、逐行 filter=None** 的 PNG（colortype 6）。
/// 压缩走 BCL <see cref="DeflateStream"/>（zlib 包装 + Adler-32 由本类补齐），
/// 无损但不是最优体积——没有 Skia 的滤波器启发式。调用方传入的像素是
/// **预乘 RGBA**，本类在编码前做预乘→直通（straight alpha）还原，因为 PNG
/// 规范存储直通 alpha；舍入公式 (v * 255 + a / 2) / a。
/// </summary>
internal static class ImpellerPngEncoder
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>
    /// 把紧密排列的 RGBA8888 预乘像素编码为 PNG 写入 <paramref name="stream"/>。
    /// </summary>
    /// <param name="stream">目标流。</param>
    /// <param name="pixelsRGBA8888Premul">width * height * 4 的预乘像素。</param>
    /// <param name="width">像素宽。</param>
    /// <param name="height">像素高。</param>
    /// <param name="compressionLevel">压缩级别（透传给 DeflateStream）。</param>
    public static void Encode(
        Stream stream,
        ReadOnlySpan<byte> pixelsRGBA8888Premul,
        int width,
        int height,
        CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        if (width <= 0 || height <= 0)
        {
            throw new NotSupportedException($"PNG 编码要求正尺寸（收到 {width}x{height}）");
        }

        if (pixelsRGBA8888Premul.Length != checked(width * (long)height * 4))
        {
            throw new ArgumentException("像素长度必须等于 width * height * 4", nameof(pixelsRGBA8888Premul));
        }

        // PNG 签名
        stream.WriteByte(0x89);
        stream.WriteByte(0x50);
        stream.WriteByte(0x4E);
        stream.WriteByte(0x47);
        stream.WriteByte(0x0D);
        stream.WriteByte(0x0A);
        stream.WriteByte(0x1A);
        stream.WriteByte(0x0A);

        // IHDR：宽、高、bitdepth=8、colortype=6(RGBA)、compression=0、filter=0、interlace=0
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(stream, "IHDR", ihdr);

        // IDAT：每行 filter byte 0 (None) + 直通 RGBA 行。
        var rowLength = width * 4;
        var raw = new byte[height * (rowLength + 1)];
        for (var y = 0; y < height; y++)
        {
            var rawRow = y * (rowLength + 1);
            raw[rawRow] = 0; // filter: None
            var srcRow = pixelsRGBA8888Premul.Slice(y * rowLength, rowLength);
            var dstRow = raw.AsSpan(rawRow + 1, rowLength);
            for (var x = 0; x < width; x++)
            {
                var o = x * 4;
                byte a = srcRow[o + 3];
                (byte r, byte g, byte b) = a == 0
                    ? ((byte)0, (byte)0, (byte)0)
                    : ((byte)UnpremulChannel(srcRow[o], a), (byte)UnpremulChannel(srcRow[o + 1], a), (byte)UnpremulChannel(srcRow[o + 2], a));
                dstRow[o] = r;
                dstRow[o + 1] = g;
                dstRow[o + 2] = b;
                dstRow[o + 3] = a;
            }
        }

        using var zlib = new MemoryStream();
        zlib.WriteByte(0x78); // CMF: deflate, 32K 窗口
        zlib.WriteByte(0x01); // FLG: 无字典、fastest 校验位组合合法即可
        using (var deflate = new DeflateStream(zlib, compressionLevel, leaveOpen: true))
        {
            deflate.Write(raw, 0, raw.Length);
        }

        var adler = Adler32(raw);
        zlib.WriteByte((byte)(adler >> 24));
        zlib.WriteByte((byte)(adler >> 16));
        zlib.WriteByte((byte)(adler >> 8));
        zlib.WriteByte((byte)adler);
        WriteChunk(stream, "IDAT", zlib.ToArray());

        WriteChunk(stream, "IEND", ReadOnlySpan<byte>.Empty);
    }

    /// <summary>预乘 → 直通单通道，舍入 (v * 255 + a / 2) / a。</summary>
    internal static int UnpremulChannel(byte premul, byte alpha) => (premul * 255 + alpha / 2) / alpha;

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header[..4], data.Length);
        for (var i = 0; i < 4; i++)
        {
            header[4 + i] = (byte)type[i];
        }

        stream.Write(header);
        stream.Write(data);

        Span<byte> typeBytes = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
        {
            typeBytes[i] = (byte)type[i];
        }

        var crc = UpdateCrc(0xFFFFFFFF, typeBytes);
        crc = UpdateCrc(crc, data) ^ 0xFFFFFFFF;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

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

    private static uint[] BuildCrcTable()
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

        return table;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        var c = crc;
        foreach (var t in data)
        {
            c = CrcTable[(c ^ t) & 0xFF] ^ (c >> 8);
        }

        return c;
    }
}
