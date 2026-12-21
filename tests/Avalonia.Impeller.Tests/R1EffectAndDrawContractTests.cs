using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// [R1 车道 2026-11-18] 效果契约与绘制正确性门禁。
// 评估报告 B-1/B-2/B-3 + §A 缺口的 DL 层回归：全部纯 CPU（DisplayList 记录，
// 无需 GPU context）；像素真值仍归 I4 冒烟（C API 无回读）。
// 观察接缝：ctx.InternalBuilder（InternalsVisibleTo）上的 GetSaveCount/
// GetTransform —— save 计数平衡是「Push/Pop 语义对齐 Skia」的可断言代理。
// ============================================================================

public class R1EffectPipelineTests
{
    private static (ImpellerRenderTargetBitmapImpl Rt, ImpellerDrawingContextImpl Ctx) Record(PixelSize? size = null)
    {
        var rt = new ImpellerRenderTargetBitmapImpl(size ?? new PixelSize(128, 128), new Vector(96, 96));
        return (rt, (ImpellerDrawingContextImpl)rt.CreateDrawingContext());
    }

    /// <summary>B-1 门禁：不声明 IDrawingContextImplWithEffects，两百行效果实现
    /// 永远不会被 Avalonia 的 PlatformDrawingContext.PushEffectCore 分派到。</summary>
    [Fact]
    public void Context_Implements_IDrawingContextImplWithEffects()
    {
        var (rt, ctx) = Record();
        try
        {
            Assert.IsAssignableFrom<IDrawingContextImplWithEffects>(ctx);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [Fact]
    public void PushEffect_Blur_PushPop_BalancedSaveCount()
    {
        var (rt, ctx) = Record();
        var effects = (IDrawingContextImplWithEffects)ctx;
        var builder = ctx.InternalBuilder!;
        var baseline = builder.GetSaveCount();
        effects.PushEffect(null, new ImmutableBlurEffect(4));
        ctx.DrawRectangle(Brushes.Red, null, new Rect(4, 4, 40, 40));
        effects.PopEffect();
        Assert.Equal(baseline, builder.GetSaveCount());
        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void PushEffect_DropShadow_CapturesRectContent_InNestedBuilder()
    {
        // B-1 的另一半：DropShadow 用嵌套 builder 录内容——修复前核心分部直写
        // _builder 字段，矩形/几何根本进不了效果层（只有文本进了）。
        var (rt, ctx) = Record();
        var effects = (IDrawingContextImplWithEffects)ctx;
        var outer = ctx.InternalBuilder!;
        var baseline = outer.GetSaveCount();

        effects.PushEffect(new Rect(0, 0, 128, 128), new ImmutableDropShadowEffect(8, 3, 4, Colors.Black, 0.5));
        var nested = ctx.InternalBuilder;
        Assert.NotSame(outer, nested); // 内容落点已切到嵌套层
        ctx.DrawRectangle(Brushes.Red, null, new Rect(8, 8, 60, 60)); // 不抛，且录进嵌套层
        ctx.DrawLine(new Pen(Brushes.Black, 2), new Point(0, 0), new Point(100, 100));
        effects.PopEffect();

        Assert.Same(outer, ctx.InternalBuilder); // 接线原样放回
        Assert.Equal(baseline, outer.GetSaveCount());
        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void PushEffect_DropShadow_TransformSetInside_IsResyncedOnPop()
    {
        // PopEffect 后外层 builder 的变换必须等于用户最后一次设置的值
        // （Skia：PushEffect 不动画布变换，SetTransform 直接落在画布上）。
        var (rt, ctx) = Record();
        var effects = (IDrawingContextImplWithEffects)ctx;
        var outer = ctx.InternalBuilder!;

        effects.PushEffect(null, new ImmutableDropShadowEffect(5, 2, 2, Colors.Black, 0.5));
        ctx.Transform = Matrix.CreateTranslation(11, 13);
        effects.PopEffect();

        outer.GetTransform(out var after);
        Assert.Equal(11, ImpellerMatrixMapper.ToAvalonia(after).M31, 3);
        Assert.Equal(13, ImpellerMatrixMapper.ToAvalonia(after).M32, 3);
        ctx.Dispose();
    }

    [Fact]
    public void PushEffect_DropShadow_NestedClipsGoToNestedBuilder()
    {
        // 效果期间 Push/PopClip 作用于嵌套层（Skia：saveLayer 内的 clip 属于层内容），
        // 且帧栈在效果外的 builder 上不串。
        var (rt, ctx) = Record();
        var effects = (IDrawingContextImplWithEffects)ctx;
        var outer = ctx.InternalBuilder!;
        var baseline = outer.GetSaveCount();

        effects.PushEffect(null, new ImmutableDropShadowEffect(5, 2, 2, Colors.Black, 0.5));
        var nested = ctx.InternalBuilder!;
        var nestedBase = nested.GetSaveCount();
        ctx.PushClip(new Rect(0, 0, 64, 64));
        Assert.Equal(nestedBase + 1, nested.GetSaveCount());
        ctx.DrawRectangle(Brushes.Blue, null, new Rect(0, 0, 30, 30));
        ctx.PopClip();
        Assert.Equal(nestedBase, nested.GetSaveCount());
        effects.PopEffect();
        Assert.Equal(baseline, outer.GetSaveCount());
        ctx.Dispose();
    }

    [Fact]
    public void PushEffect_UnknownEffect_ThrowsHonestNotSupported()
    {
        // 诚实拒绝（Skia 对未知效果退化为恒等——我们选择出声；Avalonia 12.1.1
        // 公共效果面只有 Blur/DropShadow，只有自定义 IEffect 会走到这里）。
        var (rt, ctx) = Record();
        var effects = (IDrawingContextImplWithEffects)ctx;
        Assert.Throws<NotSupportedException>(() => effects.PushEffect(null, new CustomTestEffect()));
        ctx.Dispose();
    }

    private sealed class CustomTestEffect : IEffect;
}

public class R1BoxShadowTests
{
    private static ImpellerRenderTargetBitmapImpl Record(Action<IDrawingContextImpl> draw)
    {
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(128, 128), new Vector(96, 96));
        var ctx = rt.CreateDrawingContext();
        draw(ctx);
        ctx.Dispose();
        return rt;
    }

    /// <summary>同 Record，但收尾前断言 save 计数回到基线（L335）。</summary>
    private static ImpellerRenderTargetBitmapImpl RecordBalanced(Action<IDrawingContextImpl> draw)
    {
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(128, 128), new Vector(96, 96));
        var ctx = (ImpellerDrawingContextImpl)rt.CreateDrawingContext();
        var baseline = ctx.InternalBuilder!.GetSaveCount();
        draw(ctx);
        Assert.Equal(baseline, ctx.InternalBuilder!.GetSaveCount());
        ctx.Dispose();
        return rt;
    }

    /// <summary>B-2 门禁：Fluent 主题 PopupRoot/ToolTip 带 BoxShadow——
    /// 构造即不抛（原先 NSE 直接进渲染循环）。L335 补 save 计数判据：每条阴影
    /// 都是 Save → Clip → Translate → Draw → Restore 的配对序列，漏一次
    /// Restore 会把后续绘制困在阴影的裁剪层里（DL 仍非空，NotNull 看不出来）。</summary>
    [Fact]
    public void DrawRectangle_WithBoxShadow_DoesNotThrow_AndRecordsDl()
    {
        var shadow = new BoxShadow { OffsetX = 2, OffsetY = 4, Blur = 8, Spread = 1, Color = Color.FromRgb(0, 0, 0) };
        var rt = RecordBalanced(ctx =>
        {
            ctx.DrawRectangle(Brushes.White, null, new Rect(16, 16, 96, 64), new BoxShadows(shadow));
            ctx.DrawRectangle(Brushes.White, null,
                new RoundedRect(new Rect(8, 8, 80, 40), 10), new BoxShadows(shadow));
        });
        Assert.NotNull(rt.LastDisplayList);
        rt.LastDisplayList!.Dispose();
    }

    [Fact]
    public void DrawRectangle_MultipleShadows_IncludeInset_DoNotThrow()
    {
        var outer = new BoxShadow { OffsetX = 0, OffsetY = 3, Blur = 6, Color = Colors.Black };
        var inset = new BoxShadow { OffsetX = 0, OffsetY = 2, Blur = 4, Color = Colors.DimGray, IsInset = true };
        var rt = Record(ctx =>
        {
            ctx.DrawRectangle(
                Brushes.White, new Pen(Brushes.Black, 1),
                new RoundedRect(new Rect(10, 10, 100, 80), 8),
                new BoxShadows(outer, new[] { inset }));
        });
        Assert.NotNull(rt.LastDisplayList);
        rt.LastDisplayList!.Dispose();
    }

    [Fact]
    public void DrawRectangle_HugeRect_DropsShadowsLikeSkia_NoThrow()
    {
        // Skia 同款 >8192 护栏：丢阴影画本体。
        var shadow = new BoxShadow { OffsetX = 1, OffsetY = 1, Blur = 3, Color = Colors.Black };
        var rt = Record(ctx =>
            ctx.DrawRectangle(Brushes.White, null, new Rect(0, 0, 9000, 100), new BoxShadows(shadow)));
        Assert.NotNull(rt.LastDisplayList);
        rt.LastDisplayList!.Dispose();
    }

    [Fact]
    public void DrawRectangle_EmptyRect_IsSkipped_WithShadows()
    {
        var shadow = new BoxShadow { OffsetX = 1, OffsetY = 1, Blur = 3, Color = Colors.Black };
        var rt = Record(ctx =>
            ctx.DrawRectangle(Brushes.White, null, new Rect(10, 10, 0, 50), new BoxShadows(shadow)));
        Assert.NotNull(rt.LastDisplayList);
        rt.LastDisplayList!.Dispose();
    }
}

public class R1DashStrokeTests
{
    private static ImpellerRenderTargetBitmapImpl Record(Action<IDrawingContextImpl> draw)
    {
        var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(128, 128), new Vector(96, 96));
        var ctx = rt.CreateDrawingContext();
        draw(ctx);
        ctx.Dispose();
        return rt;
    }

    /// <summary>B-3 门禁：任意虚线形态（>2 段、带 Offset）不再抛 NSE。</summary>
    [Fact]
    public void DashedStrokes_AllShapes_DoNotThrow_AndRecordDl()
    {
        var pen = new Pen(Brushes.Black, 2) { DashStyle = new DashStyle(new[] { 1d, 2d, 3d }, 1.5) };
        using var g = new ImpellerRenderInterface(probeForContext: false);
        var geo = g.CreateRectangleGeometry(new Rect(4, 4, 60, 30));
        var rt = Record(ctx =>
        {
            ctx.DrawGeometry(Brushes.Transparent, pen, geo);
            ctx.DrawRectangle(Brushes.Transparent, pen, new Rect(2, 2, 40, 20));
            ctx.DrawRectangle(Brushes.Transparent, pen, new RoundedRect(new Rect(2, 40, 40, 20), 6));
            ctx.DrawEllipse(Brushes.Transparent, pen, new Rect(50, 50, 60, 30));
            ctx.DrawLine(pen, new Point(0, 120), new Point(120, 120));
        });
        Assert.NotNull(rt.LastDisplayList);
        rt.LastDisplayList!.Dispose();
    }

    [Fact]
    public void DrawLine_TwoLengthDash_StillUsesNativeFastPath()
    {
        // 两段式 + 零相位保留原生 DrawDashedLine 快路径（长度×笔宽由
        // PaintMapper 处理——Skia 语义）。
        var rt = Record(ctx =>
            ctx.DrawLine(
                new Pen(Brushes.Black, 2) { DashStyle = new DashStyle(new[] { 4d, 2d }, 0) },
                new Point(0, 0), new Point(100, 0)));
        Assert.NotNull(rt.LastDisplayList);
        rt.LastDisplayList!.Dispose();
    }

    // ---- DashWalker 相位语义（Skia SKPathEffect.CreateDash 镜像） ------------

    private static List<List<Point>> Line(double x0, double y0, double x1, double y1) =>
        new() { new() { new Point(x0, y0), new Point(x1, y1) } };

    [Fact]
    public void DashWalker_BasicOnOffPattern()
    {
        // [4on,4off] 无相位，直线长 12：on 段 [0,4] 与 [8,12]。
        var runs = DashWalker.Walk(Line(0, 0, 12, 0), new[] { 4d, 4d }, 0, 1).ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal(0, runs[0].From.X, 4);
        Assert.Equal(4, runs[0].To.X, 4);
        Assert.Equal(8, runs[1].From.X, 4);
        Assert.Equal(12, runs[1].To.X, 4);
    }

    [Fact]
    public void DashWalker_PhaseShortensFirstDash()
    {
        // 相位 2：模式推进 2 单位，首个 on 段只剩 [0,2]，随后 [6,10]。
        var runs = DashWalker.Walk(Line(0, 0, 12, 0), new[] { 4d, 4d }, 2, 1).ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal(0, runs[0].From.X, 4);
        Assert.Equal(2, runs[0].To.X, 4);
        Assert.Equal(6, runs[1].From.X, 4);
        Assert.Equal(10, runs[1].To.X, 4);
    }

    [Fact]
    public void DashWalker_NegativePhase_WrapsIntoPattern()
    {
        // phase=-2 ≡ +6（周期 8）：落在 off 段内（余 2）→ 首 on=[2,6]，次 [10,12]。
        var runs = DashWalker.Walk(Line(0, 0, 12, 0), new[] { 4d, 4d }, -2, 1).ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal(2, runs[0].From.X, 4);
        Assert.Equal(6, runs[0].To.X, 4);
        Assert.Equal(10, runs[1].From.X, 4);
        Assert.Equal(12, runs[1].To.X, 4);
    }

    [Fact]
    public void DashWalker_ThicknessScalesLengths_SkiaParity()
    {
        // Skia：CreateDash 前每个长度乘笔宽——[2,2]×t2 = [4on,4off]。
        var runs = DashWalker.Walk(Line(0, 0, 8, 0), new[] { 2d, 2d }, 0, 2).ToList();
        Assert.Single(runs);
        Assert.Equal(0, runs[0].From.X, 4);
        Assert.Equal(4, runs[0].To.X, 4);
    }

    [Fact]
    public void DashWalker_OddArrayIsDoubled_SkiaParity()
    {
        // Skia：奇数长度数组按重复一遍处理——[3] ≡ [3on,3off]。
        var runs = DashWalker.Walk(Line(0, 0, 9, 0), new[] { 3d }, 0, 1).ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal(0, runs[0].From.X, 4);
        Assert.Equal(3, runs[0].To.X, 4);
        Assert.Equal(6, runs[1].From.X, 4);
        Assert.Equal(9, runs[1].To.X, 4);
    }

    [Fact]
    public void DashWalker_PhaseContinuesAcrossContours()
    {
        // 两个独立 3 长轮廓、[4on,4off] 零相位：第一轮廓吃掉 3 个 on 单位，
        // 第二轮廓开头剩 1 个 on（相位跨轮廓连续——Skia 路径效果语义）。
        var contours = new List<List<Point>>
        {
            new() { new Point(0, 0), new Point(3, 0) },
            new() { new Point(10, 0), new Point(13, 0) },
        };
        var runs = DashWalker.Walk(contours, new[] { 4d, 4d }, 0, 1).ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal(0, runs[0].From.X, 4);
        Assert.Equal(3, runs[0].To.X, 4);
        // 第二轮廓：剩 1 单位 on，从 (10,0) 到 (11,0)。
        Assert.Equal(10, runs[1].From.X, 4);
        Assert.Equal(11, runs[1].To.X, 4);
    }
}

public class R1PushPopSemanticsTests
{
    private static (ImpellerRenderTargetBitmapImpl Rt, ImpellerDrawingContextImpl Ctx) Record(PixelSize? size = null)
    {
        var rt = new ImpellerRenderTargetBitmapImpl(size ?? new PixelSize(64, 64), new Vector(96, 96));
        return (rt, (ImpellerDrawingContextImpl)rt.CreateDrawingContext());
    }

