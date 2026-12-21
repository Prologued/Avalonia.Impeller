using System.Buffers.Binary;
using Avalonia.Impeller.Media;
using DashStudio.Tests;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Robust（2026-11-21，健壮性车道）——PNG 解码器的尺寸防御与结构合法性。
//
//   * 像素数上限（默认 128M）在 IHDR 解析处即刻拒绝——基线没有任何上限：
//     几 KB 的 32768×32768 头就能驱动 4 GB 的像素分配（OOM 而非点名拒绝），
//     对"装载用户文件"的入口是 DoS 形状的洞。测试用伪造 IHDR（合法 CRC）
//     触发，不真分配任何大缓冲；
//   * 上限可注入/可环境覆盖，且解析失败回落默认（纹理缓存预算同款纪律）；
//   * 重复 IHDR 拒绝——基线静默接受第二份 IHDR 并改写解码参数；
//   * 上限不误伤正常图：编码器 3x2 往返仍通（回归守卫）。
// ============================================================================

[Collection("ProcessEnvSerial")]
public sealed class RobustPngDecoderLimitTests : IDisposable
{
    // 与产品侧 ImpellerBackendDiagnostics 无交互的独立 CRC32（PNG 多项式），
    // 只用来把伪造块造成"结构合法"——解码器逐块校验 CRC。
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

