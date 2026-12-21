using Avalonia;
using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L189（2026-12-17 车道 L189-impeller-4）——Vulkan surface 所有权分类与离屏
// 重探账本的**对偶**边界（只写不跑）。
//
// 对齐上一轮（L152）留下的三个边界：
//   ① VulkanSwapchainCreateNew 抛异常时的"放弃"分支：
//      ExceptionProvesSurfaceNotConsumed 只对可证发生在原生调用之前的异常为真
//      （证明见产品侧文档注释与 L189 REPORT §1）；其余一律放弃。
//      本文件的分类用例钉住两侧（可证 / 不可证），防止有人"顺手"把
//      OutOfMemoryException 或普通 TypeLoadException 也当成安全。
//   ② 离屏重探账本的对偶：已有用例证明"放弃后 IsAvailable 不碰 EGL"；
//      这里补反面与复位面——只有放弃标记才阻断探测（attempts 本身不阻断）、
//      ResetForTests 之后拒绝不再是永久的、一次成功渲染真的清零。
//   ③ 成功渲染清零是 GPU 门控用例：没有 EGL/离屏栈时诚实 Skip（不是假绿）。
//
// 全部用例零额外依赖：分类用例纯静态；账本用例只碰进程静态账本与
// （门控下）真实的离屏 GLES 栈。[Collection("Impeller Gpu Serial")] 与进程
// 唯一的离屏静态栈串行，finally 一律 ResetForTests 自还，不给下一个类留下
// "已放弃"标记。
// ============================================================================

/// <summary>Vulkan surface 所有权分类（纯静态，零 GPU）。</summary>
public sealed class VulkanSurfaceOwnershipTests
{
    [Fact]
    public void PreCall_Exception_Types_Prove_The_Surface_Was_Never_Handed_Over()
    {
        // 证明依据（NImpeller 3.50.0.1 反编译的托管绑定 + 生成的 P/Invoke）：
        // context SafeHandle 编组 / P/Invoke 绑定都发生在原生调用之前。
        Assert.True(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new ObjectDisposedException("context-handle")));
        Assert.True(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new DllNotFoundException("impeller")));
        Assert.True(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new EntryPointNotFoundException("ImpellerVulkanSwapchainCreateNew")));
        Assert.True(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new BadImageFormatException("impeller")));
        Assert.True(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new System.Runtime.InteropServices.MarshalDirectiveException("bad signature")));
    }

    [Fact]
    public void PostCall_Capable_Exception_Types_Are_Never_Treated_As_Safe()
    {
        // OOM 可能来自把原生返回的活 swapchain 物化成 SafeHandle 的那一刻：
        // 此时 surface 已被接手，销毁 = double destroy（进程 fail-fast）。
        Assert.False(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new OutOfMemoryException()));

        // 不按基类泛化：EntryPointNotFoundException 是 TypeLoadException 的子类，
        // 但普通 TypeLoadException（可能来自封装对象的构造）不是可证的前置异常。
        Assert.False(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new TypeLoadException("wrapper type failed to load")));

        // 不拆包：只分类我们实际看到的那个异常，聚合异常一律保守放弃。
        Assert.False(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new AggregateException(new DllNotFoundException("impeller"))));

        Assert.False(ImpellerVulkanWindowSurface.ExceptionProvesSurfaceNotConsumed(
            new InvalidOperationException("anything else")));
    }
}

/// <summary>present 收敛链的"最先失败"保真（零 GPU）。</summary>
[Collection("Impeller Gpu Serial")]
public sealed class PresentationFailureFidelityTests
{
    [Fact]
    public void First_Callback_Failure_Wins_Over_Scope_Dispose_Failure()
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
            onScopeDisposed: () =>
            {
                scopeDisposed++;
                throw new SynchronizationLockException("scope lock lost");
            });

        // 最先失败（present 回调，窗口侧已收敛成 NotReady）必须原样上抛：
        // 清理段的锁异常只进诊断，不能顶替它（否则 compositor 不再识别类型）。
        var thrown = Assert.Throws<InvalidOperationException>(ctx.Dispose);
        Assert.Equal("present exploded", thrown.Message);
        Assert.Equal(1, scopeDisposed); // 后到失败仍然执行了清理
    }

    [Fact]
    public void Scope_Dispose_Failure_Still_Surfaces_When_There_Is_No_Earlier_Failure()
    {
        var ctx = new ImpellerDrawingContextImpl(
            new PixelSize(16, 16),
            context: null,
            onDisplayListBuilt: dl => dl.Dispose(),
            onScopeDisposed: () => throw new SynchronizationLockException("scope lock lost"));

        // 对偶：没有更早的失败时，清理段的失败不被吞掉。
        Assert.Throws<SynchronizationLockException>(ctx.Dispose);
    }
}

