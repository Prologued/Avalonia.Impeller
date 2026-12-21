using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 车道 D（2026-11-20）——D-2：RTB Save/Lock 像素缓存。
//
// 判据形态（任务书验收 #2）："以测试缝注入的回读计数器断言，不靠计时"——
// ImpellerRenderTargetBitmapImpl.RenderForTests（**实例级**缝：进程静态会
// 污染并行集合里其它 RTB 用例——R5/R3/LaneA 都在造 RTB，一个静态假件会把
// 它们的像素断言全换掉）把"渲染+回读"整个换成托管假件（填已知像素并计数），
// 于是 headless 上也能钉住：
//   * 同一 Version 的第二次 Save 零回读（∞ → 1 次回读）；
//   * 重新绘制（Version 前进）后缓存失效；
//   * Lock 的写隔离：写穿 Lock 的指针**不**污染缓存（第二次 Lock / 后续
//     Save 看到的仍是渲染出来的像素）——这是缓存化之后必须显式保持的语义
//     （旧实现每次重新回读，天然隔离）；
//   * TryCreateSnapshotBitmap 与像素缓存共用同一份（DrawBitmap 路径零额外
//     回读）。
// 真 GL 路径的像素正确性在 LaneDOffscreenReadbackTests（GPU 门控）。
// ============================================================================

public sealed class DRtbPixelCacheTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    /// <summary>带计数假件的 RTB：每次"回读"把 R 通道填成第几次回读的计数值，
    /// 供"这是缓存命中还是真回读"的判定。</summary>
    private sealed class CountingRtb : IDisposable
    {
        public readonly ImpellerRenderTargetBitmapImpl Impl;
        public int Readbacks;

        public CountingRtb(PixelSize size, Color firstFrame)
        {
            Impl = new ImpellerRenderTargetBitmapImpl(size, Dpi96);
            Impl.RenderForTests = (dl, sz, pixels) =>
            {
                Readbacks++;
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = (byte)(Readbacks & 0xFF);
                    pixels[i + 1] = 0;
                    pixels[i + 2] = 0;
                    pixels[i + 3] = 255;
                }

                return true;
            };
            Redraw(firstFrame);
        }

        public void Redraw(Color color)
        {
            using var ctx = Impl.CreateDrawingContext();
            ctx.Clear(color);
        }

        public void Dispose() => Impl.Dispose();
    }

    private static byte[] LockReadAll(ImpellerRenderTargetBitmapImpl rt)
    {
        var size = rt.PixelSize;
        var buffer = new byte[(long)size.Width * size.Height * 4];
        using (var fb = rt.Lock())
        {
            Marshal.Copy(fb.Address, buffer, 0, buffer.Length);
        }

        return buffer;
    }

    [Fact]
    public void SecondSaveOfUnchangedContent_DoesZeroReadbacks()
    {
        using var rt = new CountingRtb(new PixelSize(8, 8), Colors.Red);

        using (var s1 = new MemoryStream())
        {
            rt.Impl.Save(s1, null!);
        }

        Assert.Equal(1, rt.Readbacks);

        using (var s2 = new MemoryStream())
        {
            rt.Impl.Save(s2, null!);
        }

        Assert.Equal(1, rt.Readbacks); // 缓存命中：零回读
    }

    [Fact]
    public void RedrawInvalidates_ThePixelCache()
    {
        using var rt = new CountingRtb(new PixelSize(8, 8), Colors.Red);

        using (var s1 = new MemoryStream())
        {
            rt.Impl.Save(s1, null!);
        }

        Assert.Equal(1, rt.Readbacks);

        rt.Redraw(Colors.Blue); // Version 前进

        using (var s2 = new MemoryStream())
        {
            rt.Impl.Save(s2, null!);
        }

        Assert.Equal(2, rt.Readbacks); // 内容变了：必须重读
    }

    [Fact]
    public void LockWriteThrough_DoesNotPolluteTheCache()
    {
        using var rt = new CountingRtb(new PixelSize(8, 8), Colors.Red);
        var first = LockReadAll(rt.Impl);
        Assert.Equal(1, rt.Readbacks);
        Assert.Equal(1, first[0]); // 假件把 R 填成回读计数：第 1 次 = 1

        // 写穿第一个 Lock：把整帧涂成"第 99 次回读"的颜色。
        using (var fb = rt.Impl.Lock())
        {
            var poison = new byte[(long)rt.Impl.PixelSize.Width * rt.Impl.PixelSize.Height * 4];
            for (var i = 0; i < poison.Length; i += 4)
            {
                poison[i] = 99;
                poison[i + 3] = 255;
            }

            Marshal.Copy(poison, 0, fb.Address, poison.Length);
        }

        // 缓存必须仍是原始回读内容（第 1 次的 R=1），且零额外回读。
        var second = LockReadAll(rt.Impl);
        Assert.Equal(1, rt.Readbacks);
        Assert.Equal(first, second);
        Assert.Equal(1, second[0]); // R 通道 = 第 1 次回读的计数值，不是 99
    }

    [Fact]
    public void SaveAfterLock_SeescachedPixels_NotLockWrites()
    {
        using var rt = new CountingRtb(new PixelSize(8, 8), Colors.Red);
        using (var fb = rt.Impl.Lock())
        {
            var poison = new byte[(long)rt.Impl.PixelSize.Width * rt.Impl.PixelSize.Height * 4];
            for (var i = 0; i < poison.Length; i += 4)
            {
                poison[i] = 99;
                poison[i + 3] = 255;
            }

            Marshal.Copy(poison, 0, fb.Address, poison.Length);
        }

        // Save 走缓存——写穿 Lock 的内容不进编码器。
        using var stream = new MemoryStream();
        rt.Impl.Save(stream, null!);
        var image = ImpellerPngDecoder.Decode(stream.ToArray());
        Assert.Equal(1, image.Rgba8888Premultiplied[0]); // R = 第 1 次回读的计数，不是 99
    }

    [Fact]
    public void SnapshotBitmap_ReusesThePixelCache_ZeroExtraReadbacks()
    {
        using var rt = new CountingRtb(new PixelSize(8, 8), Colors.Red);

        Assert.True(rt.Impl.TryCreateSnapshotBitmap(out var snap1));
        Assert.Equal(1, rt.Readbacks);
        snap1.Dispose();

        Assert.True(rt.Impl.TryCreateSnapshotBitmap(out var snap2)); // DrawBitmap 路径与像素缓存同一份
        Assert.Equal(1, rt.Readbacks);
        snap2.Dispose();
    }

    [Fact]
    public void SecondLock_AfterCacheHit_StillSeesRenderedPixels()
    {
        using var rt = new CountingRtb(new PixelSize(4, 4), Colors.Red);
        var first = LockReadAll(rt.Impl);
        var second = LockReadAll(rt.Impl);
        Assert.Equal(1, rt.Readbacks); // 第二次 Lock 命中缓存（memcpy 副本）
        Assert.Equal(first, second);
    }
}
