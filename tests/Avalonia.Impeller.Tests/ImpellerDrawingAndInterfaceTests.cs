using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 绘制上下文与 IPlatformRenderInterface 的行为测试。
// DisplayList 记录是纯 CPU（原生库在场即可，无需 GPU context）；GPU context
// 探测按能力跳过（Assert.SkipWhen，Canvas3DGpuCapabilityTests 同款手法）。
// 像素真值：impeller 无回读 API——本层只能断言「记录不抛 + DL 产出非空 +
// 诚实失败路径真的抛」，GPU 光栅化归 I4 冒烟。
// ============================================================================

public class DrawingContextRecordingTests
{
    private static ImpellerRenderTargetBitmapImpl Record(Action<IDrawingContextImpl> draw,
        PixelSize? size = null)
    {
        var rt = new ImpellerRenderTargetBitmapImpl(size ?? new PixelSize(256, 256), new Vector(96, 96));
        var ctx = rt.CreateDrawingContext();
        draw(ctx);
        ctx.Dispose(); // Dispose 时 build DL 并回传
        return rt;
    }

    [Fact]
    public void Clear_ThenRects_RecordsNonEmptyDisplayList()
    {
        var rt = Record(ctx =>
        {
            ctx.Clear(Colors.Transparent);
            ctx.DrawRectangle(Brushes.CornflowerBlue, null, new Rect(10, 10, 100, 50));
            ctx.DrawRectangle(null, new Pen(Brushes.White, 2), new Rect(10, 10, 100, 50));
        });
        Assert.NotNull(rt.LastDisplayList);
        Assert.Equal(1, rt.Version);
        rt.LastDisplayList!.Dispose();
    }

    [Fact]
    public void RoundedRect_And_Ellipse_And_Line_Record()
    {
        var rt = Record(ctx =>
        {
            ctx.DrawEllipse(Brushes.Orange, new Pen(Brushes.Black, 1), new Rect(0, 0, 80, 40));
            ctx.DrawRectangle(Brushes.Green, null,
                new RoundedRect(new Rect(5, 5, 50, 50), 8));
            ctx.DrawLine(new Pen(Brushes.Red, 3), new Point(0, 0), new Point(200, 200));
        });
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void Transform_SetGet_RoundTripsThroughCache()
    {
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        var ctx = rt.CreateDrawingContext();
        var m = Matrix.CreateRotation(0.5) * Matrix.CreateTranslation(3, 4);
        ctx.Transform = m;
        Assert.Equal(m, ctx.Transform);
        ctx.Dispose();
    }

    [Fact]
    public void TransformedOps_Record()
    {
        var rt = Record(ctx =>
        {
            ctx.Transform = Matrix.CreateTranslation(32, 32);
            ctx.DrawRectangle(Brushes.Blue, null, new Rect(0, 0, 10, 10));
        });
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void PushPop_ClipOpacityLayerGeometryClip_PairsRecord()
    {
        // L335：名字里的 "Pairs" 此前没有判据（只断 DL 非空）。Push* 都落成
        // builder.Save()/SaveLayer，Pop* 落成 Restore()——每对之后 save 计数
        // 必须回到基线，否则后续绘制会被困在前一对的裁剪/图层里（DL 仍非空，
        // NotNull 看不出来）。
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(256, 256), new Vector(96, 96));
        var ctx = (ImpellerDrawingContextImpl)rt.CreateDrawingContext();
        var baseline = ctx.InternalBuilder!.GetSaveCount();

        using (var g = new ImpellerRenderInterface(probeForContext: false))
        {
            var clipGeo = g.CreateRectangleGeometry(new Rect(0, 0, 128, 128));
            ctx.PushGeometryClip(clipGeo);
            ctx.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 256, 256));
            ctx.PopGeometryClip();
        }
        Assert.Equal(baseline, ctx.InternalBuilder!.GetSaveCount());

        ctx.PushClip(new Rect(0, 0, 64, 64));
        ctx.DrawRectangle(Brushes.Green, null, new Rect(0, 0, 32, 32));
        ctx.PopClip();
        Assert.Equal(baseline, ctx.InternalBuilder!.GetSaveCount());

