using Avalonia.Impeller.Media;
using Avalonia.Platform;
using Xunit;
using AlphaFormat = Avalonia.Platform.AlphaFormat;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Robust（2026-11-21，健壮性车道）——像素转换/重采样的边界算术（纯 CPU）。
//
// PixelConvertersTests 已覆盖常规格式与 stride 填充；这组只钉**审计新确认**
// 的边界形状：
//   * 超大尺寸的拒绝靠"源缓冲长度守卫"先兜住（(height-1)*stride+w*bpp 的
//     long 算术不回绕成负数绕过检查——溢出路径抛的是点名 ArgumentException
//     而不是静默越界）；
//   * 非 4 对齐宽度 × 带 padding 的 stride（Bgr24/565）输出仍紧密排列；
//   * PixelResampler 的 0 维拒绝 + 奇数尺寸的精确双线性值（手算字面量）；
//   * 编码器的预乘→直通还原在全 (v, a) 值域不越界（v ≤ a 时结果 ≤ 255，
//     且往返损失 ≤ 1）——这是 RTB.Save 黑图/白图钳位的最后防线。
// ============================================================================

public sealed class RobustPixelBoundaryMathTests
{
    // ---- PixelConverters：超大尺寸与长度守卫 --------------------------------

    [Fact]
    public void HugeDimensions_RejectedByLengthGuard_BeforeAnyBigAllocation()
    {
        // height = int.MaxValue：需要的源长度 (~8EB) 必然大于任何缓冲——守卫
        // 得用 long 算术算出来并点名拒绝；若乘法回绕成小数/负数，这里就会
        // 变成越界读或错误通过。
        var ex = Assert.Throws<ArgumentException>(() => PixelConverters.ToRgba8888Premultiplied(
            new byte[8], sourceStride: 8, width: 2, height: int.MaxValue,
            PixelFormats.Bgra8888, AlphaFormat.Premul));
        Assert.True(ex.Message.Contains("源缓冲", StringComparison.Ordinal));
    }

    [Fact]
    public void WidthJustBeyondStride_ByOne_Throws()
    {
        // stride 恰好差一个字节装不下一行 → 点名（边界 ±1 的另一半）。
        Assert.Throws<ArgumentException>(() => PixelConverters.ToRgba8888Premultiplied(
            new byte[7], sourceStride: 7, width: 2, height: 1,
            PixelFormats.Bgra8888, AlphaFormat.Premul));
    }

