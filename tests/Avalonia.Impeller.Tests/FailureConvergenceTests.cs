using Avalonia;
using Avalonia.Impeller.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L152（2026-12-17 车道 L152-impeller-3）——失败收敛门禁（只写不跑）。
//
// 对齐对象：L119 报告 §「残留缺口」的前两条，本轮把它们收口成可测契约：
//
//   ① 离屏上下文丢失后无重探
//      → ImpellerOffscreenRenderer 的有界账本（ContextReprobeLedger）：
//        前 MaxAttempts 次失败允许重建，再失败即标记放弃；EnsureState 对
//        放弃标记直接报因、不再碰 EGL；一次成功渲染清零计数。
//        纯逻辑 + 一条"预置放弃标记后 IsAvailable 不碰 EGL 就拒绝"的取证。
//   ② present 回调异常未收敛
//      → ImpellerDrawingContextImpl.Dispose 的 finally 化：回调抛异常时
//        builder 与录制作用域（GL current/离屏锁）仍被释放，异常原样上抛
//        （窗口侧再收敛成 compositor 捕获的 RenderTargetNotReadyException）。
//
// 全部零 GL、零 EGL、零 GPU：[Collection("Impeller Gpu Serial")] 只为与
// 进程唯一的离屏静态栈串行（预置/复位账本不与其他离屏用例并发）。
// ============================================================================

[Collection("Impeller Gpu Serial")]
public sealed class FailureConvergenceTests
{
    // ------------------------------------------------------------------
    // ① 有界重探账本
    // ------------------------------------------------------------------

    [Fact]
    public void Reprobe_Ledger_Allows_MaxAttempts_Then_Marks_GaveUp()
    {
        var ledger = new ImpellerOffscreenRenderer.ContextReprobeLedger();

        for (var i = 1; i <= ImpellerOffscreenRenderer.ContextReprobeLedger.MaxAttempts; i++)
        {
            Assert.True(ledger.OnFailure($"boom-{i}"), $"第 {i} 次失败仍应允许重探");
            Assert.False(ledger.IsGaveUp);
            Assert.Equal(i, ledger.Attempts);
        }

        Assert.False(ledger.OnFailure("boom-final"));
        Assert.True(ledger.IsGaveUp);
        var reason = Assert.IsType<string>(ledger.GaveUpReason);
        Assert.Contains("重探上限", reason);
        Assert.Contains("boom-final", reason);

        // 放弃是终局：再记失败也不更长出新理由、不会重新允许重探。
        Assert.False(ledger.OnFailure("boom-again"));
        Assert.Equal(reason, ledger.GaveUpReason);
    }

    [Fact]
    public void Reprobe_Ledger_Success_Resets_Attempts_But_Never_Clears_GaveUp()
    {
        var ledger = new ImpellerOffscreenRenderer.ContextReprobeLedger();
        Assert.True(ledger.OnFailure("first"));
        Assert.Equal(1, ledger.Attempts);

        ledger.OnSuccess();
        Assert.Equal(0, ledger.Attempts);
        Assert.False(ledger.IsGaveUp);

        for (var i = 0; i <= ImpellerOffscreenRenderer.ContextReprobeLedger.MaxAttempts; i++)
            ledger.OnFailure($"exhaust-{i}");
        Assert.True(ledger.IsGaveUp);

        ledger.OnSuccess();
        Assert.True(ledger.IsGaveUp); // 终局标记不因"成功"回滚
    }

    [Fact]
    public void Reprobe_Ledger_Reset_Clears_Attempts_And_GaveUp()
    {
        var ledger = new ImpellerOffscreenRenderer.ContextReprobeLedger();
        for (var i = 0; i <= ImpellerOffscreenRenderer.ContextReprobeLedger.MaxAttempts; i++)
            ledger.OnFailure("x");
        Assert.True(ledger.IsGaveUp);

        ledger.Reset();
        Assert.Equal(0, ledger.Attempts);
        Assert.Null(ledger.GaveUpReason);
        Assert.False(ledger.IsGaveUp);
    }

    [Fact]
    public void Exhausted_Reprobe_Makes_EnsureState_Refuse_Before_Touching_Egl()
    {
        ImpellerOffscreenRenderer.ResetForTests();
        try
        {
            ImpellerOffscreenRenderer.SeedContextReprobeForTests(
                ImpellerOffscreenRenderer.ContextReprobeLedger.MaxAttempts + 1,
                "seeded-gave-up-reason");

            Assert.False(ImpellerOffscreenRenderer.IsAvailable(out var reason));
            // 拒绝原因必须是我们预置的那条（说明检查发生在 EGL 装载之前；
            // 无 GPU 机器上也照样成立，不会退回 "EGL 库不可加载"）。
            Assert.Equal("seeded-gave-up-reason", reason);
        }
        finally
        {
            ImpellerOffscreenRenderer.ResetForTests();
        }
    }

    // ------------------------------------------------------------------
    // ② present 回调失败收敛（DrawingContext.Dispose 的 finally 化）
    // ------------------------------------------------------------------

    [Fact]
    public void Throwing_Built_Callback_Still_Releases_The_Recording_Scope_And_Rethrows()
    {
        var scopeDisposed = 0;
        var ctx = new ImpellerDrawingContextImpl(
            new PixelSize(16, 16),
            context: null,
            onDisplayListBuilt: dl =>
            {
                dl.Dispose();
                throw new InvalidOperationException("present exploded");
            },
            onScopeDisposed: () => scopeDisposed++);

        var thrown = Assert.Throws<InvalidOperationException>(ctx.Dispose);

        // 1) 异常原样上抛（类型/消息不被吞、不被替换）——窗口侧再收敛成
        //    compositor 捕获的 RenderTargetNotReadyException。
        Assert.Equal("present exploded", thrown.Message);
        // 2) 录制作用域在 finally 里被释放（GL current/离屏锁不泄漏）。
        Assert.Equal(1, scopeDisposed);
        // 3) 幂等：二次 Dispose 不重复回调、不重复释放。
        ctx.Dispose();
        Assert.Equal(1, scopeDisposed);
    }

    [Fact]
    public void Healthy_Built_Callback_Releases_The_Scope_Exactly_Once()
    {
        ImpellerDisplayList? captured = null;
        var scopeDisposed = 0;
        using (var ctx = new ImpellerDrawingContextImpl(
                   new PixelSize(16, 16),
                   context: null,
                   onDisplayListBuilt: dl => captured = dl,
                   onScopeDisposed: () => scopeDisposed++))
        {
            // Dispose 由 using 收尾。
        }

        Assert.NotNull(captured);
        Assert.Equal(1, scopeDisposed);
        captured!.Dispose();
    }
}
