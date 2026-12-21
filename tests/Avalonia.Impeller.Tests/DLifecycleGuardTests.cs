using System.Reflection;
using Avalonia.Impeller.Platform;
using Xunit;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 车道 D（2026-11-20）——D-6/生命周期守卫（"surface dispose 连带毁 surface 的
// 坑已知——核实并守住"）。
//
// 已知的所有权坑（2026-11-19 vkprobe 实证，README/类注释原文）：swapchain
// Dispose 会**连带销毁它接手的 VkSurfaceKHR**——之后再 vkDestroySurfaceKHR
// = double destroy = coreclr 0xC0000409 fail-fast。这条不是"会崩的 bug"而是
// "必须永远不再写出来的形状"，所以用**源码扫描**守（headless 无 Vulkan，
// 运行时证不了；本仓对"装配必须存在"类判据的既有手法——PluginSplitterSafety
// Tests 同款）。
//
// 运行时可测的那一半：ImpellerDeviceLost 聚合器（Report/Withdraw/hook 接线）
// 与 DeviceLostThreshold 常量。
//
// 挂 "R2 Serial"：聚合器测试会动进程静态 DeviceLostHook，R2 的
// DeviceLostHook_FeedsIsLost 也在动它——独立集合并行时会互相拆台。
// ============================================================================

[Collection("R2 Serial")]
public sealed class DLifecycleGuardTests
{
    // ---- 源码扫描工具 -----------------------------------------------------------

