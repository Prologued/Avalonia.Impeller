using System.Runtime.Serialization;
using Avalonia;
using Avalonia.Impeller.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// P0 回归门禁（2026-11-18 渲染后端功能冒烟批次）：帧租约必须能被重复 Dispose。
//
// 真实症状（真机 DASHSTUDIO_RENDERER=impeller，AMD/ANGLE）：
//   第 1 帧画出来了（frame-drawn 标记可见），之后每一帧都在
//   `ImpellerWindowRenderTarget.CreateDrawingContext` 里抛
//     System.Threading.SynchronizationLockException:
//     Object synchronization method was called from an unsynchronized block of code.
//       at Avalonia.OpenGL.Egl.EglPlatformSurfaceRenderTargetBase.Session.Dispose()
//       at Avalonia.Impeller.Platform.ImpellerFrame.Dispose()
//   DefaultRenderLoop 吞掉异常后窗口再也不重绘（像素在 8/16/30 秒三次采样
//   完全一致），同时 renderer-trace.log 以约 14 MB/秒增长（2 分钟 1.4 GB）。
//
// 成因是**两个**缺陷叠加，缺一都能复现：
//   1. 呈现回调 Dispose 掉 frame 之后，ImpellerWindowRenderTarget._frame 仍指向它；
//      下一帧的"旧租约"防御分支于是二次 Dispose 同一个 EGL 会话
//      （Avalonia 的 Session.Dispose 是一次 Monitor.Exit，二次调用必抛）。
//   2. ImpellerFrame.Dispose 本身不幂等——它没有防护，第二次调用直接透传到
//      平台会话。
//
// 这里钉的是对外可观察的契约（Dispose 必须幂等、native surface 只释放一次），
// 不钉具体实现：把"呈现后清空 _frame"改回别的正确写法，这些用例照样绿。
// 真实 GL 路径在 headless 上跑不了（见 R2PresentationLifecycleTests 的说明），
// 所以用假的平台会话把"二次 Dispose 会抛"这条平台事实代入。
// ============================================================================

public class P0FrameLeaseIdempotencyTests
{
    /// <summary>假的平台会话：完全模仿 Avalonia EGL 会话的可观察行为——
    /// 第一次 Dispose 正常收尾，第二次抛 SynchronizationLockException
    /// （真实实现是一次 Monitor.Exit）。用真的异常类型，让"有人把它降级成
    /// 静默忽略"这种修法不会意外通过。</summary>
    private sealed class StrictSession : IDisposable
    {
        private readonly object _gate = new();
        private int _disposeCount;

        public int DisposeCount => _disposeCount;
        public bool Monitoring { get; private set; } = true;

        public void Dispose()
        {
            _disposeCount++;
            if (!Monitoring)
                throw new SynchronizationLockException(
                    "Object synchronization method was called from an unsynchronized block of code.");
            Monitoring = false; // Monitor.Exit 之后再 Exit 就会抛
        }
    }

    private static ImpellerFrame NewFrame(IDisposable session) =>
        new(
            (ImpellerSurface)FormatterServices.GetUninitializedObject(typeof(ImpellerSurface)),
            new PixelSize(3840, 2088),
            scaling: 1.5,
            isYFlipped: true,
            platformSession: session);

    private static ImpellerFrame NewFrame(StrictSession session) =>
        new(
            (ImpellerSurface)FormatterServices.GetUninitializedObject(typeof(ImpellerSurface)),
            new PixelSize(3840, 2088),
            scaling: 1.5,
            isYFlipped: true,
            platformSession: session);

    [Fact]
    public void Frame_DisposeIsIdempotent_SecondCallDoesNotReachTheSession()
    {
        // 回归本体：呈现回调 Dispose 过一次之后，渲染目标以"旧租约"为由再
        // Dispose 一次。第二次必须是 no-op，而不是把 Monitor.Exit 再打一遍。
        var session = new StrictSession();
        var frame = NewFrame(session);

        frame.Dispose();
        Assert.Equal(1, session.DisposeCount);

        // 第二次调用：修复前这里抛 SynchronizationLockException。
        frame.Dispose();
        Assert.Equal(1, session.DisposeCount); // 没有透传到平台会话
    }

    [Fact]
    public void Frame_DisposeIsIdempotent_AcrossManyCalls()
    {
        // 防御分支每帧都可能触发（渲染循环连续几张 drawing context 没被
        // 释放时会被反复调），幂等性不能只是"两次没事"。
        var session = new StrictSession();
        var frame = NewFrame(session);
        for (int i = 0; i < 10; i++)
            frame.Dispose();
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public void Frame_SurfaceAccess_AfterDispose_ThrowsObjectDisposed()
    {
        // 幂等不等于"看起来还能用"：Dispose 之后访问 Surface 必须明确报
        // ObjectDisposedException，而不是把一个已死的 native 句柄递出去。
        var frame = NewFrame(new StrictSession());
        frame.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = frame.Surface);
    }

    /// <summary>会话 Dispose 抛异常（swap 失败）的替身。</summary>
    private sealed class ThrowingSession : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("swap failed");
    }

    [Fact]
    public void Frame_PresentSucceeded_OnlyAfterTheSessionCompleted()
    {
        // L335：窗口渲染目标靠这个标志决定"租约是否真的归还"与"是否采样
        // 帧统计"——未 Dispose 时不得预支成功，成功一次后幂等调用保持。
        var frame = NewFrame(new StrictSession());
        Assert.False(frame.PresentSucceeded);
        frame.Dispose();
        Assert.True(frame.PresentSucceeded);
        frame.Dispose(); // 幂等 no-op：取值保持
        Assert.True(frame.PresentSucceeded);
    }

    [Fact]
    public void Frame_PresentSucceeded_StaysFalse_WhenTheSessionThrows()
    {
        // 会话 swap 抛异常 = present 失败：标志必须保持 false，否则失败帧
        // 会被记成"已呈现"并进入帧统计（与 Vulkan 0 返回同一个形状）。
        var frame = NewFrame(new ThrowingSession());
        Assert.Throws<InvalidOperationException>(() => frame.Dispose());
        Assert.False(frame.PresentSucceeded);
    }
}