        ctx.PushOpacity(0.5, new Rect(0, 0, 64, 64));
        ctx.DrawRectangle(Brushes.Blue, null, new Rect(0, 0, 32, 32));
        ctx.PopOpacity();
        Assert.Equal(baseline, ctx.InternalBuilder!.GetSaveCount());

        ctx.PushLayer(new Rect(0, 0, 128, 128));
        ctx.DrawRectangle(Brushes.Yellow, null, new Rect(0, 0, 32, 32));
        ctx.PopLayer();
        Assert.Equal(baseline, ctx.InternalBuilder!.GetSaveCount());

        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void UnbalancedPop_Throws_AndDisposeStillProducesDL()
    {
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        var ctx = rt.CreateDrawingContext();
        Assert.Throws<InvalidOperationException>(ctx.PopClip);
        ctx.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 8, 8)); // 有内容，DL 必非空
        ctx.Dispose(); // 未配对 Push 为 0，正常收尾
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void DashedLine_TwoLengthStyle_UsesDashedLinePath()
    {
        var rt = Record(ctx =>
            ctx.DrawLine(
                new Pen(Brushes.Black, 2) { DashStyle = new DashStyle(new[] { 4d, 2d }, 0) },
                new Point(0, 0), new Point(100, 0)));
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void DashedGeometryStroke_FallsBackToSegments_DoesNotThrow()
    {
        // [R1] 虚线几何描边不再抛 NSE（评估 B-3：DashStudio/CAD 大量虚线 Pen）。
        // 降级为分段 DrawLine；本层断言「不抛 + DL 非空」，相位正确性归
        // R1EffectAndDrawContractTests 的 DashWalker 单测。
        using var g = new ImpellerRenderInterface(probeForContext: false);
        var geo = g.CreateRectangleGeometry(new Rect(0, 0, 10, 10));
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        var ctx = rt.CreateDrawingContext();
        ctx.DrawGeometry(
            Brushes.Red,
            new Pen(Brushes.Black, 2) { DashStyle = new DashStyle(new[] { 4d, 2d }, 0) },
            geo);
        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void LaneMembers_RouteToTheirPartials()
    {
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        var ctx = rt.CreateDrawingContext();
        // DrawBitmap 归 I2 分部：null 源在其参数校验路径上失败——证明调用真的
        // 进了 I2 的实现而不是核心分部。
        Assert.ThrowsAny<Exception>(() => ctx.DrawBitmap(null!, 1.0, default, default));
        // DrawGlyphRun 归 I3 分部（OnAfterConstruct 挂 GlyphRunHook）：null run 是
        // 安静 no-op（I3 的语义），不再抛——钩子已在场。
        ctx.DrawGlyphRun(Brushes.Black, null!);
        // [R1] PushOpacityMask 已实现（双 SaveLayer+DstIn，Skia 镜像）：
        // Push/Pop 成对不再抛，语义测试归 R1 契约文件。
        ctx.PushOpacityMask(Brushes.Black, new Rect(0, 0, 8, 8));
        ctx.PopOpacityMask();
        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void RenderTarget_SaveAndLock_Throw_NoReadback()
    {
        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96));
        Assert.Throws<NotSupportedException>(() => rt.Save(new MemoryStream(), null!));
        Assert.Throws<NotSupportedException>(() => rt.Lock());
        Assert.Throws<NotSupportedException>(() =>
            new ImpellerOffscreenLayerImpl(new PixelSize(8, 8), new Vector(96, 96)).Lock());
    }
}

public class ContextCapabilityTests
{
    /// <summary>本机能力探测（缓存在进程内，避免每条用例都起 context）。</summary>
    private static (bool Capable, string Reason, ImpellerContext? Context) ProbeOnce()
    {
        var (context, diag) = ImpellerContextFactory.TryCreateVulkan();
        if (context is not null)
            return (true, "Vulkan context 可创建。", context);

        var (esContext, esDiag) = ImpellerContextFactory.TryCreateOpenGLES();
        if (esContext is not null)
            return (true, "OpenGLES context 可创建。", esContext);

        return (false, $"Vulkan: {diag} / OpenGLES: {esDiag}", null);
    }

    [Fact]
    public void ContextFactory_Probe_ReportIsReadable()
    {
        // 只验证报告机制本身可运行且不抛——内容随机器而变。
        var report = ImpellerContextFactory.Probe();
        Assert.Contains("Vulkan", report);
        Assert.Contains("OpenGLES", report);
        Assert.Contains("Metal", report);
    }

