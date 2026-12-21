using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Avalonia.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R5 车道（离屏渲染与回读）——2026-11-18。
//
// 两条判据：
//   1. 纯 CPU 的行序转换（glReadPixels 自底向上 → Avalonia 顶行优先）逐像素钉住。
//      这一步不碰 GPU，所以能进普通 [Fact]；它恰恰是最容易错、最难在真机上
//      一眼看出来的约定（上下颠倒的图看起来"画出来了"）。
//   2. 能力门控的真回读：本机有 EGL + impeller 原生库时，画一个已知图形再
//      Lock()，断言中心像素/角落像素的实际颜色。没有 EGL 则 Skip（不是假绿）。
//
// 无 DL 时 Save/Lock 抛"点名原因"的异常（不返回空白图冒充成功）也是这里钉的。
// ============================================================================

public class R5ReadbackRowTests
{
    [Fact]
    public void Flip_BottomUpToTopDown_ReversesRowOrder()
    {
        // 2x2 RGBA：行 0 = 红，行 1 = 绿（GL 自底向上给这个顺序）。
        var bottomUp = new byte[]
        {
            255, 0, 0, 255, 255, 0, 0, 255,
            0, 255, 0, 255, 0, 255, 0, 255,
        };
        var topDown = new byte[16];
        ImpellerReadbackRows.FlipBottomUpToTopDown(bottomUp, 8, topDown, 8, 2, 2);
        Assert.Equal(new byte[] { 0, 255, 0, 255, 0, 255, 0, 255 }, topDown[..8]);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 255, 0, 0, 255 }, topDown[8..]);
    }

    [Fact]
    public void Flip_HandlesPaddedStrides()
    {
        // 源行距 12（2 像素 = 8 字节 + 4 字节 padding），目标行距 8（紧密）。
        var bottomUp = new byte[24];
        for (var row = 0; row < 2; row++)
        {
            var o = row * 12;
            bottomUp[o + 0] = (byte)(10 + row);
            bottomUp[o + 3] = 255;
            bottomUp[o + 4] = 0;
            bottomUp[o + 7] = 255;
        }

        var topDown = new byte[16];
        ImpellerReadbackRows.FlipBottomUpToTopDown(bottomUp, 12, topDown, 8, 2, 2);
        Assert.Equal(new byte[] { 11, 0, 0, 255, 0, 0, 0, 255, 10, 0, 0, 255, 0, 0, 0, 255 }, topDown);
    }

    [Fact]
    public void Flip_RejectsUndersizedBuffers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ImpellerReadbackRows.FlipBottomUpToTopDown(new byte[8], 4, new byte[8], 4, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ImpellerReadbackRows.FlipBottomUpToTopDown(new byte[16], 4, new byte[8], 4, 2, 2));
    }

    [Fact]
    public void Flip_IsIdempotentForOneRow()
    {
        var pixels = new byte[] { 1, 2, 3, 4 };
        var copy = new byte[4];
        ImpellerReadbackRows.FlipBottomUpToTopDown(pixels, 4, copy, 4, 1, 1);
        Assert.Equal(pixels, copy);
    }
}

/// <summary>
/// 每个 GPU 测试类开始/结束时释放**进程级**离屏 GLES 状态（2026-12-20 本地
/// 干跑实证：另一个测试类先在别的线程建了共享状态，本类随后复用它会在
/// <c>glReadPixels</c> 上挂死/回读全零——impeller.h 的 GLES 上下文有线程
/// 亲和，锁只能串行化调用、不能把上下文搬到新线程）。重置后下一次
/// <c>IsAvailable</c>/<c>TryRender</c> 重新在**本类测试线程**上建上下文。
/// 这是测试隔离接缝，生产调用方仍须遵守 README 的线程亲和边界。
/// </summary>
public sealed class FreshOffscreenStateFixture : IDisposable
{
    public FreshOffscreenStateFixture() => ImpellerOffscreenRenderer.ResetForTests();
    public void Dispose() => ImpellerOffscreenRenderer.ResetForTests();
}

[Collection("Impeller Gpu Serial")] // 与 ImpellerGradientTextTests 共用进程唯一离屏 GLES 栈：并发实测偶发层回读失真（2026-11-19），串行后稳定。
public class R5OffscreenReadbackTests : IClassFixture<FreshOffscreenStateFixture>
{
    [Fact]
    public void Lock_WithoutDrawingContent_ThrowsNamingTheReason()
    {
        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        var ex = Assert.Throws<NotSupportedException>(() => rt.Lock());
        Assert.True(ex.Message.Contains("还没有绘制内容", StringComparison.Ordinal));
    }

