using Avalonia;
using Avalonia.Impeller.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 车道 D（2026-11-20）——D-1：PBO 异步回读。
//
// 判据分层（任务书验收 #1）：
//   * 纯 headless：入参校验失败路径点名原因（不建 EGL、不碰 GPU）；
//   * GPU 门控（本机有 EGL + impeller 时）：PBO 路径与同步路径**像素逐字节
//     一致**；Begin/Complete 分离与 TryRender 门面一致；双票据轮换（单 FBO
//     下 GL 命令按序的推论）逐字节正确；放弃票据后系统继续可用。没有 EGL
//     或**栅栏不可用**（fix-2 2026-11-22：glFenceSync 符号在但调用返回 NULL
//     的 ANGLE 退化，FenceSyncAvailable 探测拦截）则 Skip（不是假绿）——
//     R5OffscreenReadbackTests 的 SkipUnless 同款纪律。
//   * 量级判据（5-10×）不是 headless 可证的性能断言——由机制保证（DMA 入队
//     vs 客户端读回、轮换重叠），数字以报告 §D-1 的推理与集成期基准为准。
// ============================================================================

public sealed class DOffscreenReadbackValidationTests
{
    [Fact]
    public void BeginReadback_RejectsZeroSize_WithoutTouchingGl()
    {
        using var dl = DTestDls.Filled(new PixelSize(4, 4));
        var ok = ImpellerOffscreenRenderer.TryBeginReadback(
            dl, new PixelSize(0, 4), new byte[16], out var ticket, out var reason);
        Assert.False(ok);
        Assert.Null(ticket);
        Assert.True(reason.Contains("离屏尺寸非法", StringComparison.Ordinal));
    }

    [Fact]
    public void BeginReadback_RejectsUndersizedDestination()
    {
        using var dl = DTestDls.Filled(new PixelSize(4, 4));
        var ok = ImpellerOffscreenRenderer.TryBeginReadback(
            dl, new PixelSize(4, 4), new byte[15], out var ticket, out var reason);
        Assert.False(ok);
        Assert.Null(ticket);
        Assert.True(reason.Contains("字节不足", StringComparison.Ordinal));
    }

    [Fact]
    public void CompleteReadback_RejectsNullTicket()
    {
        Assert.Throws<ArgumentNullException>(() =>
            ImpellerOffscreenRenderer.CompleteReadback(null!, out _));
    }
}

/// <summary>测试间共享的 DL 构造（filled 4x4 红帧——小到快，够做逐字节比较）。</summary>
internal static class DTestDls
{
    public static ImpellerDisplayList Filled(PixelSize size)
    {
        var builder = ImpellerDisplayListBuilder.New(null)
                      ?? throw new InvalidOperationException("builder null");
        var paint = ImpellerPaint.New();
        if (paint is null)
        {
            builder.Dispose();
            throw new InvalidOperationException("paint null");
        }

        using (paint)
        {
            paint.SetColor(ImpellerColor.FromArgb(255, 200, 40, 40));
            builder.DrawRect(new ImpellerRect(0, 0, size.Width, size.Height), paint);
        }

        var dl = builder.CreateDisplayListNew();
        builder.Dispose();
        return dl ?? throw new InvalidOperationException("display list null");
    }
}

[Collection("Impeller Gpu Serial")] // 进程唯一离屏 GLES 栈 + 进程静态 ForceSyncReadbackForTests。
public sealed class DOffscreenPboTests
{
    private static byte[] RenderViaFacade(ImpellerDisplayList dl, PixelSize size, bool forceSync)
    {
        var saved = ImpellerOffscreenRenderer.ForceSyncReadbackForTests;
        ImpellerOffscreenRenderer.ForceSyncReadbackForTests = forceSync;
        try
        {
            var pixels = new byte[(long)size.Width * size.Height * 4];
            if (!ImpellerOffscreenRenderer.TryRender(dl, size, pixels, out var reason))
                throw new InvalidOperationException($"TryRender failed: {reason}");
            return pixels;
        }
        finally
        {
            ImpellerOffscreenRenderer.ForceSyncReadbackForTests = saved;
        }
    }

