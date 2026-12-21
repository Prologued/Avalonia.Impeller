using Avalonia;
using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 车道 D（2026-11-20）——D-4：Vulkan resize 去抖的纯决策函数。
//
// 为什么是纯函数测试：重建策略的全部输入输出都是值（builtFor/frameSize/滞回
// 状态），把它从 BeginFrame 里提出来就是为了零 GPU 钉住这些性质：
//   * 步进式 resize 最多丢 1 帧（K=2）；
//   * present 失败优先于去抖（任务书契约：损坏的链不能等）；
//   * 首建 / 0×0 初始链立即重建（车道 B 的 macOS 初始尺寸不明链）；
//   * 病态拖拽（每帧换尺寸）有新鲜度阀——重建率封顶，画面不会整段拖拽停在
//     旧尺寸；
//   * StableFrames=1 = 旧行为（每帧变化立即重建），可作回退开关。
// 真机（真 swapchain 重建成本、NotReady 对 compositor 的影响）见报告 §D-4
// 的集成注意——headless 证不了那一半。
// ============================================================================

public sealed class DVulkanResizePolicyTests
{
    private static readonly PixelSize Base = new(1000, 800);

    private static ImpellerVulkanResizePolicy.Outcome Decide(
        PixelSize builtFor, PixelSize frameSize, ImpellerVulkanResizePolicy.State state,
        int stableFrames = ImpellerVulkanResizePolicy.DefaultStableFrames)
        => ImpellerVulkanResizePolicy.ShouldRebuildNow(
            hasSwapchain: true,
            presentFailedSinceLastBuild: false,
            builtFor: builtFor,
            frameSize: frameSize,
            current: state,
            stableFramesRequired: stableFrames);

