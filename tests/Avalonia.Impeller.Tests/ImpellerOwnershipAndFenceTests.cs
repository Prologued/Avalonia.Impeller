using System.Reflection;
using Avalonia;
using Avalonia.Impeller.Platform;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using RenderTargetSceneInfo = Avalonia.Platform.IRenderTarget.RenderTargetSceneInfo;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L223（2026-12-17 车道 L223-impeller-5）——剩余所有权缺口的收口门禁。
//
// 三族判据，全部零 GL / 零 EGL / 零 GPU：
//
//   ① fence 硬帽的可达性：礼貌期后的"长等待"必须是有界调用。旧实现传
//      ulong.MaxValue（GL_TIMEOUT_INFINITE），驱动不返回时循环数不到下一片，
//      60s 硬帽名存实亡。假 ClientWaitSync 记录每片 timeout 参数即可钉住。
//   ② 窗口 surface / 帧租约 / 渲染目标的 Dispose 幂等：两个 owner 可能收尾同
//      一对象，bool 的 check-then-act 会双释放。渲染目标用假 presentation 直接
//      断言"两次 Dispose 只放一次"，并用源码扫描钉住两个 surface 的原子守卫。
//   ③ 重建 swapchain 的异常所有权判定：异常不可证时绝不销毁可能已被接手的
//      VkSurfaceKHR（源码扫描，headless 无 Vulkan、运行时证不了）。
// ============================================================================

public sealed class ImpellerOwnershipAndFenceTests
{
    // ------------------------------------------------------------------
    // ① fence 硬帽：长等待有界
    // ------------------------------------------------------------------

    private const int GlAlreadySignaled = 0x911A;
    private const int GlTimeoutExpired = 0x911B;
    private const int GlConditionSatisfied = 0x911C;
    private const int GlWaitFailed = 0x911D;

