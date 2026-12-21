using System.Runtime.Serialization;
using Avalonia;
using Avalonia.Impeller.Platform;
using NImpeller;
using Xunit;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L385（2026-12-17 车道 L385-impeller-9）——present 记账的**对偶**门禁。
//
// L335 立了规则（Presented = 租约交还且 present 成功；SampleStats 再要求整帧
// 无失败），这里补的是它的反面：每个状态都必须同时证明"该为真的为真"和
// "该为假的为假"，而不是只有一半。
//
// 三态（任务书原词）：
//   * 成功帧            leaseDisposed=true,  present 成功, 无失败 → 计数 + 采样
//   * 失败 present      leaseDisposed=true,  present 失败, 无失败 → 都不
//   * 租约未交还        leaseDisposed=false（Dispose 抛）        → 都不
//
// 同一批对偶也钉在 PresentSucceeded 上（GL 帧可 headless 实例化；Vulkan 帧需要
// 真 swapchain，按本仓既有手法用源码扫描守装配形状）。
//
// 车道纪律：本文件**只写不跑**（禁跑测试）；判据由主会话实跑。
// ============================================================================

public sealed class ImpellerPresentDualityTests
{
    // ---- ① ClassifyFrameOutcome：三态 + 全组合 ----

    [Theory]
    [InlineData("success", true, true, false, true, true)]
    [InlineData("failed-present", true, false, false, false, false)]
    [InlineData("lease-not-returned", false, false, true, false, false)]
    public void ThreeStates_ClassifyToTheirDualOutcomes(
        string state, bool leaseDisposed, bool presentationSucceeded, bool anyFailure,
        bool expectedPresented, bool expectedSampled)
    {
        var (presented, sampled) = ImpellerWindowRenderTarget.ClassifyFrameOutcome(
            leaseDisposed, presentationSucceeded, anyFailure);

        Assert.True(expectedPresented ? presented : !presented,
            $"{state}: Presented 判定反了（期望 {(expectedPresented ? "真" : "假")}）");
        Assert.True(expectedSampled ? sampled : !sampled,
            $"{state}: SampleStats 判定反了（期望 {(expectedSampled ? "真" : "假")}）");
        // 对偶的另一半：被采样 ⇒ 已呈现。统计分布里绝不允许出现失败帧。
        if (sampled)
            Assert.True(presented, $"{state}: 被采样却不是已呈现");
    }

    [Fact]
    public void EveryInputCombination_MatchesTheDefinition_AndNeverSamplesAFailure()
    {
        // 8 种输入全排：不硬编码期望表，而是断言规则的定义本身。
        // 这样将来改规则会先撞上"定义变了"，而不是"表没跟着抄"。
        for (var bits = 0; bits < 8; bits++)
        {
            var leaseDisposed = (bits & 1) != 0;
            var presentationSucceeded = (bits & 2) != 0;
            var anyFailure = (bits & 4) != 0;
            var (presented, sampled) = ImpellerWindowRenderTarget.ClassifyFrameOutcome(
                leaseDisposed, presentationSucceeded, anyFailure);

            Assert.Equal(leaseDisposed && presentationSucceeded, presented);
            Assert.Equal(presented && !anyFailure, sampled);
            Assert.True(!sampled || presented, $"组合 {bits}: 采样必须蕴含已呈现");
            Assert.True(!(anyFailure && sampled), $"组合 {bits}: 有失败的帧不得被采样");
        }
    }

    // ---- ② PresentSucceeded：GL 帧三态（可实例化） ---------------------------

    /// <summary>假的平台会话：模仿 Avalonia EGL 会话（第二次 Dispose 抛）。</summary>
    private sealed class StrictSession : IDisposable
    {
        private int _disposeCount;
        public int DisposeCount => _disposeCount;
        private bool _monitoring = true;

        public void Dispose()
        {
            _disposeCount++;
            if (!_monitoring)
                throw new SynchronizationLockException(
                    "Object synchronization method was called from an unsynchronized block of code.");
            _monitoring = false;
        }
    }