    /// <summary>Push/Pop 全家族后 save 计数必须回到基线
    /// （原 PushLayer 双推单弹泄漏一级；原 PushOpacity 恒建层）。</summary>
    [Fact]
    public void PushPop_AllKinds_SaveCountReturnsToBaseline()
    {
        using var g = new ImpellerRenderInterface(probeForContext: false);
        var geo = g.CreateRectangleGeometry(new Rect(0, 0, 32, 32));
        var (rt, ctx) = Record();
        var builder = ctx.InternalBuilder!;
        var baseline = builder.GetSaveCount();

        ctx.PushClip(new Rect(0, 0, 32, 32));
        ctx.PushClip(new RoundedRect(new Rect(0, 0, 32, 32), 4));
        ctx.PushGeometryClip(geo);
        ctx.PushLayer(new Rect(0, 0, 32, 32));
        ctx.PushOpacity(0.5, new Rect(0, 0, 32, 32));
        ctx.PushOpacityMask(Brushes.Black, new Rect(0, 0, 32, 32));
        ctx.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 20, 20));
        ctx.PopOpacityMask();
        ctx.PopOpacity();
        ctx.PopLayer();
        ctx.PopGeometryClip();
        ctx.PopClip();
        ctx.PopClip();

        Assert.Equal(baseline, builder.GetSaveCount());
        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    /// <summary>Skia 默认路径：代数式不透明度**不建层**（修复前：SaveLayer+
    /// 画笔乘 alpha 双重折减，且恒多一层）。</summary>
    [Fact]
    public void PushOpacity_Default_Algebraic_NoLayerPushed()
    {
        var (rt, ctx) = Record();
        var builder = ctx.InternalBuilder!;
        var baseline = builder.GetSaveCount();
        ctx.PushOpacity(0.5, new Rect(0, 0, 32, 32));
        Assert.Equal(baseline, builder.GetSaveCount());
        ctx.PopOpacity();
        Assert.Equal(baseline, builder.GetSaveCount());
        ctx.Dispose();
    }