    [Fact]
    public void Context_WhenCapable_CanBuildDisplayList()
    {
        var (capable, reason, context) = ProbeOnce();
        Assert.SkipWhen(!capable, $"本机无可用 GPU context：{reason}");
        try
        {
            Assert.NotNull(context);
            using var builder = ImpellerDisplayListBuilder.New(null);
            using var paint = ImpellerPaint.New();
            paint.SetColor(PaintMapper.ToImpellerColor(Colors.Purple));
            builder.DrawRect(new ImpellerRect(0, 0, 64, 64), paint);
            using var dl = builder.CreateDisplayListNew();
            Assert.NotNull(dl);
        }
        finally
        {
            context!.Dispose();
        }
    }

    [Fact]
    public void RenderInterface_AutoProbe_ReportRecordsAttempts()
    {
        using var api = new ImpellerRenderInterface();
        Assert.NotEmpty(api.StartupReport);
        // 有无 context 都不该崩；几何路径 CPU-only 也可用。
        var geo = api.CreateStreamGeometry();
        Assert.NotNull(geo);
    }
}

public class RenderInterfaceContractTests
{
    private static ImpellerRenderInterface CreateCpuOnly() => new(probeForContext: false);

    [Fact]
    public void Capabilities_AreHonest()
    {
        using var api = CreateCpuOnly();
        Assert.True(api.SupportsIndividualRoundRects);
        Assert.Equal(PixelFormat.Rgba8888, api.DefaultPixelFormat);
        Assert.False(api.SupportsRegions);
    }

    [Fact]
    public void IsSupportedBitmapPixelFormat_MatchesPixelConverters_Exactly()
    {
        // P1-11 回归（2026-11-18）：此前 IsSupportedBitmapPixelFormat 只认
        // Rgba8888，而 PixelConverters（真正干活的转换表）支持 7 种——能力询问
        // 与实现互相矛盾，WriteableBitmap(Bgra8888) 这类真实请求在门口就被拒。
        // 这里把两边逐格式对齐钉住：任何一边加/删格式，这条先红。
        using var api = CreateCpuOnly();
        var supportedFormats = new[]
        {
            PixelFormats.Rgba8888, PixelFormats.Bgra8888, PixelFormats.Rgb32,
            PixelFormats.Rgb565, PixelFormats.Bgr24, PixelFormats.Rgb24, PixelFormats.Bgr32,
        };
        foreach (var format in supportedFormats)
        {
            Assert.True(api.IsSupportedBitmapPixelFormat(format),
                $"{format} 在 PixelConverters 里可转换，能力询问必须一致");
            Assert.True(Avalonia.Impeller.Media.PixelConverters.IsSupported(format));
        }

        // 明确不支持的三族（与 PixelConvertersTests 的边界表一致）。
        foreach (var format in new[] { PixelFormats.Gray8, PixelFormats.Gray16, PixelFormats.Rgba64 })
            Assert.False(api.IsSupportedBitmapPixelFormat(format), $"{format} 不应被报为支持");
    }

    [Fact]
    public void SimpleGeometries_ProduceWorkingImpls()
    {
        using var api = CreateCpuOnly();
        var rect = api.CreateRectangleGeometry(new Rect(0, 0, 10, 20));
        Assert.Equal(10, rect.Bounds.Width, 2);
        Assert.Equal(20, rect.Bounds.Height, 2);

        var line = api.CreateLineGeometry(new Point(0, 0), new Point(30, 40));
        Assert.Equal(50, line.ContourLength, 1);

        var ellipse = api.CreateEllipseGeometry(new Rect(0, 0, 10, 10));
        Assert.True(ellipse.FillContains(new Point(5, 5)));
    }

    [Fact]
    public void OffscreenRenderTarget_ThroughBackendContext_RecordsDL()
    {
        using var api = CreateCpuOnly();
        using var backend = api.CreateBackendContext(null);
        var layer = backend.CreateOffscreenRenderTarget(new PixelSize(64, 64), new Vector(96, 96), true);
        Assert.False(layer.CanBlit);
        using (var ctx = layer.CreateDrawingContext())
        {
            ctx.Clear(Colors.Black);
            ctx.DrawRectangle(Brushes.HotPink, null, new Rect(8, 8, 48, 48));
        }

        var impellerLayer = Assert.IsType<ImpellerOffscreenLayerImpl>(layer);
        Assert.NotNull(impellerLayer.LastDisplayList);
        impellerLayer.LastDisplayList!.Dispose();
    }