    /// <summary>会话 Dispose 抛异常（swap 失败）的替身。</summary>
    private sealed class ThrowingSession : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("swap failed");
    }

    private static ImpellerFrame NewFrame(IDisposable session) =>
        new(
            (ImpellerSurface)FormatterServices.GetUninitializedObject(typeof(ImpellerSurface)),
            new PixelSize(3840, 2088),
            scaling: 1.5,
            isYFlipped: true,
            platformSession: session);

    [Fact]
    public void PresentSucceeded_IsFalseWhileTheLeaseIsOpen_AndTrueOnlyAfterASuccessfulPresent()
    {
        var frame = NewFrame(new StrictSession());
        Assert.False(frame.PresentSucceeded);   // 租约未交还：不得预支成功
        frame.Dispose();
        Assert.True(frame.PresentSucceeded);    // 成功帧
        frame.Dispose();                       // 幂等 no-op：取值保持
        Assert.True(frame.PresentSucceeded);
    }

    [Fact]
    public void PresentSucceeded_StaysFalseAfterAFailedPresent_EvenAcrossAnotherDispose()
    {
        // 失败 present 的对偶：不仅第一次读是 false，幂等的那一次也不得
        // 把失败改写成功（_disposed 已置位 → 提前返回）。
        var frame = NewFrame(new ThrowingSession());
        Assert.Throws<InvalidOperationException>(() => frame.Dispose());
        Assert.False(frame.PresentSucceeded);
        frame.Dispose();
        Assert.False(frame.PresentSucceeded);
    }

    [Fact]
    public void PresentSucceeded_IsPartOfThePublicContract_AndReadOnly()
    {
        // 它是判据来源，不是可写状态：租约之外的人不得把失败帧改成成功。
        var onInterface = typeof(IImpellerFrame).GetProperty("PresentSucceeded");
        Assert.NotNull(onInterface);
        Assert.Equal(typeof(bool), onInterface!.PropertyType);
        Assert.Null(onInterface!.GetSetMethod());

        foreach (var implementation in new[] { typeof(ImpellerFrame), typeof(ImpellerVulkanFrame) })
        {
            var property = implementation.GetProperty("PresentSucceeded");
            Assert.NotNull(property);
            Assert.Null(property!.GetSetMethod());
        }
    }

    // ---- ③ PresentSucceeded：Vulkan 帧（源码扫描，headless 无 swapchain） ----

    [Fact]
    public void VulkanFrame_ZeroReturnIsTheFailureDual_OfNonZeroSuccess()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerVulkanWindowSurface.cs"));
        var frameClass = all[all.IndexOf("public sealed class ImpellerVulkanFrame",
            StringComparison.Ordinal)..];
        var dispose = ExtractMethod(frameClass, "public void Dispose()");

        var zeroAt = dispose.IndexOf("if (presented == 0)", StringComparison.Ordinal);
        Assert.True(zeroAt >= 0, "Present 的返回码必须被显式判定");
        var failureBlock = ExtractBlock(dispose, zeroAt);

        var elseAt = dispose.IndexOf("else", zeroAt, StringComparison.Ordinal);
        Assert.True(elseAt > zeroAt, "成功分支必须是失败分支的 else（两态互斥）");
        var successBlock = ExtractBlock(dispose, elseAt);

        // 0 = 失败：进 device-lost 账本，且**不得**置成功。
        Assert.Contains("NotePresentFailure(presented)", failureBlock);
        Assert.DoesNotContain("_presentSucceeded", failureBlock);
        // 非零 = 成功：置真，且不走失败记账。
        Assert.Contains("_presentSucceeded = true", successBlock);
        Assert.DoesNotContain("NotePresentFailure", successBlock);
        // 全文件只有这一处置真（声明与属性 getter 是读侧）。
        Assert.Equal(1, CountOf(all, "_presentSucceeded = true"));
    }

    // ---- ④ 首帧诊断行与三态统计的文案一致性 --------------------------------

    [Fact]
    public void FirstFrameNote_IsGatedByTheSampledOutcome_NotByThePresentCounter()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerWindowRenderTarget.cs"));
        var create = ExtractMethod(all, "public IDrawingContextImpl CreateDrawingContext(");

        // 计数块只表达 present 成功，不得携带首帧文案。
        var countGate = create.IndexOf("if (framePresented)", StringComparison.Ordinal);
        Assert.True(countGate >= 0, "计数必须有显式门");
        var countBlock = ExtractBlock(create, countGate);
        Assert.Contains("_presentedFrames++", countBlock);
        Assert.DoesNotContain("frame-drawn", countBlock);

        // 首帧文案只允许出现在 frameSampled 门内（失败帧不得宣称 drawn+presented）。
        var sampleGate = create.IndexOf("if (frameSampled)", StringComparison.Ordinal);
        Assert.True(sampleGate >= 0, "采样必须有显式门");
        var sampleBlock = ExtractBlock(create, sampleGate);
        Assert.Contains("ImpellerFrameStats.EndFrame(", sampleBlock);
        Assert.Contains("frame-drawn", sampleBlock);
        Assert.Contains("drawn+presented", sampleBlock);

        // 回归：别再拿 presented 计数当"首次"判据（绘制失败但 present 成功的帧
        // 会先把计数推到 1，之后这条线永远不打印）。
        Assert.DoesNotContain("if (_presentedFrames == 1", create);
    }

    // ------------------------------------------------------------------
    // 工具（与 L223 / L291 / L335 同款：源码扫描守装配形状）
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

    /// <summary>花括号配平抽取方法体（含签名）。被抽取的方法里插值字符串花括号都成对。</summary>
    private static string ExtractMethod(string source, string methodSignature)
    {
        var start = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"源码里找不到方法签名：{methodSignature}");
        return ExtractBlock(source, start);
    }

    /// <summary>从 <paramref name="from"/> 起第一个 '{' 开始，花括号配平抽取一个块。</summary>
    private static string ExtractBlock(string source, int from)
    {
        var bodyStart = source.IndexOf('{', from);
        Assert.True(bodyStart > 0, "指定位置之后找不到块起始 '{'");
        var depth = 0;
        for (var i = bodyStart; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source[bodyStart..(i + 1)];
            }
        }

        throw new InvalidOperationException("块的花括号不配平");
    }
}
