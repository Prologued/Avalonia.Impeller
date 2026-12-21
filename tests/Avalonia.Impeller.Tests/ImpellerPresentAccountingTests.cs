using System.Reflection;
using Avalonia;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Xunit;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L335（2026-12-17 车道 L335-impeller-8）——present 记账的收口门禁。
//
// L291 留下的两条残留：
//   ① 失败帧仍进帧统计（EndFrame 无条件采样，总耗时含失败时间）；
//   ② Vulkan 的 Present 失败不抛，帧租约照样被记成"已归还"。
//
// 本仓约定（实点三处）：ImpellerSurface.Present 返回**非零 = 成功**
// （ImpellerRenderBackendSelector / ImpellerVulkanProbe 都是 `Present() != 0`；
// NotePresentFailure 的日志原文是 "Present returned {result} (0=false)"）。
//
// 判据分两半：
//   * 纯规则（ClassifyFrameOutcome）："已呈现" = 租约 Dispose 完成且 present
//     成功；"进统计"还要整帧没有别的失败。headless 可直接断言。
//   * 装配（源码扫描，与 L223/L291 同款手法）：帧如实报告 present 成败，
//     渲染目标只在成功时计数/采样。headless 没有 Vulkan/GL 窗口，运行时证不了。
// ============================================================================

public sealed class ImpellerPresentAccountingTests
{
    // ---- ① 纯规则 ------------------------------------------------------------

    [Theory]
    [InlineData(true, true, false, true, true)]    // 成功帧：计数 + 采样
    [InlineData(true, true, true, true, false)]    // present 成功但有别的失败：只计数
    [InlineData(true, false, false, false, false)] // Vulkan Present 返回 0：不计数
    [InlineData(true, false, true, false, false)]
    [InlineData(false, false, true, false, false)] // Dispose 抛异常
    [InlineData(false, false, false, false, false)]
    public void ClassifyFrameOutcome_CountsOnlySuccessfulPresents_AndSamplesOnlyCleanFrames(
        bool leaseDisposed, bool presentationSucceeded, bool anyFailure,
        bool expectedPresented, bool expectedSampled)
    {
        var (presented, sampled) = ImpellerWindowRenderTarget.ClassifyFrameOutcome(
            leaseDisposed, presentationSucceeded, anyFailure);
        Assert.Equal(expectedPresented, presented);
        Assert.Equal(expectedSampled, sampled);
    }

    // ---- ② 装配：帧报告成败 ------------------------------------------------

    [Fact]
    public void FrameTypes_ExposeThePresentOutcome()
    {
        // 接口上的成员就是渲染目标的判据来源；两个实现都必须给出它。
        Assert.NotNull(typeof(IImpellerFrame).GetProperty("PresentSucceeded"));
        Assert.NotNull(typeof(ImpellerFrame).GetProperty("PresentSucceeded"));
        Assert.NotNull(typeof(ImpellerVulkanFrame).GetProperty("PresentSucceeded"));
    }

    [Fact]
    public void GlFrame_SetsPresentSucceeded_OnlyAfterTheSessionDisposeReturns()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerWindowSurface.cs"));
        var frameClass = all[all.IndexOf("public sealed class ImpellerFrame : IImpellerFrame",
            StringComparison.Ordinal)..];
        var dispose = ExtractMethod(frameClass, "public void Dispose()");