    private sealed class TimeoutRecordingPbo
    {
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
            DeleteSync = _ => { },
            ReadPixels = (_, _, _, _, _, _, _) => { },
        };
    }

    [Fact]
    public void WaitFence_LongWaitPhase_IsBounded_NeverPassesInfiniteTimeout()
    {
        // 设备丢失形状：fence 永远 TIMEOUT_EXPIRED。旧实现在 2000 片后传
        // ulong.MaxValue：驱动若真的等下去，循环永远回不来，硬帽不可达。
        var timeouts = new List<ulong>();
        var pbo = new TimeoutRecordingPbo
        {
            Wait = (_, _, t) =>
            {
                timeouts.Add(t);
                return GlTimeoutExpired;
            },
        };

        var ex = Assert.Throws<InvalidOperationException>(
            () => ImpellerOffscreenRenderer.WaitFence(pbo.Build(), (IntPtr)1));

        Assert.True(ex.Message.Contains("glClientWaitSync", StringComparison.Ordinal));
        // 每一片都有界：绝不出现 GL_TIMEOUT_INFINITE。
        Assert.DoesNotContain(ulong.MaxValue, timeouts);
        // 硬帽仍按片数到达（假等待立即返回，墙钟判据不会先触发）：
        // 恰好调用 FenceHardCapSlices 次后在第 60001 次检查处抛。
        Assert.Equal(ImpellerOffscreenRenderer.FenceHardCapSlices, timeouts.Count);
        // 首片是 1ms 礼貌等待；长等待阶段最长 1s（有界）。
        Assert.Equal(1_000_000UL, timeouts[0]);
        Assert.All(timeouts, t => Assert.InRange(t, 1UL, 1_000_000_000UL));
    }

    [Fact]
    public void WaitFence_Signaled_ReturnsWithoutWaiting()
    {
        var calls = 0;
        var pbo = new TimeoutRecordingPbo
        {
            Wait = (_, _, _) => ++calls == 1 ? GlTimeoutExpired : GlConditionSatisfied,
        };

        ImpellerOffscreenRenderer.WaitFence(pbo.Build(), (IntPtr)1);
        Assert.Equal(2, calls);
    }

    // ------------------------------------------------------------------
    // ② 渲染目标 Dispose：幂等 + 失败不跳过 presentation 释放
    // ------------------------------------------------------------------

    private sealed class FakePresentation : IImpellerWindowPresentation
    {
        public int DisposeCount;
        public ImpellerContext Context => null!;
        public string PresentationKind => "fake";
        public IImpellerFrame? BeginFrame(in RenderTargetSceneInfo sceneInfo) => null;
        public void Dispose() => DisposeCount++;
    }

    private sealed class ThrowingFrame : IImpellerFrame
    {
        public ImpellerSurface Surface => throw new NotSupportedException("no surface in this fake");
        public PixelSize Size => new(1, 1);
        public double Scaling => 1;
        public bool IsYFlipped => false;
        public bool PresentSucceeded => false; // Dispose 抛异常 → 从未成功呈现
        public void Dispose() => throw new InvalidOperationException("present exploded");
    }

    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static ImpellerWindowRenderTarget NewWindowRenderTarget(IImpellerWindowPresentation presentation)
        => (ImpellerWindowRenderTarget)Activator.CreateInstance(
            typeof(ImpellerWindowRenderTarget),
            InstanceFlags,
            binder: null,
            args: new object[] { presentation },
            culture: null)!;

    [Fact]
    public void WindowRenderTarget_DoubleDispose_PresentationDisposedExactlyOnce()
    {
        var presentation = new FakePresentation();
        var target = NewWindowRenderTarget(presentation);
        Assert.Equal(PlatformRenderTargetState.Ready, target.PlatformRenderTargetState);

        target.Dispose();
        target.Dispose(); // 第二个 owner：不得再放一次

        Assert.Equal(1, presentation.DisposeCount);
        Assert.Equal(PlatformRenderTargetState.Disposed, target.PlatformRenderTargetState);
    }

    [Fact]
    public void WindowRenderTarget_Dispose_FrameFailureDoesNotSkipPresentationRelease()
    {
        var presentation = new FakePresentation();
        var target = NewWindowRenderTarget(presentation);
        var frameField = typeof(ImpellerWindowRenderTarget).GetField("_frame", InstanceFlags);
        Assert.NotNull(frameField);
        frameField!.SetValue(target, new ThrowingFrame());

        // 帧租约的 present 异常照旧上抛（调用方看得见），但 presentation
        // （Impeller context / swapchain / fence_waiter 线程）必须仍然释放。
        Assert.Throws<InvalidOperationException>(() => target.Dispose());
        Assert.Equal(1, presentation.DisposeCount);
    }

    [Fact]
    public void WindowSurfaceDisposes_UseAtomicDisposeOnce()
    {
        // 两个窗口 surface 与两个帧租约的 Dispose 都是"两个 owner"形状：
        // bool check-then-act 在并发收尾时会跑两遍整段释放。钉原子形态
        // （headless 无 Vulkan/EGL，运行时证不了并发，用源码扫描守装配）。
        foreach (var relative in new[]
                 {
                     Path.Combine("Platform", "ImpellerVulkanWindowSurface.cs"),
                     Path.Combine("Platform", "ImpellerWindowSurface.cs"),
                 })
        {
            var source = LoadImpellerSource(relative);
            var occurrences = CountOf(source, "Interlocked.Exchange(ref _disposed, 1)");
            Assert.True(occurrences >= 2,
                $"{relative}: 期望 surface 与帧租约各有一处原子 dispose-once 守卫，实点 {occurrences} 处");
        }
    }

    // ------------------------------------------------------------------
    // ③ 重建 swapchain 的异常所有权判定
    // ------------------------------------------------------------------

    [Fact]
    public void RebuildSwapchain_ClassifiesCreateException_InsteadOfAssumingConsumption()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerVulkanWindowSurface.cs"));
        var rebuild = ExtractMethod(all, "private bool RebuildSwapchain(");

        // 异常必须经同一所有权判定分类（可证 → 销毁；不可证 → 放弃）。
        Assert.Contains("ExceptionProvesSurfaceNotConsumed(ex)", rebuild);
        // 从分类点往后看：销毁只允许出现在 if (provable) 分支里，且随后统一
        // 放弃句柄（不可证时绝不销毁可能已被接手的 VkSurfaceKHR）。
        var classify = rebuild.IndexOf("ExceptionProvesSurfaceNotConsumed(ex)", StringComparison.Ordinal);
        var segment = rebuild[classify..];
        var provableIndex = segment.IndexOf("if (provable)", StringComparison.Ordinal);
        var destroyIndex = segment.IndexOf("DestroySurfaceKHR", StringComparison.Ordinal);
        var abandonIndex = segment.IndexOf("_surfaceKhr = IntPtr.Zero;", StringComparison.Ordinal);
        Assert.True(provableIndex >= 0, "异常分类后必须有可证/不可证分支");
        Assert.True(destroyIndex > provableIndex, "DestroySurfaceKHR 只允许出现在可证未接手的分支内");
        Assert.True(abandonIndex > destroyIndex, "分类收口后必须放弃句柄（不再由本对象持有）");
    }

    // ------------------------------------------------------------------
    // 工具
    // ------------------------------------------------------------------

    private static int CountOf(string haystack, string needle)
    {
        var count = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal);
             i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string LoadImpellerSource(string relative)
    {
        var dir = new DirectoryInfo(RepositoryRoot.Root());
        if (dir is null)
            throw new InvalidOperationException("找不到仓库根（src/Avalonia.Impeller 不在任何祖先目录下）");
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "Avalonia.Impeller", relative));
    }

    /// <summary>花括号配平抽取方法体（含签名）。本文件抽取的方法里插值字符串
    /// 花括号都成对，字符级配平足够（与 DLifecycleGuardTests 同款手法）。</summary>
    private static string ExtractMethod(string source, string methodSignature)
    {
        var start = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"源码里找不到方法签名：{methodSignature}");
        var bodyStart = source.IndexOf('{', start);
        Assert.True(bodyStart > 0, $"签名后找不到方法体：{methodSignature}");
        var depth = 0;
        for (var i = bodyStart; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source[start..(i + 1)];
            }
        }

        throw new InvalidOperationException($"方法体花括号不配平：{methodSignature}");
    }
}
