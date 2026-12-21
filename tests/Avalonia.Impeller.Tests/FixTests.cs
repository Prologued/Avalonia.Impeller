using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L29（2026-11-23，补位车道）——三个上游缺陷修复的钉住用例（lane-queue/L13-shared）：
//
//   F2 PushGeometryClip 掩码仿真：产品几何裁剪的边界必须是**几何形状本身**
//     （真椭圆对角归一化半径 ≈0.71），不是 native ClipPath 的包围盒退化（=1.00）；
//     掩码必须画在 Push 时刻的变换里（变换后裁剪不漂移）。
//   F1 RTB 离屏录制借 context：null-context RTB（headless 形状）CreateDrawingContext
//     → DrawBitmap 不再在 RequireContext 抛，像素真读回（录制期 MakeCurrent 由
//     产品借出作用域承担——测试线程自己不碰 GL）。
//   F3 fence 运行期 NULL 降级：栅栏结论被摆成"不可用"时 TryRender/TryBeginReadback
//     **成功**（同步直读降级）而不是抛——用测试接缝确定性复现（fence 健康的机器
//     上也强制走这条路径）。
//
// 全部 GPU 门控（无 EGL/native 时诚实 Skip——环境能力不是产品回归）。
// 根因与数字：docs/audits/2026-11-23-L29-impeller-fixes.md。
// ============================================================================

[Collection("Impeller Gpu Serial")] // 进程唯一离屏 GLES 栈 + 进程静态测试接缝。
public sealed class FixTests
{
    private readonly ITestOutputHelper _log;
    public FixTests(ITestOutputHelper log) => _log = log;

    // ---- F2：几何裁剪 = 几何形状 ------------------------------------------------

    /// <summary>产品 PushGeometryClip 的对角归一化边界：真椭圆 ≈0.71（√0.5），
    /// native ClipPath 的包围盒退化 = 1.00。断言落在真椭圆一侧——修复回退成
    /// 直接 ClipPath 时本用例红（对角裁剪区偏大至 √2−1≈41% 的回归）。</summary>
    [Fact]
    public void GeometryClip_Boundary_IsEllipseNotBounds()
    {
        var chain = L13.OwnGlChain.Shared;
        Assert.SkipUnless(chain.IsAvailable(out var chainReason), $"自有 GL 链不可用：{chainReason}");
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.IsAvailable(out var offscreenReason),
            $"产品离屏不可用：{offscreenReason}");