        var session = dispose.IndexOf("_platformSession.Dispose();", StringComparison.Ordinal);
        var success = dispose.IndexOf("_presentSucceeded = true", StringComparison.Ordinal);
        Assert.True(session >= 0, "GL 帧的 present 就是平台会话的 Dispose");
        Assert.True(success > session,
            "成功标记必须在会话 Dispose 返回之后（抛异常时不得执行）");
    }

    [Fact]
    public void VulkanFrame_ReportsZeroReturnAsFailure_InsteadOfClaimingTheLeaseReturned()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerVulkanWindowSurface.cs"));
        var frameClass = all[all.IndexOf("public sealed class ImpellerVulkanFrame",
            StringComparison.Ordinal)..];
        var dispose = ExtractMethod(frameClass, "public void Dispose()");

        var zeroBranch = dispose.IndexOf("if (presented == 0)", StringComparison.Ordinal);
        var noteFailure = dispose.IndexOf("NotePresentFailure(presented)", StringComparison.Ordinal);
        var success = dispose.IndexOf("_presentSucceeded = true", StringComparison.Ordinal);
        Assert.True(zeroBranch >= 0, "Present 的返回码必须被显式判定");
        Assert.True(noteFailure > zeroBranch, "0 返回（失败）必须进 device-lost 账本");
        Assert.True(success > noteFailure, "成功标记不得出现在失败分支里");
        var elseIndex = dispose.IndexOf("else", noteFailure, StringComparison.Ordinal);
        Assert.True(elseIndex > noteFailure && success > elseIndex,
            "成功标记只允许落在失败分支之后的 else 里");
    }

    // ---- ③ 装配：渲染目标只在成功时计数/采样 -------------------------------

    [Fact]
    public void AbandonedTicket_IsPresentedAsAnHonestRefusal_AtTheRealPixelConsumer()
    {
        // 消费面实点：Abandoned 的唯一读者是 CompleteReadback（返回 false +
        // 点名原因），唯一的下游是 RTB 的 ReadPixelsOrThrow。放弃的票据绝不能
        // 变成像素（黑图冒充），也不能留在账上冒充"下次就成功"。
        var rtb = new ImpellerRenderTargetBitmapImpl(new PixelSize(4, 4), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
            ctx.Clear(Colors.Red);

        // 票据"被放弃之后"的状态（由 Dispose 产出，生产侧见
        // RobustOffscreenTicketStateTests.AbandonedInFlightTicket_…）。
        var abandoned = new ImpellerOffscreenRenderer.ImpellerReadbackTicket
        {
            Pbo = null,
            Slot = -1,
            Buffer = -1,
            Fence = IntPtr.Zero,
            Destination = new byte[4 * 4 * 4],
            Width = 4,
            Height = 4,
            Completed = true,
            Abandoned = true,
        };

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ticketField = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pendingTicket", flags)!;
        var versionField = typeof(ImpellerRenderTargetBitmapImpl).GetField("_pendingTicketVersion", flags)!;
        ticketField.SetValue(rtb, abandoned);
        versionField.SetValue(rtb, rtb.Version); // 版本对齐 = "在途且属于当前内容"

        using var stream = new MemoryStream();
        var ex = Assert.Throws<NotSupportedException>(() => rtb.Save(stream, null!));
        Assert.Contains("放弃", ex.Message);
        Assert.Contains("Save", ex.Message); // 点名调用成员
        Assert.Equal(0, stream.Length);       // 没有半张图
        Assert.Null(ticketField.GetValue(rtb)); // 失败票据当场丢弃
    }

    [Fact]
    public void WindowRenderTarget_GatesCountingAndFrameStats_OnThePresentOutcome()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerWindowRenderTarget.cs"));
        var create = ExtractMethod(all, "public IDrawingContextImpl CreateDrawingContext(");

        Assert.Contains("frame.PresentSucceeded", create);
        Assert.Contains("ClassifyFrameOutcome(", create);

        var sampleGate = create.IndexOf("if (frameSampled)", StringComparison.Ordinal);
        var endFrame = create.IndexOf("ImpellerFrameStats.EndFrame(", StringComparison.Ordinal);
        Assert.True(sampleGate >= 0 && sampleGate < endFrame,
            "EndFrame 必须在 if (frameSampled) 里（失败帧不进 p50/p95/bucket）");

        var countGate = create.IndexOf("if (framePresented)", StringComparison.Ordinal);
        var increment = create.IndexOf("_presentedFrames++", StringComparison.Ordinal);
        Assert.True(countGate >= 0 && countGate < increment,
            "PresentedFrames 的计数必须在 if (framePresented) 里");
    }

    // ------------------------------------------------------------------
    // 工具（与 L223 / L291 同款：源码扫描守装配形状）
    // ------------------------------------------------------------------

    private static string LoadImpellerSource(string relative)
    {
        var dir = new DirectoryInfo(RepositoryRoot.Root());
        if (dir is null)
            throw new InvalidOperationException("找不到仓库根（src/Avalonia.Impeller 不在任何祖先目录下）");
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "Avalonia.Impeller", relative));
    }

    /// <summary>花括号配平抽取方法体（含签名）。被抽取的方法里插值字符串花括号都成对。</summary>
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
