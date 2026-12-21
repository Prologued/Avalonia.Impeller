using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Robust（2026-11-21，健壮性车道）——RTB/离屏层的生命周期与失败重试（纯 CPU）。
//
// 四条判据（headless 可红绿）：
//   * Save 不再拔 Lock 的活 pin——基线 Save 的 finally 无条件 ClearPins，
//     调用方"先 Lock 再 Save（帧未 Dispose）"时，Save 把别人的 GCHandle
//     释放了，帧指针变悬挂写。用 `_pins` 反射计数钉住（中 opened 状态仍为 1）；
//   * 超上限 RTB 的 Save/Lock 抛**点名上限**的 NotSupportedException——基线
//     在 checked 乘法处抛 OverflowException（或 OOM），调用方分不清是 bug
//     还是防御边界；
//   * 失败的预取票据被丢弃且重试**真重渲染**——基线第二次 Save 命中
//     "已完成票据幂等成功"，把从未填充的全零 Destination 当像素上抛
//     （黑图冒充渲染结果）。修复后：第一次 Save 抛点名异常，票据被清，
//     第二次 Save 走同步重渲染（回读计数 +1，内容是假渲染器的真像素）；
//   * X-3 决策落面：TryPrefetchPixels 标注 benchmark/test-only——计数器 +
//     一次性决策诊断 + 决策原文包含两条风险（离屏锁耦合、redraw-without-save
//     的每版本缓冲），接线者必须先推翻这份记录。
//
// 真机（GL/EGL 存在时）的像素路径不在此文件——见 LaneDOffscreenReadbackTests。
// ============================================================================