/// <summary>离屏重探账本的边界对偶（GPU 门控）。</summary>
[Collection("Impeller Gpu Serial")]
public sealed class OffscreenReprobeBoundaryTests
{
    private static int MaxAttempts =>
        ImpellerOffscreenRenderer.ContextReprobeLedger.MaxAttempts;

    [Fact]
    public void Seeded_Attempts_Without_GaveUp_Still_Reach_The_Egl_Probe()
    {
        // 对偶（L152 的 Exhausted_…_Refuse_Before_Touching_Egl）：只有**放弃
        // 标记**才让 EnsureState 在碰 EGL 之前拒绝；单纯的历史失败计数不阻断。
        ImpellerOffscreenRenderer.ResetForTests();
        try
        {
            ImpellerOffscreenRenderer.SeedContextReprobeForTests(MaxAttempts, gaveUpReason: null);
            Assert.Equal(MaxAttempts, ImpellerOffscreenRenderer.ContextReprobeAttemptsForTests);
            Assert.Null(ImpellerOffscreenRenderer.ContextReprobeGaveUpReasonForTests);

            _ = ImpellerOffscreenRenderer.IsAvailable(out var reason);
            // 探测真的越过了账本拒绝分支：放弃原因文本只会在给出放弃标记时出现
            //（可用 → 空原因；不可用 → EGL/上下文层原因，随机器而异）。
            Assert.DoesNotContain("重探上限", reason);
            Assert.Null(ImpellerOffscreenRenderer.ContextReprobeGaveUpReasonForTests);
        }
        finally
        {
            ImpellerOffscreenRenderer.ResetForTests();
        }
    }

    [Fact]
    public void ResetForTests_Clears_GaveUp_So_The_Refusal_Is_Not_Permanent()
    {
        ImpellerOffscreenRenderer.ResetForTests();
        try
        {
            ImpellerOffscreenRenderer.SeedContextReprobeForTests(MaxAttempts + 1, "seeded-gave-up-reason");
            Assert.False(ImpellerOffscreenRenderer.IsAvailable(out var refused));
            Assert.Equal("seeded-gave-up-reason", refused);

            ImpellerOffscreenRenderer.ResetForTests();
            Assert.Equal(0, ImpellerOffscreenRenderer.ContextReprobeAttemptsForTests);
            Assert.Null(ImpellerOffscreenRenderer.ContextReprobeGaveUpReasonForTests);

            // 复位后拒绝分支不再生效：原因不再是预置的那条（可用为空，不可用为 EGL 层原因）。
            _ = ImpellerOffscreenRenderer.IsAvailable(out var afterReset);
            Assert.NotEqual("seeded-gave-up-reason", afterReset);
        }
        finally
        {
            ImpellerOffscreenRenderer.ResetForTests();
        }
    }

    [Fact]
    public void GaveUp_Refusal_Covers_FenceSyncAvailable_Without_Touching_Egl()
    {
        // 同一拒绝分支的第二个入口（不只看 IsAvailable）：预置放弃后
        // FenceSyncAvailable 直接报同一条原因，不去探测 GL。
        ImpellerOffscreenRenderer.ResetForTests();
        try
        {
            ImpellerOffscreenRenderer.SeedContextReprobeForTests(MaxAttempts + 1, "seeded-gave-up-reason");

            Assert.False(ImpellerOffscreenRenderer.FenceSyncAvailable(out var reason));
            Assert.Equal("seeded-gave-up-reason", reason);
        }
        finally
        {
            ImpellerOffscreenRenderer.ResetForTests();
        }
    }

    [Fact]
    public void Successful_Render_Clears_Seeded_Attempts()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏渲染不可用：{reason}");

        var savedForceSync = ImpellerOffscreenRenderer.ForceSyncReadbackForTests;
        ImpellerOffscreenRenderer.ForceSyncReadbackForTests = true; // 同步读回：本用例只判账本
        try
        {
            // 未到放弃线的历史失败：下一帧成功必须清零（否则拖到上限就误判放弃）。
            ImpellerOffscreenRenderer.SeedContextReprobeForTests(MaxAttempts, gaveUpReason: null);
            Assert.Equal(MaxAttempts, ImpellerOffscreenRenderer.ContextReprobeAttemptsForTests);

            var size = new PixelSize(4, 4);
            using var dl = DTestDls.Filled(size);
            var pixels = new byte[size.Width * size.Height * 4];
            Assert.True(
                ImpellerOffscreenRenderer.TryRender(dl, size, pixels, out var renderReason),
                $"成功渲染是前提：{renderReason}");

            Assert.Equal(0, ImpellerOffscreenRenderer.ContextReprobeAttemptsForTests);
            Assert.Null(ImpellerOffscreenRenderer.ContextReprobeGaveUpReasonForTests);
        }
        finally
        {
            ImpellerOffscreenRenderer.ForceSyncReadbackForTests = savedForceSync;
            ImpellerOffscreenRenderer.ResetForTests();
        }
    }
}