    [Fact]
    public void SameSize_NoAction_AndStateResets()
    {
        var (decision, next) = Decide(Base, Base, new ImpellerVulkanResizePolicy.State(new PixelSize(999, 999), 1, 3));
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.NoAction, decision);
        Assert.Equal(default, next); // 尺寸稳了：滞回状态清空
    }

    [Fact]
    public void ZeroFrameSize_NeverTriggers()
    {
        var (decision, _) = Decide(Base, new PixelSize(0, 0), default);
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.NoAction, decision);
    }

    [Fact]
    public void SingleStepResize_DefersOneFrame_ThenRebuilds()
    {
        var target = new PixelSize(1200, 900);

        // 第 1 帧：新尺寸首见 → Defer（这一帧 NotReady）。
        var first = Decide(Base, target, default);
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.Defer, first.Decision);
        Assert.Equal(1, first.Next.StableFrames);

        // 第 2 帧：同一尺寸再现 → 达到 K=2 → RebuildNow。
        var second = Decide(Base, target, first.Next);
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.RebuildNow, second.Decision);
    }

    [Fact]
    public void FlickeringSize_DoesNotAccumulateStability()
    {
        var a = new PixelSize(1100, 800);
        var b = new PixelSize(1200, 800);

        // a → b → a：每次换目标都重置 stable 计数，到不了 K 阈值 → 全部 Defer。
        // （迭代数刻意低于新鲜度阀——阀会强制重建，那是上一条用例的领域。）
        var s = default(ImpellerVulkanResizePolicy.State);
        for (var i = 0; i < 4; i++)
        {
            var (decision, next) = Decide(Base, i % 2 == 0 ? a : b, s);
            Assert.Equal(ImpellerVulkanResizePolicy.Decision.Defer, decision);
            Assert.Equal(1, next.StableFrames);
            s = next;
        }
    }

    [Fact]
    public void PresentFailure_BypassesDebounce_Immediately()
    {
        // 任务书 D-4 契约：present 失败 → 立即重建，去抖不参与。
        var outcome = ImpellerVulkanResizePolicy.ShouldRebuildNow(
            hasSwapchain: true,
            presentFailedSinceLastBuild: true,
            builtFor: Base,
            frameSize: new PixelSize(1200, 900),
            current: default,
            stableFramesRequired: 99); // 阈值再高也不该等
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.RebuildNow, outcome.Decision);
        Assert.Equal(default, outcome.Next);
    }

    [Fact]
    public void PresentFailure_WinsOverEverythingExceptMissingChain()
    {
        var noChain = ImpellerVulkanResizePolicy.ShouldRebuildNow(
            hasSwapchain: false, presentFailedSinceLastBuild: false,
            builtFor: default, frameSize: Base, current: default, stableFramesRequired: 99);
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.RebuildNow, noChain.Decision);
    }

    [Fact]
    public void UnknownInitialSize_RebuildsImmediately()
    {
        // 车道 B 的 macOS 0×0 初始链：第一次真实尺寸立即跟上，首帧不多等。
        var outcome = Decide(new PixelSize(0, 0), Base, default);
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.RebuildNow, outcome.Decision);
    }

    [Fact]
    public void StableFramesOne_ReproducesLegacyImmediateBehavior()
    {
        var (decision, _) = Decide(Base, new PixelSize(1200, 900), default, stableFrames: 1);
        Assert.Equal(ImpellerVulkanResizePolicy.Decision.RebuildNow, decision);
    }

    [Fact]
    public void PathologicalDrag_EveryFrameNewSize_BoundedByFreshnessValve()
    {
        // 每帧都是全新尺寸（60Hz 拖拽的病态上限）。没有新鲜度阀会永远 Defer
        // （画面停在拖拽前的尺寸被 DWM 拉伸整段拖拽）；有阀则每
        // MaxDeferStreak+1 帧强制重建一次。
        var builtFor = Base;
        var s = default(ImpellerVulkanResizePolicy.State);
        var rebuilds = 0;
        const int frames = 60;

        for (var i = 0; i < frames; i++)
        {
            var frameSize = new PixelSize(1000 + i, 800); // 帧帧不同
            var outcome = ImpellerVulkanResizePolicy.ShouldRebuildNow(
                hasSwapchain: true, presentFailedSinceLastBuild: false,
                builtFor: builtFor, frameSize: frameSize, current: s,
                stableFramesRequired: ImpellerVulkanResizePolicy.DefaultStableFrames);
            s = outcome.Next;
            if (outcome.Decision == ImpellerVulkanResizePolicy.Decision.RebuildNow)
            {
                rebuilds++;
                builtFor = frameSize;
                s = default;
            }
        }

        // 60 帧 / (阀 6 + 1) = 上限 ~9 次；旧策略是 60 次。
        Assert.InRange(rebuilds, 1, (frames + ImpellerVulkanResizePolicy.MaxDeferStreak - 1)
            / (ImpellerVulkanResizePolicy.MaxDeferStreak + 1));
    }

    [Fact]
    public void ScriptedStepDrag_MostlyDeferredSizesNeverRebuild()
    {
        // 模拟真实拖拽更常见的形状：每个中间尺寸停 1-2 帧，随后换下一个。
        // 今天的代码每个中间尺寸都重建（N 次 surface+swapchain）；去抖后，
        // 只停 1 帧的中间尺寸全部被跳过（Defer 后目标就换了），只有拖拽终点
        // （连续 ≥2 帧的最终尺寸）才重建一次。
        var builtFor = Base;
        var s = default(ImpellerVulkanResizePolicy.State);
        var rebuilds = 0;

        foreach (var size in new[]
                 {
                     new PixelSize(1010, 800), new PixelSize(1020, 800), new PixelSize(1030, 800),
                     new PixelSize(1040, 800), new PixelSize(1050, 800), new PixelSize(1050, 800),
                 })
        {
            var outcome = ImpellerVulkanResizePolicy.ShouldRebuildNow(
                hasSwapchain: true, presentFailedSinceLastBuild: false,
                builtFor: builtFor, frameSize: size, current: s,
                stableFramesRequired: ImpellerVulkanResizePolicy.DefaultStableFrames);
            s = outcome.Next;
            if (outcome.Decision == ImpellerVulkanResizePolicy.Decision.RebuildNow)
            {
                rebuilds++;
                builtFor = size;
                s = default;
            }
        }

        // 只有终点 1050 连续两帧 → 1 次重建（旧行为 = 每个新尺寸都建 ≈ 5 次）。
        Assert.Equal(1, rebuilds);
        Assert.Equal(new PixelSize(1050, 800), builtFor);
    }
}
