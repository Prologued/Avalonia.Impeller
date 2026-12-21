using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Robust（2026-11-21，健壮性车道）——离屏回读票据状态机（纯 CPU）。
//
// 这组测试钉的是 D-1 PBO 回读的**失败路径状态机**，全部用假委托注入，零 GL、
// 零 EGL（headless 可跑；真机 GL 序列见报告的"待真机验证"栏）：
//
//   * 失败完成的票据（Failed=true）再 CompleteReadback 必须返回 false——
//     基线对"已完成的票据"无条件幂等成功，失败票据的 Destination 从未填充，
//     返回 true 等于把全零黑图当渲染结果（RTB 像素缓存路径曾会吃进这个谎）；
//   * 成功完成的票据幂等 true 保持不变（不因修复误伤正常路径）；
//   * WaitFence 的三态：立即 signaled 返回 / WAIT_FAILED 抛 / **永不 signaled
//     在硬帽（≈60s 片数）处抛**——基线在 2s 礼貌期后无限等待，设备丢失
//     （TDR/拔显卡/VM 恢复）时 fence 永不 signaled，Save/Lock 挂死调用线程。
//     硬帽不存在时这条测试会挂到 xUnit 超时，而不是安静通过；
//   * 票据 Dispose 幂等且注销槽位登记（租约归还纪律）。
// ============================================================================

public sealed class RobustOffscreenTicketStateTests
{
    // 与 ImpellerOffscreenRenderer 私有常量一致的 GL 结果码（spec 值，测试侧
    // 字面量钉住：万一产品侧常量被误改，这里的语义仍然由 spec 决定）。
    private const int GlAlreadySignaled = 0x911A;
    private const int GlTimeoutExpired = 0x911B;
    private const int GlConditionSatisfied = 0x911C;
    private const int GlWaitFailed = 0x911D;

    private static ImpellerOffscreenRenderer.PboSupport StubPbo() => new()
    {
        GenBuffers = (int n, out int buffers) => buffers = 1,
        DeleteBuffers = (int n, ref int buffers) => buffers = 0,
        BindBuffer = (_, _) => { },
        BufferData = (_, _, _, _) => { },
        MapBufferRange = (_, _, _, _) => IntPtr.Zero,
        UnmapBuffer = _ => (byte)1,
        FenceSync = (_, _) => IntPtr.Zero,
        ClientWaitSync = (_, _, _) => GlAlreadySignaled,
        DeleteSync = _ => { },
        ReadPixels = (_, _, _, _, _, _, _) => { },
    };

    /// <summary>PboSupport 假件：可数 DeleteSync 调用（票据 Dispose 的租约归还）。</summary>
    private sealed class CountingPbo
    {
        public int DeleteSyncCalls;
        public Func<IntPtr, int, ulong, int> Wait = (_, _, _) => GlAlreadySignaled;

        public ImpellerOffscreenRenderer.PboSupport Build() => new()
        {
            GenBuffers = (int n, out int buffers) => buffers = 1,
            DeleteBuffers = (int n, ref int buffers) => buffers = 0,
            BindBuffer = (_, _) => { },
            BufferData = (_, _, _, _) => { },
            MapBufferRange = (_, _, _, _) => IntPtr.Zero,
            UnmapBuffer = _ => (byte)1,
            FenceSync = (_, _) => IntPtr.Zero,
            ClientWaitSync = (f, flags, t) => Wait(f, flags, t),
            DeleteSync = _ => DeleteSyncCalls++,
            ReadPixels = (_, _, _, _, _, _, _) => { },
        };
    }

    private static ImpellerOffscreenRenderer.ImpellerReadbackTicket Ticket(
        ImpellerOffscreenRenderer.PboSupport pbo,
        int slot = 0,
        bool completed = false,
        bool failed = false) => new()
    {
        Pbo = pbo,
        Slot = slot,
        Buffer = 1,
        Fence = (IntPtr)0x42,
        Destination = new byte[16],
        Width = 2,
        Height = 2,
        Completed = completed,
        Failed = failed,
    };

    [Fact]
    public void CompleteReadback_FailedCompletedTicket_ReturnsFalse_WithReason()
    {
        using var ticket = Ticket(StubPbo(), completed: true, failed: true);
        var ok = ImpellerOffscreenRenderer.CompleteReadback(ticket, out var reason);
        Assert.False(ok);
        Assert.True(reason.Contains("回读曾失败", StringComparison.Ordinal));
        Assert.True(reason.Contains("Destination", StringComparison.Ordinal));
    }

    [Fact]
    public void CompleteReadback_SuccessfullyCompletedTicket_StaysIdempotentTrue()
    {
        using var ticket = Ticket(StubPbo(), completed: true, failed: false);
        Assert.True(ImpellerOffscreenRenderer.CompleteReadback(ticket, out _));
        Assert.True(ImpellerOffscreenRenderer.CompleteReadback(ticket, out _)); // 幂等
    }