    private static uint Crc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in payload)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static void AppendChunk(List<byte> into, string type, ReadOnlySpan<byte> payload)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(head[..4], payload.Length);
        for (var i = 0; i < 4; i++)
            head[4 + i] = (byte)type[i];
        into.AddRange(head.ToArray());
        into.AddRange(payload.ToArray());
        Span<byte> typeBytes = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
            typeBytes[i] = (byte)type[i];
        var crc = Crc(typeBytes, payload);
        var crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        into.AddRange(crcBytes);
    }

    private static byte[] Ihdr(int width, int height, byte bitDepth = 8, byte colorType = 6)
    {
        var payload = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4, 4), height);
        payload[8] = bitDepth;
        payload[9] = colorType;
        payload[10] = 0;
        payload[11] = 0;
        payload[12] = 0;
        return payload;
    }

    private static byte[] PngWith(params (string Type, byte[] Payload)[] chunks)
    {
        var png = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        foreach (var (type, payload) in chunks)
            AppendChunk(png, type, payload);
        AppendChunk(png, "IEND", ReadOnlySpan<byte>.Empty);
        return png.ToArray();
    }

    public void Dispose() => ImpellerPngDecoder.MaxPixelsOverrideForTests = null;

    [Fact]
    public void OversizedIhdr_RejectedAtHeader_WithPointedMessage()
    {
        // 20000×20000 = 400M px > 默认 128M。IDAT 故意缺失——上限必须在
        // IHDR 处触发（若先走 IDAT/Inflate，测试会试图分配 GB 级缓冲）。
        var png = PngWith(("IHDR", Ihdr(20000, 20000)));
        var ex = Assert.Throws<NotSupportedException>(() => ImpellerPngDecoder.Decode(png));
        Assert.True(ex.Message.Contains("超过解码上限", StringComparison.Ordinal));
        Assert.True(ex.Message.Contains("400000000", StringComparison.Ordinal));
    }

    [Fact]
    public void LimitBoundary_Exact_StillDecodes_StructurallyUntilIdat()
    {
        // 上限是"大于"才拒：正好等于上限的尺寸放行（守卫不越权）。
        // 尺寸 128M px 的行缓冲按 8bpp RGBA 算超 int——会撞既有"行缓冲过大"
        // 的防线（那也是点名的），证明边界两道防线衔接。
        ImpellerPngDecoder.MaxPixelsOverrideForTests = 16;
        var png = PngWith(("IHDR", Ihdr(4, 4)));
        var ex = Assert.Throws<InvalidDataException>(() => ImpellerPngDecoder.Decode(png));
        Assert.True(ex.Message.Contains("IDAT", StringComparison.Ordinal)); // 过了上限，死在缺 IDAT
    }

    [Fact]
    public void LimitOverride_SmallerCap_RejectsImageUnderDefault()
    {
        ImpellerPngDecoder.MaxPixelsOverrideForTests = 4;
        var png = PngWith(("IHDR", Ihdr(2, 3))); // 6 px > 4
        var ex = Assert.Throws<NotSupportedException>(() => ImpellerPngDecoder.Decode(png));
        Assert.True(ex.Message.Contains("超过解码上限", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateIhdr_Rejected()
    {
        var png = PngWith(("IHDR", Ihdr(1, 1)), ("IHDR", Ihdr(1, 1)));
        var ex = Assert.Throws<InvalidDataException>(() => ImpellerPngDecoder.Decode(png));
        Assert.True(ex.Message.Contains("重复", StringComparison.Ordinal));
    }

    [Fact]
    public void EncodeDecodeRoundTrip_StillWorks_WithDefaultCap()
    {
        // 回归守卫：上限不误伤正常装载。3x2 半透明红像素经编码器产物解码。
        var w = 3;
        var h = 2;
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x80;
            pixels[i + 1] = 0x40;
            pixels[i + 2] = 0x20;
            pixels[i + 3] = 0xFF;
        }

        using var stream = new MemoryStream();
        ImpellerPngEncoder.Encode(stream, pixels, w, h);
        var image = ImpellerPngDecoder.Decode(stream.ToArray());
        Assert.Equal(w, image.Width);
        Assert.Equal(h, image.Height);
        Assert.Equal(0x80, image.Rgba8888Premultiplied[0]);
        Assert.Equal(0x40, image.Rgba8888Premultiplied[1]);
        Assert.Equal(0x20, image.Rgba8888Premultiplied[2]);
        Assert.Equal(0xFF, image.Rgba8888Premultiplied[3]);
    }

    [Fact]
    public void EnvOverride_NonNumeric_FallsBackToDefault_WithoutBlockingDecodes()
    {
        const string suffix = "IMPELLER_MAX_DECODE_PIXELS";
        var saved = TestEnvironment.Capture(suffix);
        try
        {
            TestEnvironment.Set(suffix, "not-a-number");
            Assert.Equal(ImpellerPngDecoder.DefaultMaxDecodedPixels, ImpellerPngDecoder.EffectiveMaxDecodedPixels());

            // 且不挡正常解码（小图照常走通——需要真实 IDAT：借编码器）。
            var w = 1;
            var h = 1;
            using var stream = new MemoryStream();
            ImpellerPngEncoder.Encode(stream, new byte[] { 0x10, 0x20, 0x30, 0xFF }, w, h);
            var image = ImpellerPngDecoder.Decode(stream.ToArray());
            Assert.Equal(1, image.Width);
        }
        finally
        {
            TestEnvironment.Restore(suffix, saved);
        }
    }

    [Fact]
    public void EnvOverride_ZeroMeansUnlimited_ByExplicitOptIn()
    {
        const string suffix = "IMPELLER_MAX_DECODE_PIXELS";
        var saved = TestEnvironment.Capture(suffix);
        try
        {
            TestEnvironment.Set(suffix, "0");
            Assert.Equal(long.MaxValue, ImpellerPngDecoder.EffectiveMaxDecodedPixels());
            // 超默认上限的 IHDR 不再死在上限（会死在后面的行缓冲防线——同样是
            // 点名的，且不分配 GB 级内存）。
            // fix-2（2026-11-22）：必须带一个非空 IDAT 块——解码器的结构合法性
            // 检查（"缺少 IDAT"）在行缓冲防线**之前**（LimitBoundary 用例钉的
            // 正是这个顺序，产品行为正确）。1 字节 IDAT 只为过结构门：行缓冲
            // 守卫在 Inflate 分配之前触发（40000×(160000+1) > int.MaxValue），
            // 不会真解 1.6G 像素。
            var png = PngWith(("IHDR", Ihdr(40000, 40000)), ("IDAT", new byte[] { 0x00 }));
            var ex = Assert.Throws<NotSupportedException>(() => ImpellerPngDecoder.Decode(png));
            Assert.True(ex.Message.Contains("行缓冲过大", StringComparison.Ordinal));
        }
        finally
        {
            TestEnvironment.Restore(suffix, saved);
        }
    }
}