    [Fact]
    public void OddWidthPaddedStride_Bgr24_OutputTightlyPacked()
    {
        // 3 像素宽的 Bgr24（3B/px），stride 按习惯补到 12（含 3 字节 padding）。
        var source = new byte[12];
        source[0] = 0x10; source[1] = 0x20; source[2] = 0x30; // B,G,R
        source[3] = 0x40; source[4] = 0x50; source[5] = 0x60;
        source[6] = 0x70; source[7] = 0x80; source[8] = 0x90;
        var result = PixelConverters.ToRgba8888Premultiplied(
            source, 12, 3, 1, PixelFormats.Bgr24, AlphaFormat.Opaque);
        Assert.Equal(12, result.Length); // 紧密：3*4
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 0xFF }, result[..4]);   // R,G,B,255
        Assert.Equal(new byte[] { 0x60, 0x50, 0x40, 0xFF }, result[4..8]);
        Assert.Equal(new byte[] { 0x90, 0x80, 0x70, 0xFF }, result[8..12]);
    }

    [Fact]
    public void OddWidthPaddedStride_Rgb565_ExpandsExactly()
    {
        // 5 像素宽的 565（2B/px），stride 补到 12（2 字节 padding）。
        // 值选边界：0x0000（黑）、0xFFFF（白）、0xF800（红）、0x07E0（绿）、0x001F（蓝）。
        var source = new byte[]
        {
            0x00, 0x00, 0xFF, 0xFF, 0x00, 0xF8, 0xE0, 0x07, 0x1F, 0x00, 0xAA, 0xAA,
        };
        var result = PixelConverters.ToRgba8888Premultiplied(
            source, 12, 5, 1, PixelFormats.Rgb565, AlphaFormat.Opaque);
        Assert.Equal(20, result.Length);
        Assert.Equal(new byte[] { 0, 0, 0, 0xFF }, result[..4]);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, result[4..8]);
        Assert.Equal(new byte[] { 0xFF, 0, 0, 0xFF }, result[8..12]);   // 5bit 全 1 → 255
        Assert.Equal(new byte[] { 0, 0xFF, 0, 0xFF }, result[12..16]);  // 6bit 全 1 → 255
        Assert.Equal(new byte[] { 0, 0, 0xFF, 0xFF }, result[16..20]);
    }

    [Fact]
    public void OneByOne_EverySupportedFormat_ProducesExactlyFourBytes()
    {
        foreach (var (format, bpp, alpha) in new[]
        {
            (PixelFormats.Rgba8888, 4, AlphaFormat.Premul),
            (PixelFormats.Bgra8888, 4, AlphaFormat.Premul),
            (PixelFormats.Rgb32, 4, AlphaFormat.Opaque),
            (PixelFormats.Bgr32, 4, AlphaFormat.Opaque),
            (PixelFormats.Rgb24, 3, AlphaFormat.Opaque),
            (PixelFormats.Bgr24, 3, AlphaFormat.Opaque),
            (PixelFormats.Rgb565, 2, AlphaFormat.Opaque),
        })
        {
            var result = PixelConverters.ToRgba8888Premultiplied(
                new byte[bpp], bpp, 1, 1, format, alpha);
            Assert.Equal(4, result.Length);
        }
    }

    // ---- PixelResampler：0 维拒绝与奇数尺寸的精确值 -------------------------

    [Fact]
    public void Resample_RejectsZeroSourceOrTarget()
    {
        var px = new byte[4];
        Assert.Throws<ArgumentOutOfRangeException>(() => PixelResampler.Resample(px, 0, 1, 1, 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => PixelResampler.Resample(px, 1, 1, 0, 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => PixelResampler.Resample(px, 1, 1, 1, 0, false));
    }

    [Fact]
    public void Resample_3x1To2x1_Bilinear_MatchesHandComputedPixels()
    {
        // 手算（pixel-center 约定，末端钳位）：
        //   px0=(0,0,0) px1=(100,200,60) px2=(200,40,120)，全不透明。
        //   x=0: srcX=0.25 → 0.25*px1 = (25,50,15)
        //   x=1: srcX=1.75 → px1+0.75*(px2-px1) = (175,80,105)
        var source = new byte[]
        {
            0, 0, 0, 255,
            100, 200, 60, 255,
            200, 40, 120, 255,
        };
        var result = PixelResampler.Resample(source, 3, 1, 2, 1, nearestNeighbor: false);
        Assert.Equal(new byte[] { 25, 50, 15, 255 }, result[..4]);
        Assert.Equal(new byte[] { 175, 80, 105, 255 }, result[4..8]);
    }

    [Fact]
    public void Resample_1x1ToNxN_ReplicatesSinglePixel()
    {
        var source = new byte[] { 10, 20, 30, 128 };
        var result = PixelResampler.Resample(source, 1, 1, 3, 3, nearestNeighbor: false);
        Assert.Equal(36, result.Length);
        for (var i = 0; i < result.Length; i += 4)
        {
            Assert.Equal(10, result[i]);
            Assert.Equal(20, result[i + 1]);
            Assert.Equal(30, result[i + 2]);
            Assert.Equal(128, result[i + 3]);
        }
    }

    // ---- 编码器 unpremul：全值域不变量 ---------------------------------------

    [Fact]
    public void UnpremulChannel_NeverExceeds255_AndRoundTripsWithinOne()
    {
        // 预乘不变量 v ≤ a 是编码器的安全前提（Lock 写坏的数据除外——这里钉
        // 编码公式本身）：对每个 (v, a)，v ≤ a ⇒ 直通值 ≤ 255（无 byte 回绕），
        // 且 (直通值 * a / 255) 与 v 差 ≤ 1（无损往返的度量）。
        for (var a = 1; a <= 255; a++)
        {
            for (var v = 0; v <= a; v++)
            {
                var straight = ImpellerPngEncoder.UnpremulChannel((byte)v, (byte)a);
                Assert.InRange(straight, 0, 255);
                var back = straight * a / 255;
                Assert.True(Math.Abs(back - v) <= 1, $"v={v}, a={a}: straight={straight}, back={back}");
            }
        }
    }
}