    [Fact]
    public void WindowRenderTarget_EmptySurfaces_FailsHonestly_WithoutThrowingIntoRenderLoop()
    {
        // P0-3（2026-11-18）改写了这条契约：此前空 surfaces 直接抛
        // NotSupportedException——而 Avalonia 12.1.1 的 ServerCompositionTarget
        // 只捕获 RenderTargetNotReadyException/CorruptedException，其它异常每帧
        // 爬进 ServerCompositor.RenderCore（渲染循环被淹没、窗口全空）。
        // 现在的契约是：**不抛**，返回一个恒 NotReady 的诚实替身；失败原因进
        // ImpellerBackendDiagnostics.WindowFailureReason，Describe() 变成
        // "Impeller (selected but window failed: …)"。这里同时钉住两件事：
        //   ① CreateRenderTarget 不抛；
        //   ② 替身是"等待可用"状态（compositor 的等待分支），不是"就绪"也不是"损坏"
        //      （损坏会触发每帧 Dispose+重建）。
        using var api = CreateCpuOnly();
        using var backend = api.CreateBackendContext(null);
        using var target = backend.CreateRenderTarget(
            Array.Empty<Avalonia.Platform.Surfaces.IPlatformRenderSurface>());

        Assert.NotNull(target);
        Assert.False(target.PlatformRenderTargetState.IsReady,
            "窗口失败时的替身必须报 NotReady（compositor 据此等待而不是绘制）");
        Assert.False(target.PlatformRenderTargetState.IsCorrupted,
            "替身不是损坏——IsCorrupted 会让 compositor 每帧 Dispose+重建");
        Assert.False(target.PlatformRenderTargetState.WillWakeUpRenderLoopWhenReady,
            "替身不会自己好（重建代价高且失败原因不会自愈），不该占用唤醒通道");

        // 替身自带原因（Describe()/日志里那一段的来源）。进程级 WindowFailureReason
        // 的端到端断言在 R6（串行集合）里做——这里是并行可跑的本地事实。
        var unavailable = Assert.IsType<ImpellerUnavailableRenderTarget>(target);
        Assert.False(string.IsNullOrEmpty(unavailable.Reason));
    }

    [Fact]
    public void BitmapFamily_IsLaneGated_I2()
    {
        using var api = CreateCpuOnly();
        Assert.Throws<NotSupportedException>(() => api.LoadBitmap(new MemoryStream()));
        Assert.Throws<NotSupportedException>(() => api.LoadBitmap("x.png"));
        Assert.Throws<NotSupportedException>(() =>
            api.CreateWriteableBitmap(new PixelSize(1, 1), default, PixelFormat.Rgba8888, AlphaFormat.Premul));
        Assert.Throws<NotSupportedException>(() =>
            api.ResizeBitmap(null!, new PixelSize(1, 1)));
        Assert.Throws<NotSupportedException>(() =>
            api.LoadBitmap(PixelFormat.Rgba8888, AlphaFormat.Premul, IntPtr.Zero, new PixelSize(1, 1), default, 4));
    }

    [Fact]
    public void GlyphRunFamily_IsLaneGated_I3()
    {
        using var api = CreateCpuOnly();
        Assert.Throws<NotSupportedException>(() => api.CreateGlyphRun(null!, 12, Array.Empty<Avalonia.Media.TextFormatting.GlyphInfo>(), default));
        Assert.Throws<NotSupportedException>(() => api.BuildGlyphRunGeometry(null!));
    }

    [Fact]
    public void BitmapHooks_RouteToLane()
    {
        using var api = CreateCpuOnly();
        var called = false;
        api.BitmapHooks = new ImpellerBitmapHooks
        {
            StreamBitmapLoader = _ =>
            {
                called = true;
                return null!;
            },
        };
        // hook 被调用且其返回值原样透传（返回 null 是 hook 作者的 bug，不由接口层兜底）
        Assert.Null(api.LoadBitmap(new MemoryStream()));
        Assert.True(called);
    }
}