[Collection("Impeller Gpu Serial")] // 调用 IsAvailable 会创建进程级离屏状态：必须与回读类串行（2026-12-20 实证并发建上下文会把共享状态搬到别的线程）。
public sealed class RobustRtbLifecycleAndFailureTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    /// <summary>带计数假渲染器的 RTB（实例级缝，同 DRtbPixelCacheTests 手法）。</summary>
    private sealed class CountingRtb : IDisposable
    {
        public readonly ImpellerRenderTargetBitmapImpl Impl;
        public int Readbacks;

        public CountingRtb(PixelSize size)
        {
            Impl = new ImpellerRenderTargetBitmapImpl(size, Dpi96);
            Impl.RenderForTests = (dl, sz, pixels) =>
            {
                Readbacks++;
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = 0xAB;
                    pixels[i + 1] = 0xCD;
                    pixels[i + 2] = 0xEF;
                    pixels[i + 3] = 0xFF;
                }

                return true;
            };
            Redraw();
        }

        public void Redraw()
        {
            using var ctx = Impl.CreateDrawingContext();
            ctx.Clear(Colors.Red);
        }

        public void Dispose() => Impl.Dispose();
    }

    private static int PinCount(ImpellerRenderTargetBitmapImpl rtb)
    {
        var field = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pins", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var list = Assert.IsType<System.Collections.Generic.List<GCHandle>>(field!.GetValue(rtb));
        return list.Count;
    }

    [Fact]
    public void Save_DoesNotFreeThePinOfALiveLock()
    {
        using var rtb = new CountingRtb(new PixelSize(2, 2));
        using (var fb = rtb.Impl.Lock())
        {
            Assert.Equal(1, PinCount(rtb.Impl));

            using var stream = new MemoryStream();
            rtb.Impl.Save(stream, null!); // 基线：这里把活 pin 拔了 → 计数归 0

            Assert.Equal(1, PinCount(rtb.Impl)); // Robust：Save 与 Lock 的 pin 无关
        }

        Assert.Equal(0, PinCount(rtb.Impl)); // 帧 Dispose 才是 pin 的唯一主人
    }

    [Fact]
    public void LayerSave_DoesNotFreeThePinOfALiveLock()
    {
        // Layer 没有测试注入缝（其像素路径必须走真 EGL），headless 上 Lock/Save
        // 会在回读处抛 NotSupportedException——而基线的 ClearPins 在 finally 里，
        // **抛出路径上也会把 Lock 的活 pin 拔掉**。所以这条判据用反射植入一枚
        // 真 pin，走"Save 抛出"路径，断言 pin 仍然在账上（基线：finally 清零）。
        // L223 审计：GPU/EGL 可用的机器上 Save 会成功，本条钉的抛出路径根本不存在
        // （不是产品回归）——诚实 Skip，别让环境把断言判红。
        Assert.SkipWhen(
            ImpellerOffscreenRenderer.IsAvailable(out _),
            "本机离屏回读可用：本条钉的是回读不可用时的抛出路径（真机像素路径见 LaneDOffscreenReadbackTests）");
        var layer = new ImpellerOffscreenLayerImpl(new PixelSize(2, 2), Dpi96);
        using var layerScope = new DisposableLayer(layer);
        using var ctx = layer.CreateDrawingContext();
        ctx.Clear(Colors.Red);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var field = typeof(ImpellerOffscreenLayerImpl).GetField("_pins", flags);
        Assert.NotNull(field);
        var list = Assert.IsType<System.Collections.Generic.List<GCHandle>>(field!.GetValue(layer));
        var planted = GCHandle.Alloc(new byte[16], GCHandleType.Pinned);
        list.Add(planted);
        try
        {
            using var stream = new MemoryStream();
            Assert.Throws<NotSupportedException>(() => layer.Save(stream, null!)); // headless：回读不可用
            Assert.Single(list); // Robust：抛出路径也不碰 Lock 的 pin（基线：finally 清光）
        }
        finally
        {
            if (planted.IsAllocated)
                planted.Free();
            list.Clear();
        }
    }

    private sealed class DisposableLayer : IDisposable
    {
        private readonly ImpellerOffscreenLayerImpl _layer;

        public DisposableLayer(ImpellerOffscreenLayerImpl layer) => _layer = layer;

        public void Dispose() => _layer.Dispose();
    }

    [Fact]
    public void OversizedRtb_Save_ThrowsPointedLimit_NotOverflow()
    {
        // 5000x5000 = 25M px > MaxPixels(16M)。RTB 构造与绘制都不分配像素
        // （DL 记录式）——测试便宜；守卫必须在分配前触发。
        using var rtb = new CountingRtb(new PixelSize(5000, 5000));
        using var stream = new MemoryStream();
        var ex = Assert.Throws<NotSupportedException>(() => rtb.Impl.Save(stream, null!));
        Assert.True(ex.Message.Contains("超过回读上限", StringComparison.Ordinal));
        Assert.True(ex.Message.Contains("Save", StringComparison.Ordinal));
    }

    [Fact]
    public void OversizedRtb_Lock_ThrowsPointedLimit()
    {
        using var rtb = new CountingRtb(new PixelSize(5000, 5000));
        var ex = Assert.Throws<NotSupportedException>(() => rtb.Impl.Lock());
        Assert.True(ex.Message.Contains("超过回读上限", StringComparison.Ordinal));
    }

    [Fact]
    public void OversizedLayer_Save_ThrowsPointedLimit()
    {
        var layer = new ImpellerOffscreenLayerImpl(new PixelSize(5000, 5000), Dpi96);
        using var scope = new DisposableLayer(layer);
        // fix-2（2026-11-22）：绘制会话必须**先关闭**再 Save——DL 在
        // ImpellerDrawingContextImpl.Dispose 时才提交给层（基线的 `using var ctx`
        // 到用例结束才 Dispose），会话还开着时 Save 走"还没有绘制内容"守卫，
        // 产品行为是对的（绝不假装会话内容已就绪），是本用例没走到上限守卫。
        // 闭合会话与真实使用（绘制完成 → 合成器导出）同形，RTB 变体的
        // Redraw() 同款。
        using (var ctx = layer.CreateDrawingContext())
        {
            ctx.Clear(Colors.Red);
        }

        using var stream = new MemoryStream();
        var ex = Assert.Throws<NotSupportedException>(() => layer.Save(stream, null!));
        Assert.True(ex.Message.Contains("超过回读上限", StringComparison.Ordinal));
    }

    // ---- 失败预取票据的重试语义 ----------------------------------------------

    private static ImpellerOffscreenRenderer.ImpellerReadbackTicket FailedTicket()
    {
        // 直接构造"失败完成"形状的票据（internal required 成员经 IVT 可达；
        // PboSupport 全部假委托，Dispose 只碰 DeleteSync 桩）。
        var pbo = new ImpellerOffscreenRenderer.PboSupport
        {
            GenBuffers = (int n, out int buffers) => buffers = 1,
            DeleteBuffers = (int n, ref int buffers) => buffers = 0,
            BindBuffer = (_, _) => { },
            BufferData = (_, _, _, _) => { },
            MapBufferRange = (_, _, _, _) => IntPtr.Zero,
            UnmapBuffer = _ => (byte)1,
            FenceSync = (_, _) => IntPtr.Zero,
            ClientWaitSync = (_, _, _) => 0x911D, // WAIT_FAILED
            DeleteSync = _ => { },
            ReadPixels = (_, _, _, _, _, _, _) => { },
        };
        return new ImpellerOffscreenRenderer.ImpellerReadbackTicket
        {
            Pbo = pbo,
            Slot = 0,
            Buffer = 1,
            Fence = (IntPtr)0x42,
            Destination = new byte[2 * 2 * 4], // 全零——从未填充
            Width = 2,
            Height = 2,
            Completed = true,
            Failed = true,
        };
    }

    private static void PlantPendingTicket(ImpellerRenderTargetBitmapImpl rtb, ImpellerOffscreenRenderer.ImpellerReadbackTicket ticket)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ticketField = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pendingTicket", flags);
        var versionField = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pendingTicketVersion", flags);
        Assert.NotNull(ticketField);
        Assert.NotNull(versionField);
        var version = (int)typeof(ImpellerRenderTargetBitmapImpl).GetProperty("Version", BindingFlags.Instance | BindingFlags.Public)!.GetValue(rtb)!;
        ticketField!.SetValue(rtb, ticket);
        versionField!.SetValue(rtb, version);
    }

    [Fact]
    public void FailedPendingTicket_FirstSaveThrows_DropsTicket_RetryRerenders()
    {
        using var rtb = new CountingRtb(new PixelSize(2, 2));
        using (var failed = FailedTicket())
        {
            PlantPendingTicket(rtb.Impl, failed);

            // 第一次 Save：CompleteReadback 对 Failed 票据返回 false → 点名异常。
            using var stream1 = new MemoryStream();
            var ex = Assert.Throws<NotSupportedException>(() => rtb.Impl.Save(stream1, null!));
            Assert.True(ex.Message.Contains("不可用", StringComparison.Ordinal));
        }

        // 票据已被丢弃（否则第二次 Save 又撞同一个 Failed 票据 / 或基线吞成黑图）。
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ticketField = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pendingTicket", flags);
        Assert.Null(ticketField!.GetValue(rtb.Impl));

        // 第二次 Save：同步重渲染成功，内容是假渲染器的真像素（不是全零）。
        using var stream2 = new MemoryStream();
        rtb.Impl.Save(stream2, null!);
        Assert.Equal(1, rtb.Readbacks);
        var png = stream2.ToArray();
        Assert.True(png.Length > 8);
    }

    [Fact]
    public void FailedPendingTicket_BlackImageNeverEscapesAsSuccess()
    {
        // 直接对着 CompleteReadback 的契约钉：Failed+Completed 的票据永远
        // 不许返回 true（与 RobustOffscreenTicketStateTests 呼应，但从
        // "RTB 会把它当像素"的角度再钉一次——基线这里会成功返回黑图）。
        using var ticket = FailedTicket();
        Assert.False(ImpellerOffscreenRenderer.CompleteReadback(ticket, out var reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    // ---- X-3 决策（2026-11-21）：预取接缝 = benchmark/test-only ----------------

    [Fact]
    public void PrefetchSeal_IsBenchmarkOnly_DecisionRecordedAndCounted()
    {
        // 空内容 RTB（从未 CreateDrawingContext）→ TryPrefetchPixels 在第一条
        // 守卫就返回 false，**零 GL/EGL 触碰**——headless CI 与 GPU 机器同样
        // 确定（这条不依赖 IsAvailable 门控）。
        using var rtb = new ImpellerRenderTargetBitmapImpl(new PixelSize(2, 2), Dpi96);
        var before = ImpellerRenderTargetBitmapImpl.PrefetchInvocations;

        Assert.False(rtb.TryPrefetchPixels());

        // 调用被计数（可观测面），一次性决策诊断已进 ProbeLog。
        Assert.Equal(before + 1, ImpellerRenderTargetBitmapImpl.PrefetchInvocations);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            line => line.Contains("production-unwired", StringComparison.Ordinal));

        // 决策原文必须把两条风险说出口（离屏锁耦合 + redraw-without-save 的
        // 每版本缓冲）——将来若有人接线，得先推翻这份记录。
        Assert.True(ImpellerRenderTargetBitmapImpl.PrefetchWiringDecision.Contains("offscreen lock", StringComparison.Ordinal));
        Assert.True(ImpellerRenderTargetBitmapImpl.PrefetchWiringDecision.Contains("redraw-without-save", StringComparison.Ordinal));
        Assert.True(ImpellerRenderTargetBitmapImpl.PrefetchWiringDecision.Contains("explicitly", StringComparison.Ordinal));
    }
}