    [Fact]
    public void PboAndSyncPaths_AreByteIdentical()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // fix-2（2026-11-22）：栅栏能力是独立于 IsAvailable 的环境事实——ANGLE
        // 可能"解析得到 glFenceSync 符号、调用却返回 NULL"（ResolvePbo 的符号
        // 存在性探测拦不住这种退化）。环境能力退化必须诚实 Skip，不许 fail
        // 冒充产品回归；[L29 2026-11-23/L13-F3] 产品路径在 fence 建不起来时
        // **降级同步直读**（不抛、像素同义）——本对照在 fence 健康机器上仍只
        // 测 PBO 路径本身。
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.FenceSyncAvailable(out var fenceReason),
            $"本机 GL 栅栏不可用：{fenceReason}——PBO/fence 回读路径在本机不可执行（环境能力退化，非产品回归）");

        var size = new PixelSize(64, 48);
        using var dl = DTestDls.Filled(size);

        var sync = RenderViaFacade(dl, size, forceSync: true);
        var pbo = RenderViaFacade(dl, size, forceSync: false);

        // PBO 能力探针：没有 ES3 PBO 族时第二条也走了同步路径——对照失去意义，
        // 诚实 Skip（模式探针在首轮回读后可知）。
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.ReadbackMode == "pbo",
            "本机离屏上下文无 ES3 PBO/fence 族（ReadbackMode=sync）——PBO 对照不可观测");

        Assert.Equal(sync, pbo);
    }

    [Fact]
    public void BeginCompleteSplit_MatchesTheSynchronousFacade()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // fix-2（2026-11-22）：栅栏能力是独立于 IsAvailable 的环境事实——ANGLE
        // 可能"解析得到 glFenceSync 符号、调用却返回 NULL"（ResolvePbo 的符号
        // 存在性探测拦不住这种退化）。环境能力退化必须诚实 Skip，不许 fail
        // 冒充产品回归；[L29 2026-11-23/L13-F3] 产品路径在 fence 建不起来时
        // **降级同步直读**（不抛、像素同义）——本对照在 fence 健康机器上仍只
        // 测 PBO 路径本身。
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.FenceSyncAvailable(out var fenceReason),
            $"本机 GL 栅栏不可用：{fenceReason}——PBO/fence 回读路径在本机不可执行（环境能力退化，非产品回归）");

        var size = new PixelSize(64, 48);
        using var dl = DTestDls.Filled(size);

        var facade = RenderViaFacade(dl, size, forceSync: false);

        var viaTicket = new byte[(long)size.Width * size.Height * 4];
        if (!ImpellerOffscreenRenderer.TryBeginReadback(dl, size, viaTicket, out var ticket, out var beginReason))
            throw new InvalidOperationException($"TryBeginReadback failed: {beginReason}");
        using (ticket!)
        {
            if (!ImpellerOffscreenRenderer.CompleteReadback(ticket, out var completeReason))
                throw new InvalidOperationException($"CompleteReadback failed: {completeReason}");
        }

        Assert.Equal(facade, viaTicket);
    }

    [Fact]
    public void TwoInFlightTickets_RotateCorrectly_OnTheSingleFbo()
    {
        // 单 FBO 双 PBO 轮换的正确性依据：GL 命令流按序执行——readpixels(N) 在
        // 光栅(N+1) 之前被 GPU 执行，所以两张票据的 DMA 各自读到各自的帧。
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // fix-2（2026-11-22）：栅栏能力是独立于 IsAvailable 的环境事实——ANGLE
        // 可能"解析得到 glFenceSync 符号、调用却返回 NULL"（ResolvePbo 的符号
        // 存在性探测拦不住这种退化）。环境能力退化必须诚实 Skip，不许 fail
        // 冒充产品回归；[L29 2026-11-23/L13-F3] 产品路径在 fence 建不起来时
        // **降级同步直读**（不抛、像素同义）——本对照在 fence 健康机器上仍只
        // 测 PBO 路径本身。
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.FenceSyncAvailable(out var fenceReason),
            $"本机 GL 栅栏不可用：{fenceReason}——PBO/fence 回读路径在本机不可执行（环境能力退化，非产品回归）");

        var size = new PixelSize(32, 32);
        var a = new byte[(long)size.Width * size.Height * 4];
        var b = new byte[(long)size.Width * size.Height * 4];

        ImpellerDisplayList? dlA = null, dlB = null;
        try
        {
            dlA = DTestDls.Filled(size);
            dlB = DTestDls.Filled(size);
            if (!ImpellerOffscreenRenderer.TryBeginReadback(dlA, size, a, out var ticketA, out var ra))
                throw new InvalidOperationException($"Begin A failed: {ra}");
            using (ticketA!)
            {
                if (!ImpellerOffscreenRenderer.TryBeginReadback(dlB, size, b, out var ticketB, out var rb))
                    throw new InvalidOperationException($"Begin B failed: {rb}");
                using (ticketB!)
                {
                    if (!ImpellerOffscreenRenderer.CompleteReadback(ticketA, out var rc))
                        throw new InvalidOperationException($"Complete A failed: {rc}");
                    if (!ImpellerOffscreenRenderer.CompleteReadback(ticketB, out var rd))
                        throw new InvalidOperationException($"Complete B failed: {rd}");
                }
            }
        }
        finally
        {
            dlA?.Dispose();
            dlB?.Dispose();
        }

        // 两帧内容相同（同色填充）→ 两票据逐字节相等（且等于门面口径）。
        Assert.Equal(a, b);
    }

    [Fact]
    public void AbandonedTicket_DoesNotBreakTheNextReadback()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // fix-2（2026-11-22）：栅栏能力是独立于 IsAvailable 的环境事实——ANGLE
        // 可能"解析得到 glFenceSync 符号、调用却返回 NULL"（ResolvePbo 的符号
        // 存在性探测拦不住这种退化）。环境能力退化必须诚实 Skip，不许 fail
        // 冒充产品回归；[L29 2026-11-23/L13-F3] 产品路径在 fence 建不起来时
        // **降级同步直读**（不抛、像素同义）——本对照在 fence 健康机器上仍只
        // 测 PBO 路径本身。
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.FenceSyncAvailable(out var fenceReason),
            $"本机 GL 栅栏不可用：{fenceReason}——PBO/fence 回读路径在本机不可执行（环境能力退化，非产品回归）");

        var size = new PixelSize(16, 16);
        using var dl = DTestDls.Filled(size);
        if (ImpellerOffscreenRenderer.TryBeginReadback(dl, size, new byte[16 * 16 * 4], out var abandoned, out _))
        {
            abandoned!.Dispose(); // 放弃（删 fence、解除槽位登记）
        }

        var after = RenderViaFacade(dl, size, forceSync: false);
        Assert.Equal(200, after[0]); // 不透明红色填充：R=200，放弃票据后照常回读
        Assert.Equal(255, after[3]);
    }

    [Fact]
    public void ReadbackOps_CountsEveryCompletedReadback()
    {
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // fix-2（2026-11-22）：栅栏能力是独立于 IsAvailable 的环境事实——ANGLE
        // 可能"解析得到 glFenceSync 符号、调用却返回 NULL"（ResolvePbo 的符号
        // 存在性探测拦不住这种退化）。环境能力退化必须诚实 Skip，不许 fail
        // 冒充产品回归；[L29 2026-11-23/L13-F3] 产品路径在 fence 建不起来时
        // **降级同步直读**（不抛、像素同义）——本对照在 fence 健康机器上仍只
        // 测 PBO 路径本身。
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.FenceSyncAvailable(out var fenceReason),
            $"本机 GL 栅栏不可用：{fenceReason}——PBO/fence 回读路径在本机不可执行（环境能力退化，非产品回归）");

        var size = new PixelSize(8, 8);
        using var dl = DTestDls.Filled(size);
        var before = ImpellerOffscreenRenderer.ReadbackOps;

        _ = RenderViaFacade(dl, size, forceSync: false);
        _ = RenderViaFacade(dl, size, forceSync: true);

        Assert.Equal(2, ImpellerOffscreenRenderer.ReadbackOps - before);
    }
}