    /// <summary>RenderOptions.RequiresFullOpacityHandling==true 时走 Skia 的
    /// SaveLayer 路径（层折一次、内部画笔归 1——不再双重折减）。</summary>
    [Fact]
    public void PushOpacity_FullHandlingMode_UsesSaveLayer()
    {
        var (rt, ctx) = Record();
        var builder = ctx.InternalBuilder!;
        var baseline = builder.GetSaveCount();
        ctx.PushRenderOptions(new RenderOptions { RequiresFullOpacityHandling = true });
        ctx.PushOpacity(0.5, new Rect(0, 0, 32, 32));
        Assert.Equal(baseline + 1, builder.GetSaveCount());
        ctx.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 20, 20));
        ctx.PopOpacity();
        ctx.PopRenderOptions();
        Assert.Equal(baseline, builder.GetSaveCount());
        ctx.Dispose();
    }

    /// <summary>代数式模式的实际效果：内部绘制的不透明度被乘进画笔
    /// （InternalCurrentOpacity 缝隙就是那条账）。</summary>
    [Fact]
    public void PushOpacity_Algebraic_AccumulatesIntoCurrentOpacity()
    {
        var (rt, ctx) = Record();
        ctx.PushOpacity(0.5, null);
        ctx.PushOpacity(0.5, null);
        var impeller = Assert.IsType<ImpellerDrawingContextImpl>(ctx);
        Assert.Equal(0.25, impeller.InternalCurrentOpacity, 5);
        ctx.PopOpacity();
        Assert.Equal(0.5, impeller.InternalCurrentOpacity, 5);
        ctx.PopOpacity();
        Assert.Equal(1.0, impeller.InternalCurrentOpacity, 5);
        ctx.Dispose();
    }

    /// <summary>B-1 姊妹门禁（评估 §A）：PushOpacityMask 一用即崩 →
    /// 现为 Skia 镜像（Push=内容层，Pop=DstIn 掩码层）。</summary>
    [Fact]
    public void PushOpacityMask_SolidAndGradientMasks_PushPopClean()
    {
        var (rt, ctx) = Record();
        var builder = ctx.InternalBuilder!;
        var baseline = builder.GetSaveCount();

        var gradient = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop { Color = Colors.Black, Offset = 0 },
                new GradientStop { Color = Colors.Transparent, Offset = 1 },
            },
        };
        ctx.PushOpacityMask(gradient, new Rect(0, 0, 64, 64));
        ctx.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 64, 64));
        ctx.PopOpacityMask();
        Assert.Equal(baseline, builder.GetSaveCount());

        ctx.PushOpacityMask(Brushes.Black, new Rect(0, 0, 64, 64));
        ctx.PopOpacityMask();
        Assert.Equal(baseline, builder.GetSaveCount());
        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    [Fact]
    public void UnbalancedPop_StillThrows()
    {
        var (rt, ctx) = Record();
        Assert.Throws<InvalidOperationException>(ctx.PopLayer);
        Assert.Throws<InvalidOperationException>(ctx.PopOpacityMask);
        ctx.Dispose();
        Assert.NotNull(rt.LastDisplayList);
    }

    /// <summary>Skia PushRenderOptions 是 MergeWith（未指定槽采纳新值），
    /// 不是整体替换。</summary>
    [Fact]
    public void PushRenderOptions_MergesNotReplaces()
    {
        var (rt, ctx) = Record();
        var impeller = Assert.IsType<ImpellerDrawingContextImpl>(ctx);
        ctx.PushRenderOptions(new RenderOptions { BitmapBlendingMode = BitmapBlendingMode.Multiply });
        Assert.Equal(BitmapBlendingMode.Multiply, impeller.InternalRenderOptions.BitmapBlendingMode);
        ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None });
        // 只指定插值 → 混合模式保持。
        Assert.Equal(BitmapBlendingMode.Multiply, impeller.InternalRenderOptions.BitmapBlendingMode);
        Assert.Equal(BitmapInterpolationMode.None, impeller.InternalRenderOptions.BitmapInterpolationMode);
        ctx.PopRenderOptions();
        Assert.Equal(BitmapBlendingMode.Multiply, impeller.InternalRenderOptions.BitmapBlendingMode);
        ctx.PopRenderOptions();
        Assert.Equal(BitmapBlendingMode.Unspecified, impeller.InternalRenderOptions.BitmapBlendingMode);
        ctx.Dispose();
    }
}

