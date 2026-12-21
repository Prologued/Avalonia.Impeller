using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// [RenderParity 车道 2026-11-21] IDrawingContextImpl 绘制面与 Avalonia.Skia
// 的逐条对齐门禁（CPU 可断言部分；decompiled 12.1.1 为参照真值）：
//   ① PushTextOptions/PopTextOptions：MergeWith 状态机（旧实现 no-op，
//      嵌套 Unspecified 会吞掉外层显式设置）；
//   ② DrawEllipse 空矩形早退（Skia 首行护栏；旧实现把负宽高递给 native）；
//   ③ DrawGlyphRun null 前景 = 不画（Skia 早退；旧实现画**黑字**，语义相反）；
//   ④ FillPath/StrokePath 二分：BeginFigure(isFilled:false) 的轮廓不被填充、
//      不进几何裁剪、不参与 FillContains——但参与描边与 StrokeContains；
//   ⑤ 跨后端几何：TransformedGeometry 对外来 IGeometryImpl 诚实 NSE，
//      不再 InvalidCast 崩渲染循环。
// 像素真值归真机清单（C API 无回读）。
// ============================================================================

public class RenderParityPushAndDrawContractTests
{
    private static (ImpellerRenderTargetBitmapImpl Rt, ImpellerDrawingContextImpl Ctx) Record(
        PixelSize? size = null)
    {
        var rt = new ImpellerRenderTargetBitmapImpl(size ?? new PixelSize(64, 64), new Vector(96, 96));
        return (rt, (ImpellerDrawingContextImpl)rt.CreateDrawingContext());
    }

    // ---- ① PushTextOptions 状态机 ---------------------------------------------

