using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Avalonia.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// [M01-missing-audit 车道 2026-12-21] BACKLOG-2026-12-13 §B「Impeller 只编译通过、
// 未运行验证」的代码面缺口：12.2 新增的两个接口成员此前**零实际调用覆盖**——
//   · ImpellerRenderInterface.CreateStreamGeometryBuilder：只有 R5ApiContractTests
//     的签名串断言（"CreateStreamGeometryBuilder(IGeometryImpl)"），没有一条
//     测试真的调它并消费返回的 IStreamGeometryBuilder；
//   · ImpellerGeometryImpl.GetFillIntersectionResult：只有 RenderParity
//     ForeignGeometryStub 桩上的自实现，真实现的五档归类（Empty/FullyContains/
//     FullyInside/Intersects/NotCalculated）从未被调用过。
// 本文件逐档钉住真实现行为。像素真值仍归真机清单（C API 无回读）。
// ============================================================================

public class StreamGeometryBuilderAndFillIntersectionInvocationTests
{
    private static ImpellerRenderInterface CreateApi() =>
        new ImpellerRenderInterface(probeForContext: false);

    // ---- ① CreateStreamGeometryBuilder：真实构建路径 ---------------------------

    [Fact]
    public void CreateStreamGeometryBuilder_BuildsClosedTriangle_GeometryIsRealAndCorrect()
    {
        using var api = CreateApi();
        using var builder = api.CreateStreamGeometryBuilder(null);

        builder.BeginFigure(new Point(0, 0), isFilled: true);
        builder.LineTo(new Point(10, 0), isStroked: true);
        builder.LineTo(new Point(10, 10), isStroked: true);
        builder.EndFigure(isClosed: true);

        var geometry = Assert.IsType<ImpellerGeometryImpl>(builder.ToGeometry());

        // 影子模型真实算界/算含：三角 (0,0)-(10,0)-(10,10)。
        Assert.Equal(new Rect(0, 0, 10, 10), geometry.Bounds);
        Assert.True(geometry.FillContains(new Point(8, 2)));   // 斜边 y=x 下方 → 内
        Assert.False(geometry.FillContains(new Point(2, 8)));  // 斜边上方 → 外
    }

    [Fact]
    public void CreateStreamGeometryBuilder_SourceGeometryIsIgnored_NoContinuationLeak()
    {
        // 契约（ImpellerRenderInterface.cs:154-158 注释）：Impeller C API 无
        // "从已有几何续写"路径，source 形参被忽略。钉死：传一个 50×50 矩形当
        // source，产出的几何仍只含构建器新写的三角——source 不得漏进产物。
        using var api = CreateApi();
        var rectangle = api.CreateRectangleGeometry(new Rect(0, 0, 50, 50));
        Assert.NotNull(rectangle); // source 实体存在，只证明它会被忽略

        using var builder = api.CreateStreamGeometryBuilder(rectangle);
        builder.BeginFigure(new Point(0, 0), isFilled: true);
        builder.LineTo(new Point(10, 0), isStroked: true);
        builder.LineTo(new Point(10, 10), isStroked: true);
        builder.EndFigure(isClosed: true);

        var geometry = Assert.IsType<ImpellerGeometryImpl>(builder.ToGeometry());
        Assert.Equal(new Rect(0, 0, 10, 10), geometry.Bounds);
    }

    [Fact]
    public void Builder_AcceptsBezierAndFillRule_NoThrow()
    {
        // 消费面（Fluent 模板/StreamGeometry 路径）常用 QuadBezier + 显式 fillRule；
        // 构建器要能整段走完并产出非空几何。
        using var api = CreateApi();
        using var builder = api.CreateStreamGeometryBuilder(null);
        builder.SetFillRule(FillRule.EvenOdd);
        builder.BeginFigure(new Point(0, 0), isFilled: true);
        builder.QuadraticBezierTo(new Point(5, 10), new Point(10, 0), isStroked: true);
        builder.EndFigure(isClosed: true);

        var geometry = Assert.IsType<ImpellerGeometryImpl>(builder.ToGeometry());
        Assert.True(geometry.Bounds.Width > 0 && geometry.Bounds.Height > 0);
    }

    // ---- ② GetFillIntersectionResult：真实现五档归类 ---------------------------

    [Fact]
    public void FillIntersection_DisjointRectangles_ReturnsEmpty()
    {
        using var api = CreateApi();
        var a = (ImpellerGeometryImpl)api.CreateRectangleGeometry(new Rect(0, 0, 10, 10));
        var b = (ImpellerGeometryImpl)api.CreateRectangleGeometry(new Rect(20, 20, 10, 10));
        Assert.Equal(IntersectionResult.Empty, a.GetFillIntersectionResult(b));
    }

    [Fact]
    public void FillIntersection_ContainsAndInside_AreDirectional()
    {
        using var api = CreateApi();
        var outer = (ImpellerGeometryImpl)api.CreateRectangleGeometry(new Rect(0, 0, 10, 10));
        var inner = (ImpellerGeometryImpl)api.CreateRectangleGeometry(new Rect(2, 2, 4, 4));

        Assert.Equal(IntersectionResult.FullyContains, outer.GetFillIntersectionResult(inner));
        Assert.Equal(IntersectionResult.FullyInside, inner.GetFillIntersectionResult(outer));
    }

    [Fact]
    public void FillIntersection_PartialOverlap_ReturnsIntersects()
    {
        using var api = CreateApi();
        var a = (ImpellerGeometryImpl)api.CreateRectangleGeometry(new Rect(0, 0, 10, 10));
        var b = (ImpellerGeometryImpl)api.CreateRectangleGeometry(new Rect(5, 5, 10, 10));
        Assert.Equal(IntersectionResult.Intersects, a.GetFillIntersectionResult(b));
    }

    [Fact]
    public void FillIntersection_ForeignGeometry_ReturnsNotCalculated_NoThrow()
    {
        // 跨后端几何（Skia 侧创建）：保守 NotCalculated，不谎报、不崩。
        using var api = CreateApi();
        var a = (ImpellerGeometryImpl)api.CreateRectangleGeometry(new Rect(0, 0, 10, 10));
        Assert.Equal(IntersectionResult.NotCalculated, a.GetFillIntersectionResult(new ForeignGeometryStub()));
    }

    /// <summary>外来 IGeometryImpl 桩（与 RenderParity 的桩同构，独立一份以便
    /// 本文件自洽）。GetFillIntersectionResult 自身返回 NotCalculated——本测试
    /// 消费的是**真实现**对这个桩的归类，不是桩的返回值。</summary>
    private sealed class ForeignGeometryStub : IGeometryImpl
    {
        public Rect Bounds => new(0, 0, 10, 10);
        public double ContourLength => 0;
        public Rect GetRenderBounds(IPen? pen) => Bounds;
        public IGeometryImpl GetWidenedGeometry(IPen pen) => throw new NotSupportedException();
        public bool FillContains(Point point) => false;
        public IGeometryImpl? Intersect(IGeometryImpl geometry) => null;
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
}