        var size = new PixelSize(96, 96);
        var bounds = new Rect(20, 20, 56, 56);
        var frame = RenderProductClipFrame(size, bounds, Matrix.Identity, Matrix.Identity);
        var r = DiagonalRadiusNormalized(frame, size);
        _log.WriteLine($"[L29-F2] 对角归一化半径 = {r:F2}（真椭圆 0.71；包围盒退化 1.00）");
        Assert.True(r is > 0.55 and < 0.85,
            $"几何裁剪边界呈包围盒形状（对角 t={r:F2}，真椭圆应 ≈0.71）——L13-F2 回归：native ClipPath 退化又进了产品路径");
    }

    /// <summary>掩码必须画在 **Push 时刻**的变换里：变换下推裁剪、内容按别的变换
    /// 画，裁剪区跟着 Push 时刻走（Skia clipPath 语义）。判别点：平移 +10 后的
    /// 椭圆左缘 (30,48) 仍是内容色，而未平移椭圆内、平移椭圆外的 (26,48) 不是。</summary>
    [Fact]
    public void GeometryClip_MaskUses_PushTimeTransform()
    {
        var chain = L13.OwnGlChain.Shared;
        Assert.SkipUnless(chain.IsAvailable(out var chainReason), $"自有 GL 链不可用：{chainReason}");
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.IsAvailable(out var offscreenReason),
            $"产品离屏不可用：{offscreenReason}");

        var size = new PixelSize(96, 96);
        var bounds = new Rect(20, 20, 56, 56);
        var pushTransform = Matrix.CreateTranslation(10, 0);
        var frame = RenderProductClipFrame(size, bounds, pushTransform, Matrix.Identity);

        // 平移后椭圆中心 (58,48)，rx=28：左缘到 x=30。
        Assert.True(IsGreen(frame, size, 34, 48), "(34,48) 应在平移后的裁剪椭圆内（绿）");
        // (26,48)：距平移中心 32>28 → 裁掉；距未平移中心 22<28 → 若掩码画错变换会是绿的。
        Assert.False(IsGreen(frame, size, 26, 48), "(26,48) 不应出现内容——掩码画在了 Push 时刻以外的变换里（裁剪漂移）");
    }

    /// <summary>Push/Pop 配对后的 save 计数平衡（结构面，无 GPU 也能跑——
    /// 掩码仿真的 SaveLayer/Restore 记账必须自洽）。</summary>
    [Fact]
    public void GeometryClip_PushPop_SaveCountBalanced()
    {
        var rtb = new ImpellerRenderTargetBitmapImpl(new PixelSize(32, 32), new Vector(96, 96));
        var ctx = (ImpellerDrawingContextImpl)rtb.CreateDrawingContext();
        try
        {
            var baseline = ctx.InternalBuilder!.GetSaveCount();
            var api = new ImpellerRenderInterface(probeForContext: false);
            var geometry = api.CreateEllipseGeometry(new Rect(2, 2, 28, 28));
            ctx.PushGeometryClip(geometry);
            ctx.DrawRectangle(Brushes.Green, null, new RoundedRect(new Rect(0, 0, 32, 32)));
            ctx.PopGeometryClip();
            Assert.Equal(baseline, ctx.InternalBuilder!.GetSaveCount());
        }
        finally
        {
            ctx.Dispose();
            rtb.Dispose();
        }
    }

    // ---- F1：RTB 离屏录制借 context ---------------------------------------------

    /// <summary>headless 形状（无窗口/无注入 context）的 RTB：CreateDrawingContext →
    /// DrawBitmap 全链不再抛（旧行为：RequireContext "缝隙尚未接线"），且像素
    /// 真读回（位图区域 = 位图内容，其余 = Clear 色）。测试线程全程不 MakeCurrent
    /// ——录制期的 GL current 由产品借出作用域（TryBeginRecording）承担。</summary>
    [Fact]
    public void RtbHeadless_DrawBitmap_ReadsBackRealPixels()
    {
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.IsAvailable(out var offscreenReason),
            $"产品离屏不可用：{offscreenReason}");

        var size = new PixelSize(48, 48);
        using var rtb = new ImpellerRenderTargetBitmapImpl(size, new Vector(96, 96));
        // 12x12 纯蓝位图（ImpellerBitmapImpl：紧密 RGBA8888 预乘，全不透明=同 straight）。
        const int bw = 12, bh = 12;
        var blue = new byte[bw * bh * 4];
        for (var i = 0; i < bw * bh; i++)
        {
            blue[i * 4] = 30;
            blue[i * 4 + 1] = 60;
            blue[i * 4 + 2] = 220;
            blue[i * 4 + 3] = 255;
        }
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(bw, bh), new Vector(96, 96), blue);

        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.Clear(Colors.White);
            ctx.DrawBitmap(bitmap, 1.0, new Rect(0, 0, bw, bh), new Rect(8, 8, bw, bh));
        }

        using var fb = rtb.Lock();
        var w = fb.Size.Width;
        var ptr = fb.Address;
        byte Px(int x, int y, int c) => System.Runtime.InteropServices.Marshal.ReadByte(ptr, (y * w + x) * 4 + c);
        Assert.True(Math.Abs(Px(14, 14, 2) - 220) < 24 && Math.Abs(Px(14, 14, 0) - 30) < 24,
            $"位图区域应显示位图蓝色（读到 R={Px(14, 14, 0)} B={Px(14, 14, 2)}）——纹理上传/渲染链断了");
        Assert.True(Px(2, 2, 0) > 230 && Px(2, 2, 1) > 230 && Px(2, 2, 2) > 230,
            "非位图区域应保持 Clear 白色（掩码层泄漏/整帧被染色？）");
    }

    // ---- F3：fence 运行期 NULL 降级同步 -------------------------------------------

    /// <summary>栅栏结论摆成"不可用"（本机 2026-11-22 起的真实形状；接缝确定性
    /// 复现，fence 健康机器同样走这条）时：TryRender **成功**且像素正确——
    /// 旧行为是 EnqueueReadback 抛 "glFenceSync returned NULL" → 整条离屏导出断。</summary>
    [Fact]
    public void FenceUnavailable_TryRender_DegradesToSync_WithCorrectPixels()
    {
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.IsAvailable(out var offscreenReason),
            $"产品离屏不可用：{offscreenReason}");

        var size = new PixelSize(32, 24);
        using var dl = DTestDls.Filled(size);
        var pixels = new byte[(long)size.Width * size.Height * 4];

        ImpellerOffscreenRenderer.OverrideFenceProbeForTests(false, "L29 测试强制：模拟 glFenceSync 运行期 NULL");
        try
        {
            Assert.True(
                ImpellerOffscreenRenderer.TryRender(dl, size, pixels, out var reason),
                $"栅栏不可用时 TryRender 应降级同步直读而不是失败：{reason}");
        }
        finally
        {
            ImpellerOffscreenRenderer.OverrideFenceProbeForTests(null);
        }

        // 像素正确性：DTestDls.Filled = 全幅 (200,40,40)。
        Assert.True(
            Math.Abs(pixels[0] - 200) < 24 && Math.Abs(pixels[1] - 40) < 24 && Math.Abs(pixels[2] - 40) < 24,
            $"同步降级路径的像素不正确（首像素 R={pixels[0]} G={pixels[1]} B={pixels[2]}）");
    }

    /// <summary>批量接缝同款：栅栏不可用时 TryBeginReadback 返回**预完成票据**
    /// （Begin 内同步读回），CompleteReadback 对它幂等成功。</summary>
    [Fact]
    public void FenceUnavailable_BeginReadback_ReturnsPrecompletedTicket()
    {
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.IsAvailable(out var offscreenReason),
            $"产品离屏不可用：{offscreenReason}");

        var size = new PixelSize(32, 24);
        using var dl = DTestDls.Filled(size);
        var pixels = new byte[(long)size.Width * size.Height * 4];

        ImpellerOffscreenRenderer.OverrideFenceProbeForTests(false, "L29 测试强制：模拟 glFenceSync 运行期 NULL");
        try
        {
            Assert.True(
                ImpellerOffscreenRenderer.TryBeginReadback(dl, size, pixels, out var ticket, out var reason),
                $"栅栏不可用时 TryBeginReadback 应降级同步完成而不是失败：{reason}");
            try
            {
                Assert.NotNull(ticket);
                Assert.True(ImpellerOffscreenRenderer.CompleteReadback(ticket!, out var completeReason),
                    $"预完成票据的 Complete 应幂等成功：{completeReason}");
            }
            finally
            {
                ticket?.Dispose();
            }
        }
        finally
        {
            ImpellerOffscreenRenderer.OverrideFenceProbeForTests(null);
        }

        Assert.True(Math.Abs(pixels[0] - 200) < 24, "降级路径的像素不正确");
    }

    // ---- 共用 -------------------------------------------------------------------

    /// <summary>产品路径录一帧"几何裁剪 + 满幅内容"并渲染：pushTransform 是
    /// PushGeometryClip 时刻的 ctx.Transform；contentTransform 是内容绘制的变换。</summary>
    private static byte[] RenderProductClipFrame(
        PixelSize size, Rect bounds, Matrix pushTransform, Matrix contentTransform)
    {
        ImpellerDisplayList? dl = null;
        var api = new ImpellerRenderInterface(probeForContext: false);
        var ctx = new ImpellerDrawingContextImpl(size, context: null, built => dl = built);
        try
        {
            ctx.Clear(Colors.White);
            var geometry = api.CreateEllipseGeometry(bounds);
            ctx.Transform = pushTransform;
            ctx.PushGeometryClip(geometry);
            ctx.Transform = contentTransform;
            ctx.DrawRectangle(
                new SolidColorBrush(Color.FromRgb(30, 160, 60)), null, new RoundedRect(new Rect(0, 0, 96, 96)));
            ctx.PopGeometryClip();
            ctx.Transform = Matrix.Identity;
        }
        finally
        {
            ctx.Dispose();
            api.Dispose();
        }

        Assert.NotNull(dl);
        var chain = L13.OwnGlChain.Shared;
        var buf = new byte[size.Width * size.Height * 4];
        Assert.True(chain.TryRender(dl!, size, buf, out var reason), $"自有链渲染失败：{reason}");
        dl!.Dispose();
        return buf;
    }

    /// <summary>45° 对角（每轴步进 t·r）内容半径——L13 首报同口径。</summary>
    private static double DiagonalRadiusNormalized(byte[] rgba, PixelSize size)
    {
        var dim = size.Width;
        var cx = dim / 2.0;
        var cy = size.Height / 2.0;
        const double r = 28.0;
        var maxT = 0.0;
        foreach (var (dx, dy) in new[] { (1, 1), (-1, 1), (1, -1), (-1, -1) })
        {
            for (var i = 0; i <= 140; i++)
            {
                var t = i / 100.0;
                var x = (int)Math.Round(cx + dx * t * r);
                var y = (int)Math.Round(cy + dy * t * r);
                if (x < 0 || y < 0 || x >= dim || y >= size.Height) break;
                if (IsGreenAt(rgba, size, x, y) && t > maxT) maxT = t;
            }
        }
        return maxT;
    }

    private static bool IsGreen(byte[] rgba, PixelSize size, int x, int y) => IsGreenAt(rgba, size, x, y);

    private static bool IsGreenAt(byte[] rgba, PixelSize size, int x, int y)
    {
        var idx = (y * size.Width + x) * 4;
        return rgba[idx + 1] > 100 && rgba[idx] < 100;
    }
}