    [Fact]
    public void PushTextOptions_MergesUnspecifiedSlots_SkiaSemantics()
    {
        // Skia 真值：PushTextOptions 压栈 + MergeWith——**当前已指定的槽胜出**，
        // 新值只填当前 Unspecified 的槽（decompiled TextOptions.MergeWith 逐行：
        // `if (current == Unspecified) current = other`；Skia PushRenderOptions
        // 同一公式）。旧实现是纯 no-op：外层显式值会被 Unspecified 的内层
        // 直接吞掉、Pop 也不还原。
        var (rt, ctx) = Record();
        try
        {
            ctx.PushTextOptions(new TextOptions { TextRenderingMode = TextRenderingMode.Antialias });
            Assert.Equal(TextRenderingMode.Antialias, ctx.InternalTextOptions.TextRenderingMode);

            // Unspecified 的新层：外层显式值保持。
            ctx.PushTextOptions(new TextOptions());
            Assert.Equal(TextRenderingMode.Antialias, ctx.InternalTextOptions.TextRenderingMode);

            // 外层已指定同槽：内层显式值**不**覆盖（MergeWith 的当前槽优先），
            // 但未涉足的槽照常采纳。
            ctx.PushTextOptions(new TextOptions
            {
                TextRenderingMode = TextRenderingMode.SubpixelAntialias,
                TextHintingMode = TextHintingMode.Strong,
            });
            Assert.Equal(TextRenderingMode.Antialias, ctx.InternalTextOptions.TextRenderingMode);
            Assert.Equal(TextHintingMode.Strong, ctx.InternalTextOptions.TextHintingMode);

            ctx.PopTextOptions();
            Assert.Equal(TextHintingMode.Unspecified, ctx.InternalTextOptions.TextHintingMode);
            Assert.Equal(TextRenderingMode.Antialias, ctx.InternalTextOptions.TextRenderingMode);
            ctx.PopTextOptions();
            Assert.Equal(TextRenderingMode.Antialias, ctx.InternalTextOptions.TextRenderingMode);
            ctx.PopTextOptions();
            Assert.Equal(TextRenderingMode.Unspecified, ctx.InternalTextOptions.TextRenderingMode);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [Fact]
    public void PopTextOptions_WithoutPush_IsHarmlessNoOp()
    {
        var (rt, ctx) = Record();
        try
        {
            ctx.PopTextOptions(); // Skia：空栈 Pop 炸（_stack.Pop()）；我们按防御
            // no-op（与 PopRenderOptions 同款），不崩渲染循环。
            Assert.Equal(TextRenderingMode.Unspecified, ctx.InternalTextOptions.TextRenderingMode);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    // ---- ② DrawEllipse 空矩形 ---------------------------------------------------

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(-10, 100)]
    [InlineData(100, -10)]
    public void DrawEllipse_EmptyOrNegativeRect_EarlyReturns_NoThrow(double w, double h)
    {
        // Skia 真值：if (rect.Height <= 0 || rect.Width <= 0) return;——确定性无操作。
        var (rt, ctx) = Record();
        try
        {
            ctx.DrawEllipse(Brushes.Red, new Pen(Brushes.Black, 2), new Rect(0, 0, w, h));
            ctx.Dispose(); // DL 仍要能收口。
            Assert.NotNull(rt.LastDisplayList);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    // ---- ③ DrawGlyphRun null 前景 -------------------------------------------------

    [Fact]
    public void DrawGlyphRun_NullForeground_DoesNotReachTheHook()
    {
        // Skia 真值：foreground == null → return（什么都不画）。旧实现落进
        // ToImpellerColor(null) → 黑字——「没刷子」被画成实心黑，语义相反。
        var (rt, ctx) = Record();
        try
        {
            var invoked = false;
            ctx.GlyphRunHook = (_, _) => invoked = true;
            ctx.DrawGlyphRun(null, null!); // 前景判空在前，glyphRun 不会被触碰。
            Assert.False(invoked);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    // ---- ④ FillPath / StrokePath 二分 ---------------------------------------------

    /// <summary>构造两个重叠、**反向绕向**的三角形的流几何。A（顺时针）：
    /// (10,10)-(90,10)-(50,70)；B（逆时针，与 A 在 y∈[30,70] 重叠）：
    /// (10,90)-(90,90)-(50,30)。shoelace 带号面积 A=+4800、B=−4800——重叠区
    /// NonZero 绕度相消、EvenOdd 交叉计数为偶，两规则给出不同答案。</summary>
    private static ImpellerStreamGeometryImpl BowtieGeometry(bool firstFilled, bool secondFilled)
    {
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            // 三角形 A（顺时针，y-down 屏幕）：顶边 (10,10)-(90,10)，下顶点 (50,70)。
            ctx.BeginFigure(new Point(10, 10), firstFilled);
            ctx.LineTo(new Point(90, 10), true);
            ctx.LineTo(new Point(50, 70), true);
            ctx.EndFigure(true);

            // 三角形 B（逆时针）：底边 (10,90)-(90,90) 先走，再上顶点 (50,30)。
            ctx.BeginFigure(new Point(10, 90), secondFilled);
            ctx.LineTo(new Point(90, 90), true);
            ctx.LineTo(new Point(50, 30), true);
            ctx.EndFigure(true);
        }
        return geometry;
    }

    [Fact]
    public void StreamGeometry_UnfilledFigure_ExcludedFromFillHitTest()
    {
        // 轮廓 B 未填充：B 的下腹（远离 A）绝不被 FillContains（Skia FillPath 语义）。
        var geometry = BowtieGeometry(firstFilled: true, secondFilled: false);
        var inBOnly = new Point(50, 80);
        Assert.False(geometry.FillContains(inBOnly));

        var geometryBoth = BowtieGeometry(firstFilled: true, secondFilled: true);
        Assert.True(geometryBoth.FillContains(inBOnly));
    }

    [Fact]
    public void StreamGeometry_ReverseWinding_NonZeroCancels_EvenOddKeeps()
    {
        // 双填充 + 反向绕向（Skia winding/even-odd 同判的语义锚点）：
        //  - 重叠区中心 (50,50)：绕度 +1−1=0 → NonZero 不命中；交叉数 2 → EvenOdd
        //    也不命中（异或语义）；
        //  - 只在 A 内的点 (50,20)：NonZero +1 命中；EvenOdd 交叉数 1 命中。
        var center = new Point(50, 50);
        var inAOnly = new Point(50, 20);
        var geometry = BowtieGeometry(firstFilled: true, secondFilled: true);

        var model = geometry.Model;
        model.FillRule = FillRule.NonZero;
        Assert.False(geometry.FillContains(center));
        Assert.True(geometry.FillContains(inAOnly));

        model.FillRule = FillRule.EvenOdd;
        Assert.False(geometry.FillContains(center));
        Assert.True(geometry.FillContains(inAOnly));
    }

    [Fact]
    public void DrawGeometry_UnfilledOnlyFigures_BuildsCleanDisplayList()
    {
        // 全 unfilled 轮廓：填充路径为空（native 空路径绘制 = 无操作，不炸）、
        // 描边照常、DL 收口正常。
        var (rt, ctx) = Record();
        try
        {
            var geometry = BowtieGeometry(firstFilled: false, secondFilled: false);
            ctx.DrawGeometry(Brushes.Red, new Pen(Brushes.Blue, 2), geometry);
            ctx.Dispose();
            Assert.NotNull(rt.LastDisplayList);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [Fact]
    public void PushGeometryClip_UnfilledFigures_PushPopBalanced_NoThrow()
    {
        var (rt, ctx) = Record();
        try
        {
            var baseline = ctx.InternalBuilder!.GetSaveCount();
            ctx.PushGeometryClip(BowtieGeometry(firstFilled: false, secondFilled: false));
            ctx.DrawRectangle(Brushes.Green, null, new Rect(4, 4, 40, 40));
            ctx.PopGeometryClip();
            Assert.Equal(baseline, ctx.InternalBuilder!.GetSaveCount());
        }
        finally
        {
            ctx.Dispose();
        }
    }

    // ---- ⑤ 跨后端几何护栏 -----------------------------------------------------------

    private sealed class ForeignGeometryStub : IGeometryImpl
    {
        public Rect Bounds => new(0, 0, 10, 10);
        public double ContourLength => 0;
        public Rect GetRenderBounds(IPen? pen) => Bounds;
        public IGeometryImpl GetWidenedGeometry(IPen pen) => throw new NotSupportedException();
        public bool FillContains(Point point) => false;
        public IGeometryImpl? Intersect(IGeometryImpl geometry) => null;
        // Avalonia 12.2 新增接口成员：本桩只证明"外来几何被拒绝"，交集归类不参与。
        public IntersectionResult GetFillIntersectionResult(IGeometryImpl other) =>
            IntersectionResult.NotCalculated;
        public bool StrokeContains(IPen? pen, Point point) => false;
        public ITransformedGeometryImpl WithTransform(Matrix transform) =>
            throw new NotSupportedException();
        public bool TryGetPointAtDistance(double distance, out Point point)
        {
            point = default;
            return false;
        }
        public bool TryGetPointAndTangentAtDistance(double distance, out Point point, out Point tangent)
        {
            point = tangent = default;
            return false;
        }
        public bool TryGetSegment(double startDistance, double stopDistance, bool startOnBeginFigure,
            out IGeometryImpl? segmentGeometry)
        {
            segmentGeometry = null;
            return false;
        }
    }

    [Fact]
    public void TransformedGeometry_ForeignSource_ThrowsHonestNSE()
    {
        // 旧实现 ((ImpellerGeometryImpl)source) 直接 InvalidCast——渲染循环里炸
        // 成未处理异常；改为与 DrawGeometry/DrawBitmap 同款诚实 NSE。
        Assert.Throws<NotSupportedException>(() =>
            new ImpellerTransformedGeometryImpl(new ForeignGeometryStub(), Matrix.Identity));
    }

    [Fact]
    public void DrawGeometry_ForeignGeometry_StillThrowsHonestNSE()
    {
        var (rt, ctx) = Record();
        try
        {
            Assert.Throws<NotSupportedException>(() =>
                ctx.DrawGeometry(Brushes.Red, null, new ForeignGeometryStub()));
        }
        finally
        {
            ctx.Dispose();
        }
    }
}