    [Fact]
    public void WaitFence_AlreadySignaled_ReturnsImmediately()
    {
        // 显式判据（此前只有隐式"不抛"）：
        //   ① 恰好一次等待调用——signal 已满足就返回，不进轮询；
        //   ② 首片带 FLUSH_COMMANDS（0x1）且 timeout 是 1ms 礼貌片——
        //      入口参数被钉住（不是无限等）；
        //   ③ 全程有界：立即返回的墙钟上界（宽松 5s，只排除"挂住"，
        //      不度量性能）。
        var calls = 0;
        var flags = new List<int>();
        var timeouts = new List<ulong>();
        var pbo = new CountingPbo
        {
            Wait = (_, f, t) =>
            {
                calls++;
                flags.Add(f);
                timeouts.Add(t);
                return GlAlreadySignaled;
            },
        };

        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        ImpellerOffscreenRenderer.WaitFence(pbo.Build(), (IntPtr)1);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);

        Assert.Equal(1, calls);
        Assert.Single(flags);
        Assert.Equal(1, flags[0]);              // GL_SYNC_FLUSH_COMMANDS_BIT
        Assert.Single(timeouts);
        Assert.Equal(1_000_000UL, timeouts[0]); // 1ms 礼貌片
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"elapsed={elapsed}");
    }

    [Fact]
    public void AbandonedInFlightTicket_IsNeverReportedAsSuccessfulCompletion()
    {
        // 放弃（未完成就 Dispose）的票据：Destination 从未填充。CompleteReadback
        // 若把它当"已完成且未失败"返回 true，调用方会把未定义缓冲当像素上抛
        // （与 Failed 票据同一个黑图形状，只是失败换成了放弃）。
        var pbo = new CountingPbo();
        var ticket = Ticket(pbo.Build(), slot: 1);
        ticket.Dispose(); // 放弃：没有等 fence / map / 拷贝

        Assert.False(ImpellerOffscreenRenderer.CompleteReadback(ticket, out var reason));
        Assert.True(reason.Contains("放弃", StringComparison.Ordinal));
        Assert.Equal(1, pbo.DeleteSyncCalls); // 放弃时 fence 已删除
    }

    [Fact]
    public void WaitFence_ConditionSatisfied_AfterOneTimeout_Returns()
    {
        var calls = 0;
        var pbo = new CountingPbo
        {
            Wait = (_, _, _) => ++calls == 1 ? GlTimeoutExpired : GlConditionSatisfied,
        };
        ImpellerOffscreenRenderer.WaitFence(pbo.Build(), (IntPtr)1);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void WaitFence_WaitFailed_ThrowsPointed()
    {
        var pbo = new CountingPbo { Wait = (_, _, _) => GlWaitFailed };
        var ex = Assert.Throws<InvalidOperationException>(
            () => ImpellerOffscreenRenderer.WaitFence(pbo.Build(), (IntPtr)1));
        Assert.True(ex.Message.Contains("WAIT_FAILED", StringComparison.Ordinal));
    }

    [Fact]
    public void WaitFence_NeverSignaled_HitsHardCapInsteadOfHangingForever()
    {
        // 设备丢失形状：fence 永远 TIMEOUT_EXPIRED。基线（2s 礼貌期后无限等）
        // 在这条测试下会挂到测试超时；修复后必须在硬帽处抛点名的异常。
        var slices = 0;
        var pbo = new CountingPbo { Wait = (_, _, _) => { slices++; return GlTimeoutExpired; } };
        var ex = Assert.Throws<InvalidOperationException>(
            () => ImpellerOffscreenRenderer.WaitFence(pbo.Build(), (IntPtr)1));
        Assert.True(ex.Message.Contains("glClientWaitSync", StringComparison.Ordinal));
        Assert.True(ex.Message.Contains("设备丢失", StringComparison.Ordinal));
        // 轮询确实跑了很多片（而不是第一片就抛）——证明上限语义是"长等待后放弃"。
        Assert.True(slices >= 1000, $"slices={slices}");
        // 且不超过硬帽 + 1（防上限本身被改没边界）。
        Assert.InRange(slices, 1000, 61000);
    }

    [Fact]
    public void TicketDispose_UnregistersSlot_AndIsIdempotent()
    {
        var pbo = new CountingPbo();
        var support = pbo.Build();
        var ticket = Ticket(support, slot: 1);
        support.Outstanding[1] = ticket;

        ticket.Dispose();
        Assert.Null(support.Outstanding[1]);
        Assert.Equal(1, pbo.DeleteSyncCalls); // fence 删了一次

        ticket.Dispose(); // 幂等：不再删 fence
        Assert.Equal(1, pbo.DeleteSyncCalls);
    }

    [Fact]
    public void TicketDispose_LeavesUnrelatedSlotRegistrationAlone()
    {
        var support = new CountingPbo().Build();
        var other = Ticket(support, slot: 0);
        support.Outstanding[0] = other;

        var mine = Ticket(support, slot: 1);
        support.Outstanding[1] = mine;

        mine.Dispose();
        Assert.NotNull(support.Outstanding[0]); // 只摘自己的登记
        Assert.Null(support.Outstanding[1]);
    }
}