    private static string LoadImpellerSource(string relative)
    {
        var dir = new DirectoryInfo(RepositoryRoot.Root());
        if (dir is null)
            throw new InvalidOperationException("找不到仓库根（src/Avalonia.Impeller 不在任何祖先目录下）");
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "Avalonia.Impeller", relative));
    }

    /// <summary>花括号配平抽取方法体（含签名）。本文件里的插值字符串花括号
    /// 都是成对的，字符级配平足够。</summary>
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

    private static string VulkanSurfaceClassSource()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerVulkanWindowSurface.cs"));
        var classStart = all.IndexOf("public sealed class ImpellerVulkanWindowSurface", StringComparison.Ordinal);
        Assert.True(classStart >= 0, "找不到 ImpellerVulkanWindowSurface 类声明");
        return all[classStart..];
    }

    // ---- 所有权守卫（0xC0000409 的形状） -----------------------------------------

    [Fact]
    public void SurfaceDispose_ConsumesVkSurfaceViaSwapchain_NeverDestroysItDirectly()
    {
        var dispose = ExtractMethod(VulkanSurfaceClassSource(), "public void Dispose()");
        Assert.Contains("_swapchain?.Dispose()", dispose); // surface 随链走
        // 注释里会教育性地提到 vkDestroySurfaceKHR 这个坑；判据钉的是**调用形态**
        // ——绝不允许再出现对 ImpellerVulkanNative.DestroySurfaceKHR 的调用。
        Assert.DoesNotContain("ImpellerVulkanNative.DestroySurfaceKHR", dispose);
    }

    [Fact]
    public void RebuildSwapchain_DisposesTheOldChain_BeforeCreatingTheNewSurface()
    {
        var rebuild = ExtractMethod(VulkanSurfaceClassSource(), "private bool RebuildSwapchain(");
        var oldChainIndex = rebuild.IndexOf("_swapchain?.Dispose()", StringComparison.Ordinal);
        var newSurfaceIndex = rebuild.IndexOf("TryCreateSurfaceKHR", StringComparison.Ordinal);
        Assert.True(oldChainIndex >= 0, "重建必须先 Dispose 旧链（所有权事实 ①）");
        Assert.True(newSurfaceIndex >= 0, "重建必须从活着的窗口句柄重造 VkSurfaceKHR（所有权事实 ②）");
        Assert.True(oldChainIndex < newSurfaceIndex, "顺序错了：先放旧链（连带旧 surface）再建新 surface");
    }

    [Fact]
    public void FrameDispose_PresentsThenNotesFailure_OnZeroReturn()
    {
        // ImpellerVulkanFrame.Dispose（同文件第二个 public void Dispose()）：
        // present==0 必须 NotePresentFailure（D-6 的 feed 之一）。
        var all = VulkanSurfaceClassSource();
        var frameClass = all.Substring(all.IndexOf("public sealed class ImpellerVulkanFrame", StringComparison.Ordinal));
        var frameDispose = ExtractMethod(frameClass, "public void Dispose()");
        Assert.Contains("NotePresentFailure", frameDispose);
    }

    // ---- D-6 失败升级（device-lost latch）的装配 ---------------------------------

    [Fact]
    public void BeginFrame_EscalatesBothFailurePaths_AndResetsOnSuccess()
    {
        var begin = ExtractMethod(VulkanSurfaceClassSource(), "public IImpellerFrame? BeginFrame(");
        Assert.Contains("NoteFrameFailure(\"swapchain rebuild failed\")", begin);
        Assert.Contains("NoteFrameFailure(\"acquire returned null\")", begin);
        Assert.Contains("_consecutiveFrameFailures = 0", begin); // 整帧走通才清零
    }

    [Fact]
    public void NotePresentFailure_AlsoFeedsTheConsecutiveFailureCounter()
    {
        var note = ExtractMethod(VulkanSurfaceClassSource(), "internal void NotePresentFailure(");
        Assert.Contains("NoteFrameFailure", note);
    }

    [Fact]
    public void DeviceLostThreshold_IsPinned()
    {
        // 3 = 一个 NotReady 节奏下 2-3 帧的证据窗口（拖拽中间态不误报、真丢
        // 设备两帧内到阈值）。动这个数 = 改语义，必须过目。
        Assert.Equal(3, ImpellerVulkanWindowSurface.DeviceLostThreshold);
    }

    // ---- ImpellerDeviceLost 聚合器（运行时可测） ---------------------------------

    [Fact]
    public void DeviceLostAggregator_ReportWithdraw_AndHookWiring()
    {
        var savedHook = typeof(ImpellerRenderInterface)
            .GetField("DeviceLostHook", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?.GetValue(null) as Func<bool>;
        ImpellerDeviceLost.ResetForTests();
        try
        {
            Assert.False(ImpellerDeviceLost.AnyLost);

            var presentation = new object();
            ImpellerDeviceLost.ReportPresentationLost(presentation);
            Assert.True(ImpellerDeviceLost.AnyLost);

            // hook 被接上（为空才占——测试注入优先），且返回聚合值：
            var hook = typeof(ImpellerRenderInterface)
                .GetField("DeviceLostHook", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                ?.GetValue(null) as Func<bool>;
            Assert.NotNull(hook);
            Assert.True(hook!());

            ImpellerDeviceLost.Withdraw(presentation);
            Assert.False(ImpellerDeviceLost.AnyLost);
        }
        finally
        {
            ImpellerDeviceLost.ResetForTests();
            typeof(ImpellerRenderInterface)
                .GetField("DeviceLostHook", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                ?.SetValue(null, savedHook);
        }
    }

    [Fact]
    public void AggregatorHook_IsReentrant_AfterExternalTestsNullIt()
    {
        // R2 的既有用例会注入自己的 hook 并在 finally 里还原 null——一次性
        // latch 会让那次还原之后聚合器永远接不回来。这里钉"为空才占"。
        ImpellerDeviceLost.ResetForTests();
        var field = typeof(ImpellerRenderInterface)
            .GetField("DeviceLostHook", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        var savedHook = field?.GetValue(null) as Func<bool>;
        try
        {
            field?.SetValue(null, null); // 模拟外部测试刚还原
            ImpellerDeviceLost.ReportPresentationLost(new object());
            Assert.True(ImpellerDeviceLost.IsHookWired);
        }
        finally
        {
            ImpellerDeviceLost.ResetForTests();
            field?.SetValue(null, savedHook);
        }
    }
}
