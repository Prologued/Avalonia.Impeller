using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L84（2026-12-17 车道 L84-impeller-2）——离屏租约生命周期**对偶**门禁。
//
// 对齐对象：P0FrameLeaseIdempotencyTests（2026-11-18 渲染后端冒烟抓到的真 P0：
// 帧租约二次 Dispose 打穿 EGL 会话 → 渲染循环永久停摆 + 14 MB/s 日志风暴）。
// 那批只钉了**窗口帧租约**（ImpellerFrame）；本文件把同一纪律补到离屏这一侧
// 的三个租约对象上——它们各自的"owner 死亡 / 幂等 / 双重释放"半边此前无人钉：
//
//   租约对象                        Begin/取得侧           归还侧（本文件钉的半边）
//   ─────────────────────────────  ─────────────────────  ─────────────────────────────
//   ① RTB._pendingTicket           TryPrefetchPixels       RTB.Dispose 必须代为归还
//     （D-1 异步回读票据）          （benchmark/test-only）  （owner 死亡不还租约 = fence
//                                                      悬挂 + 槽位僵尸登记）；
//                                                      RTB 双重 Dispose 只还一次
//                                                      （ImpellerFrame 同款对偶）；
//                                                      Version 前进时旧票据必须在
//                                                      下一次像素读取时归还（不是泄漏）
//   ② ImpellerReadbackTicket       CompleteReadback        已完成票据的 Dispose 必须
//     （票据本身）                  的 finally 删 fence     **零触碰**——fence 已删过，
//                                                      二次 DeleteSync 就是 P0 形状
//                                                      （"第二次不透传到平台会话"）
//   ③ RecordingScope               TryBeginRecording       Dispose 幂等（GL current 只
//     （录制借出：Gate+GL current）  借出，DrawingContext    还原一次）；跨线程 Dispose
//                                   Dispose 时释放          被**点名**进 ProbeLog 而不是
//                                                      上抛；失败的 Monitor.Exit
//                                                      不得把 Gate 放掉
//   ④ ImpellerFramebuffer（Lock 帧）Lock() 钉私有副本      双重 Dispose 只解一次 pin
//                                                      （回调幂等 + _pins 先摘账再
//                                                      Free，fix-2 2026-11-22）
//
// 全部纯 CPU（假 PboSupport / 反射构造私有 RecordingScope / 反射数 _pins），
// 零 GL、零 EGL——与 P0FrameLeaseIdempotencyTests 的 StrictSession 同一纪律：
// 钉**对外可观察的契约**（fence 只删一次 / 槽位注销 / 诊断点名），不钉实现。
// 真 GL 路径的像素语义归 LaneDOffscreenReadbackTests / FixTests（真机 skip 门）。
// ============================================================================

public sealed class OffscreenLeaseLifecycleTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    // ------------------------------------------------------------------
    // 假件：可数 DeleteSync 的 PboSupport（fence 删除次数 = 租约归还的证人）
    // ------------------------------------------------------------------

    private sealed class CountingPbo
    {
        public int DeleteSyncCalls;

        public ImpellerOffscreenRenderer.PboSupport Build() => new()
        {
            GenBuffers = (int n, out int buffers) => buffers = 1,
            DeleteBuffers = (int n, ref int buffers) => buffers = 0,
            BindBuffer = (_, _) => { },
            BufferData = (_, _, _, _) => { },
            MapBufferRange = (_, _, _, _) => IntPtr.Zero,
            UnmapBuffer = _ => (byte)1,
            FenceSync = (_, _) => IntPtr.Zero,
            ClientWaitSync = (_, _, _) => 0x911A, // ALREADY_SIGNALED
            DeleteSync = _ => DeleteSyncCalls++,
            ReadPixels = (_, _, _, _, _, _, _) => { },
        };
    }

    /// <summary>一张"在飞"（未完成）票据，槽位已登记——TryBeginReadback 返回后
    /// RTB 持有它的真实形状（internal required 成员经 IVT 构造，假委托零 GL）。</summary>
    private static ImpellerOffscreenRenderer.ImpellerReadbackTicket InFlightTicket(
        ImpellerOffscreenRenderer.PboSupport pbo, int slot = 1)
    {
        var ticket = new ImpellerOffscreenRenderer.ImpellerReadbackTicket
        {
            Pbo = pbo,
            Slot = slot,
            Buffer = 1,
            Fence = (IntPtr)0x42,
            Destination = new byte[2 * 2 * 4],
            Width = 2,
            Height = 2,
        };
        pbo.Outstanding[slot] = ticket;
        return ticket;
    }

    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>把票据种进 RTB 的 _pendingTicket/_pendingTicketVersion（当前
    /// Version 对齐 = "在飞且属于当前内容"的形状）。RobustRtbLifecycleAndFailureTests
    /// 的 PlantPendingTicket 同款手法，这里自持一份（判据不同：租约归还语义）。</summary>
    private static void PlantPendingTicket(
        ImpellerRenderTargetBitmapImpl rtb, ImpellerOffscreenRenderer.ImpellerReadbackTicket ticket)
    {
        var ticketField = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pendingTicket", InstanceFlags);
        var versionField = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pendingTicketVersion", InstanceFlags);
        Assert.NotNull(ticketField);
        Assert.NotNull(versionField);
        var version = (int)typeof(ImpellerRenderTargetBitmapImpl)
            .GetProperty("Version", BindingFlags.Instance | BindingFlags.Public)!.GetValue(rtb)!;
        ticketField!.SetValue(rtb, ticket);
        versionField!.SetValue(rtb, version);
    }

    private static ImpellerOffscreenRenderer.ImpellerReadbackTicket? ReadPendingTicket(
        ImpellerRenderTargetBitmapImpl rtb)
        => (ImpellerOffscreenRenderer.ImpellerReadbackTicket?)typeof(ImpellerRenderTargetBitmapImpl)
            .GetField("_pendingTicket", InstanceFlags)!.GetValue(rtb);

    /// <summary>带计数假渲染器的 RTB（Redraw 一次让 Version > 0 且 DL 在账）。</summary>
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
            using var ctx = Impl.CreateDrawingContext();
            ctx.Clear(Colors.Red);
        }

        public void Redraw()
        {
            using var ctx = Impl.CreateDrawingContext();
            ctx.Clear(Colors.Blue);
        }

        public void Dispose() => Impl.Dispose();
    }

    // ------------------------------------------------------------------
    // ① RTB owner 死亡必须归还票据租约
    // ------------------------------------------------------------------

    [Fact]
    public void RtbDispose_DisposesInFlightTicket_FenceDeletedOnce_SlotDeregistered()
    {
        var pbo = new CountingPbo();
        var support = pbo.Build();
        using var rtb = new CountingRtb(new PixelSize(2, 2));
        PlantPendingTicket(rtb.Impl, InFlightTicket(support));

        rtb.Impl.Dispose(); // owner 死亡：RTB.Dispose 必须代为归还

        Assert.Equal(1, pbo.DeleteSyncCalls);       // fence 删了恰一次（悬挂 = 泄漏；两次 = 双删）
        Assert.Null(support.Outstanding[1]);        // 槽位僵尸登记被摘
        Assert.Null(ReadPendingTicket(rtb.Impl));   // RTB 账上不再有票据
    }

    [Fact]
    public void RtbDispose_Twice_TicketLeaseReturnedExactlyOnce()
    {
        // P0FrameLeaseIdempotencyTests 的直接对偶：呈现回调 Dispose 过一次后，
        // owner 的防御性二次 Dispose 绝不能把同一份租约再还一遍（二次 DeleteSync
        // 打到已删除的 sync 对象 = 真机上的 P0 形状）。
        var pbo = new CountingPbo();
        var support = pbo.Build();
        using var rtb = new CountingRtb(new PixelSize(2, 2));
        PlantPendingTicket(rtb.Impl, InFlightTicket(support));

        rtb.Impl.Dispose();
        rtb.Impl.Dispose(); // 第二次：票据字段已清 → 不得再碰 fence

        Assert.Equal(1, pbo.DeleteSyncCalls);
    }

    [Fact]
    public void VersionAdvance_StaleTicket_IsReturned_OnNextPixelRead_NotLeaked()
    {
        var pbo = new CountingPbo();
        var support = pbo.Build();
        using var rtb = new CountingRtb(new PixelSize(2, 2));
        var stale = InFlightTicket(support);
        PlantPendingTicket(rtb.Impl, stale); // 在飞票据对齐当前 Version

        rtb.Redraw(); // Version 前进：票据的像素属于旧内容（作废，但不许泄漏）

        using var stream = new MemoryStream();
        rtb.Impl.Save(stream, null!); // 读取像素：else 分支必须先归还旧票据

        Assert.Equal(1, pbo.DeleteSyncCalls);     // 旧 fence 归还了
        Assert.Null(support.Outstanding[1]);      // 槽位登记摘了
        Assert.Null(ReadPendingTicket(rtb.Impl)); // 字段清了（不是"下次再说"）
        Assert.Equal(1, rtb.Readbacks);           // 且真的走了同步重渲染（不是吃旧票）
        Assert.True(stream.ToArray().Length > 8); // Save 产出真 PNG
    }

    // ------------------------------------------------------------------
    // ② 已完成票据的 Dispose = 零触碰（fence 已被 CompleteTicket 的 finally 删过）
    // ------------------------------------------------------------------

    [Fact]
    public void DisposeOfCompletedTicket_IsAFenceNoOp_LikeTheFrameLeaseSecondDispose()
    {
        // P0 判据的票据侧对偶："Dispose 必须幂等、native 资源只释放一次"。
        // 成功完成的票据 fence 已删（CompleteTicket finally）、槽位已注销——
        // 它的 Dispose 是纯登记 no-op。谁把 early-return 拆了，这里就红。
        var pbo = new CountingPbo();
        var support = pbo.Build();
        // 预完成票据（无 PBO 机器 Begin 内同步完成的真实产物形状：Slot=-1、
        // Fence=Zero、Completed=true）。
        var precompleted = new ImpellerOffscreenRenderer.ImpellerReadbackTicket
        {
            Pbo = support,
            Slot = -1,
            Buffer = -1,
            Fence = IntPtr.Zero,
            Destination = new byte[2 * 2 * 4],
            Width = 2,
            Height = 2,
            Completed = true,
        };

        precompleted.Dispose();
        precompleted.Dispose(); // 双重归还也不得透传

        Assert.Equal(0, pbo.DeleteSyncCalls);
    }

    // ------------------------------------------------------------------
    // ③ RecordingScope（录制借出租约）：幂等 + 跨线程点名 + Gate 不被放掉
    // ------------------------------------------------------------------

    private static readonly Type? RecordingScopeType =
        typeof(ImpellerOffscreenRenderer).GetNestedType("RecordingScope", BindingFlags.NonPublic);

    private static IDisposable NewScope(object gate, IDisposable current)
    {
        Assert.NotNull(RecordingScopeType); // 类改名/移走时点名，而不是静默跳过
        return (IDisposable)Activator.CreateInstance(
            RecordingScopeType!,
            BindingFlags.CreateInstance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, args: new object[] { gate, current }, culture: null)!;
    }

    private sealed class CountingCurrent : IDisposable
    {
        public int DisposeCount;
        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public void RecordingScope_DisposeIsIdempotent_GlCurrentRestoredExactlyOnce()
    {
        // TryBeginRecording 借出 Gate + GL current；DrawingContext Dispose 可能被
        // 防御路径调两次——current 只还原一次（多退一次 Monitor = 11-18b P0 的
        // 另一半形状）。
        var gate = new object();
        var current = new CountingCurrent();
        Monitor.Enter(gate); // 模拟 TryBeginRecording 持有 Gate
        try
        {
            var scope = NewScope(gate, current);
            scope.Dispose(); // 同一线程：Gate 恰归还一次
            scope.Dispose(); // 幂等：不得再 Exit

            Assert.Equal(1, current.DisposeCount);
            // 恰归还一次：归属线程手上已无锁（一次都没 Exit 时这里为 true）。
            Assert.False(Monitor.IsEntered(gate));
        }
        finally
        {
            // 只在 scope 未归还时兜底——正常路径不会二次 Exit。
            if (Monitor.IsEntered(gate))
                Monitor.Exit(gate);
        }
    }

    [Fact]
    public void RecordingScope_CrossThreadDispose_IsNamedInDiagnostics_GateNotReleased()
    {
        // 跨线程收尾是调用方 bug：Dispose 必须**点名**进 ProbeLog（Gate 归属
        // 线程仍持有、后续该线程可重入），而不是抛 SynchronizationLockException
        // 把渲染循环打停（11-18b 真实症状的传播形状）。
        Assert.NotNull(RecordingScopeType);
        var gate = new object();
        var current = new CountingCurrent();
        Monitor.Enter(gate); // 归属线程持有（Enter 恰一次，Exit 也恰一次）
        try
        {
            var scope = NewScope(gate, current);
            Exception? escaped = null;
            var worker = new System.Threading.Thread(() =>
            {
                try { scope.Dispose(); }
                catch (Exception ex) { escaped = ex; }
            });
            worker.Start();
            worker.Join();

            Assert.Null(escaped); // 点名，不上抛
            Assert.Equal(1, current.DisposeCount); // try 半边照常执行（GL current 已还原）
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                line => line.Contains("disposed on a different thread", StringComparison.Ordinal)
                        && line.Contains("Gate remains held", StringComparison.Ordinal));

            // 关键对偶：worker 那次失败的 Monitor.Exit 不得把 Gate 放掉——
            // 归属线程此刻仍持有它。
            Assert.True(Monitor.IsEntered(gate),
                "worker 的失败 Monitor.Exit 不得把 Gate 放掉（归属线程必须仍持有）");

            // L291：跨线程失败不得把租约闩死。归属线程再 Dispose 必须真正归还
            // Gate（旧实现里 dispose-once 闩已置位，这次 Dispose 是 no-op，
            // Gate 永久持有 = 进程内所有离屏工作死锁）。断言失败时 finally 兜底
            // 释放，不让一条红用例把锁留给后续用例。
            scope.Dispose();
            Assert.False(Monitor.IsEntered(gate), "归属线程再 Dispose 后 Gate 必须已归还（闩不得被跨线程失败闩死）");
            Assert.Equal(1, current.DisposeCount); // _current 已置空：不得二次还原
        }
        finally
        {
            // 兜底：只在 Gate 仍被本线程持有时归还（正常路径已由 scope 归还）。
            if (Monitor.IsEntered(gate))
                Monitor.Exit(gate);
        }
    }

    // ------------------------------------------------------------------
    // ④ Lock 帧租约：双重 Dispose 只解一次 pin（先摘账再 Free，fix-2 形状）
    // ------------------------------------------------------------------

    private static int PinCount(ImpellerRenderTargetBitmapImpl rtb)
    {
        var field = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pins", InstanceFlags);
        Assert.NotNull(field);
        var list = Assert.IsType<System.Collections.Generic.List<GCHandle>>(field!.GetValue(rtb));
        return list.Count;
    }

    [Fact]
    public void LockFrame_DoubleDispose_PinLedgerStaysClean_NoDoubleFree()
    {
        // 帧租约（ImpellerFramebuffer）自身幂等（回调置空）+ RTB 侧先摘账再
        // Free——双重 Dispose 必须是干净的 no-op：账上 0 条、GCHandle 不被
        // Free 第二次（第二次 Free 已释放的句柄 = 运行时点名抛）。
        using var rtb = new CountingRtb(new PixelSize(2, 2));
        var frame = rtb.Impl.Lock();
        Assert.Equal(1, PinCount(rtb.Impl));

        frame.Dispose();
        frame.Dispose(); // 幂等对偶

        Assert.Equal(0, PinCount(rtb.Impl));
    }
}