    [Fact]
    public void Save_WithoutDrawingContent_ThrowsNamingTheReason()
    {
        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        var ex = Assert.Throws<NotSupportedException>(() => rt.Save(new MemoryStream(), null!));
        Assert.True(ex.Message.Contains("还没有绘制内容", StringComparison.Ordinal));
    }

    [Fact]
    public void Lock_ReportsRgba8888PremulLayout()
    {
        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        Assert.Equal(PixelFormats.Rgba8888, rt.Format);
        Assert.Equal(Avalonia.Platform.AlphaFormat.Premul, rt.AlphaFormat);
    }

    [Fact]
    public void Readback_ReturnsTheDrawnColor()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // [L29 2026-11-23/L13-F3] 栅栏不可用的机器（glFenceSync 返回 NULL 的
        // ANGLE 退化）上产品路径**自动降级同步直读**（像素同义）——fix-2 时代的
        // 栅栏 Skip 门退役：真实回读在这类机器上重新可执行、可断言。

        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(32, 32), new Vector(96, 96));
        using (var ctx = rt.CreateDrawingContext())
        {
            ctx.Clear(Colors.Transparent);
            ctx.DrawRectangle(Brushes.Red, null, new Rect(8, 8, 16, 16));
        }

        using var frame = rt.Lock();
        Assert.Equal(PixelFormats.Rgba8888, frame.Format);
        Assert.Equal(32 * 4, frame.RowBytes);

        var row = new byte[frame.RowBytes];
        Marshal.Copy(IntPtr.Add(frame.Address, 16 * frame.RowBytes), row, 0, row.Length);
        var center = 16 * 4;
        Assert.True(row[center + 3] > 200, $"中心像素 alpha={row[center + 3]}（期望不透明）");
        Assert.True(row[center] > 200, $"中心像素 R={row[center]}（期望红）");
        Assert.True(row[center + 1] < 60, $"中心像素 G={row[center + 1]}（期望接近 0）");
        Assert.True(row[center + 2] < 60, $"中心像素 B={row[center + 2]}（期望接近 0）");

        var corner = new byte[frame.RowBytes];
        Marshal.Copy(frame.Address, corner, 0, corner.Length);
        Assert.True(corner[3] < 40, $"角落像素 alpha={corner[3]}（期望透明）");
    }

    [Fact]
    public void Save_WritesAPng_ThatDecodesBackToTheDrawnColor()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // [L29 2026-11-23/L13-F3] 栅栏不可用的机器（glFenceSync 返回 NULL 的
        // ANGLE 退化）上产品路径**自动降级同步直读**（像素同义）——fix-2 时代的
        // 栅栏 Skip 门退役：真实回读在这类机器上重新可执行、可断言。

        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(16, 16), new Vector(96, 96));
        using (var ctx = rt.CreateDrawingContext())
        {
            ctx.Clear(Colors.Transparent);
            ctx.DrawRectangle(Brushes.Lime, null, new Rect(0, 0, 16, 16));
        }

        using var stream = new MemoryStream();
        rt.Save(stream, null!);
        var png = stream.ToArray();

        var (_, pixels) = PngDecoder.Decode(png, 16, 16);
        Assert.Equal(16 * 16 * 4, pixels.Length);
        // 全幅不透明绿（预乘 == 直通，因为 alpha=255）。
        for (var i = 0; i < pixels.Length; i += 4)
        {
            Assert.True(pixels[i + 1] > 200, $"像素 {i / 4} 的 G={pixels[i + 1]}");
        }
    }

    [Fact]
    public void OffscreenLayer_Lock_UsesTheSameReadbackPath()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // [L29 2026-11-23/L13-F3] 栅栏不可用的机器（glFenceSync 返回 NULL 的
        // ANGLE 退化）上产品路径**自动降级同步直读**（像素同义）——fix-2 时代的
        // 栅栏 Skip 门退役：真实回读在这类机器上重新可执行、可断言。

        using var layer = new ImpellerOffscreenLayerImpl(new PixelSize(8, 8), new Vector(96, 96));
        using (var ctx = layer.CreateDrawingContext())
        {
            ctx.Clear(Colors.Blue);
        }

        using var frame = layer.Lock();
        var row = new byte[frame.RowBytes];
        Marshal.Copy(frame.Address, row, 0, row.Length);
        Assert.True(row[2] > 200, $"B={row[2]}（期望蓝）");
    }
}

/// <summary>能力探测的显式断言（诊断用）：把离屏读回的可用性写进测试输出。</summary>
[Collection("Impeller Gpu Serial")] // 会创建进程级离屏状态：不串行就会在别的线程建共享上下文（2026-12-20 实证挂死）。
public class R5OffscreenCapabilityTests
{
    [Fact]
    public void Report_OffscreenReadbackAvailability()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.True(
            available || !string.IsNullOrWhiteSpace(reason),
            "离屏不可用时必须给出可读原因（不能静默）");
    }
}