public class R1BrushMappingTests
{
    private static readonly Rect Bounds = new(0, 0, 100, 100);

    private static T? TryNative<T>(Func<T?> factory)
        where T : class
    {
        try
        {
            return factory();
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException)
        {
            Assert.Skip($"NImpeller 原生库不可用：{ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>[R1] 锥形渐变原先落入未映射分支 → ApplyCommon 里
    /// (ISolidColorBrush) 强转直接 InvalidCastException 崩渲染循环。</summary>
    [Fact]
    public void ConicGradient_MapsToSweepColorSource()
    {
        var conic = new ConicGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            Angle = 0,
            GradientStops =
            {
                new GradientStop { Color = Colors.Red, Offset = 0 },
                new GradientStop { Color = Colors.Blue, Offset = 1 },
            },
        };
        var source = TryNative(() => PaintMapper.TryCreateColorSource(conic, Bounds));
        // 原生可用时（TryNative 不可用会 Skip）锥形渐变必须真的映射成功——
        // 此前 `if (source is null) return;` 把映射失败也当绿灯。
        Assert.NotNull(source);
        using var _ = source;

        // L335 对照：同一分支在停止点为空时必须返回 null（MapGradientStops
        // 的既有契约）——这样上面的 NotNull 才真的区分"映射成功"与
        // "工厂无论输入都返回点什么"。
        var empty = TryNative(() => PaintMapper.TryCreateColorSource(new ConicGradientBrush(), Bounds));
        Assert.Null(empty);
    }

    /// <summary>未映射刷子族（ImageBrush 等）：诚实跳过（null paint），
    /// 绝不 InvalidCast 崩、也不换成错误颜色。</summary>
 [Fact]
    public void UnmappedBrush_FillSkipsHonestly_NoCrash()
    {
        var brush = new FakeUnmappedBrush();
        Assert.Null(PaintMapper.TryCreateFill(brush, 1.0, Bounds));
        // 未知虚线 Pen 走降级路径之外的正笔画仍守 NSE 门（PaintMapper 契约）。
        using var solidPenFill = PaintMapper.TryCreateFill(Brushes.Red, 1.0, Bounds);
        Assert.NotNull(solidPenFill);
    }

    private sealed class FakeUnmappedBrush : IBrush
    {
        public double Opacity => 1.0;
        public ITransform? Transform => null;
        public RelativePoint TransformOrigin => RelativePoint.TopLeft;
        // Avalonia 12.2 新增接口成员（相对变换；本桩只用 Opacity/Transform）。
        public ITransform? RelativeTransform => null;
    }

    [Fact]
    public void RepresentativeColor_TwoStops_AveragesByOffset()
    {
        var gradient = new LinearGradientBrush
        {
            GradientStops =
            {
                new GradientStop { Color = Colors.Red, Offset = 0 },
                new GradientStop { Color = Colors.Blue, Offset = 1 },
            },
        };
        var c = PaintMapper.RepresentativeColor(gradient);
        Assert.Equal(128d, (double)c.R, 1);
        Assert.Equal(0d, (double)c.G, 1);
        Assert.Equal(128d, (double)c.B, 1);
    }

    [Fact]
    public void RepresentativeColor_SingleStop_ReturnsItself()
    {
        var gradient = new LinearGradientBrush
        {
            GradientStops = { new GradientStop { Color = Color.FromRgb(10, 20, 30), Offset = 0.5 } },
        };
        Assert.Equal(Color.FromRgb(10, 20, 30), PaintMapper.RepresentativeColor(gradient));
    }

    /// <summary>RoundedRect 模型工厂（虚线圆角矩形/阴影路径的地基）：
    /// 包围盒回到原矩形；四角半径生效。</summary>
    [Fact]
    public void RoundedRectFactory_BoundsAndHitTest()
    {
        var rr = new RoundedRect(new Rect(10, 10, 100, 60), 12);
        var model = ImpellerPathModelFactory.RoundedRect(rr);
        var bounds = model.ComputeBounds();
        Assert.Equal(10, bounds.Left, 2);
        Assert.Equal(10, bounds.Top, 2);
        Assert.Equal(110, bounds.Right, 2);
        Assert.Equal(70, bounds.Bottom, 2);

        var polys = model.Flatten();
        Assert.Single(polys);
        // 角上不该有折线点越出内缩角区（粗验证：起点=上边左端）。
        Assert.Equal(22, polys[0][0].X, 2);
        Assert.Equal(10, polys[0][0].Y, 2);
    }

    [Fact]
    public void OvalAndRectFactories_MatchGeometryImpls()
    {
        var rect = new Rect(0, 0, 80, 40);
        var ovalBounds = ImpellerPathModelFactory.Oval(rect).ComputeBounds();
        Assert.Equal(rect.Width, ovalBounds.Width, 2);
        Assert.Equal(rect.Height, ovalBounds.Height, 2);

        var rectBounds = ImpellerPathModelFactory.Rectangle(rect).ComputeBounds();
        Assert.Equal(rect, rectBounds);
    }
}
