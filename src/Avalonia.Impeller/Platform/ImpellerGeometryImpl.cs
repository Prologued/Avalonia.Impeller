using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// 几何实现（I1 车道）。
//
// 设计：impeller C API 的 Path 不可读回（只有 GetBounds），而 Avalonia 的
// IGeometryImpl 要求 Clone/FillContains/ContourLength/点取样等查询。所以这里
// 维护一份**托管的路径影子模型**（ImpellerPathModel，轮廓+线段+贝塞尔），
// 查询全部在影子模型上算（贝塞尔按平坦度容差 0.25px 递归展平），渲染用的
// ImpellerPath 从影子模型**重放**生成（TakePathNew(fillType)）。
//
// 诚实边界（接口成员层面，见各方法注释）：
//  - GetWidenedGeometry / Intersect / TryGetSegment：NotSupported——impeller C
//    API 无布尔运算/路径测量读回，且 Skia 语义无法廉价复刻。
//  - GetRenderBounds：Bounds + 笔宽外扩的**近似**（Skia 是精确描边包围盒）。
//  - ContourLength / TryGetPointAtDistance / FillContains / StrokeContains：
//    展平折线上的实现（对曲线路径是 0.25px 容差近似）。
// ============================================================================

/// <summary>托管的路径影子模型：轮廓（起点的线段序列 + 填充/闭合标志）。</summary>
internal sealed class ImpellerPathModel
{
    internal sealed class Figure
    {
        public Figure(Point start, bool filled, bool closed)
        {
            Start = start;
            Filled = filled;
            Closed = closed;
        }

        public Point Start { get; }
        public bool Filled { get; }
        public bool Closed { get; set; }
        public List<Segment> Segments { get; } = new();
    }

    internal abstract class Segment
    {
        public abstract Point End { get; }
        public abstract void Flatten(List<Point> into);
        public abstract void Replay(ImpellerPathBuilder builder);
    }

    internal sealed class LineSegment(Point to) : Segment
    {
        public Point To { get; } = to;
        public override Point End => To;
        public override void Flatten(List<Point> into) => into.Add(To);
        public override void Replay(ImpellerPathBuilder builder) =>
            builder.LineTo(ImpellerMatrixMapper.ToImpellerPoint(To));
    }

    internal sealed class QuadSegment(Point control, Point to) : Segment
    {
        public Point Control { get; } = control;
        public Point To { get; } = to;
        public override Point End => To;

        public override void Flatten(List<Point> into)
        {
            // 二次 → 三次提升：c1 = p0 + 2/3·(q−p0)，c2 = p2 + 2/3·(q−p2)
            var prev = into.Count > 0 ? into[^1] : throw new InvalidOperationException();
            var c1 = new Point(prev.X + 2.0 / 3.0 * (Control.X - prev.X), prev.Y + 2.0 / 3.0 * (Control.Y - prev.Y));
            var c2 = new Point(To.X + 2.0 / 3.0 * (Control.X - To.X), To.Y + 2.0 / 3.0 * (Control.Y - To.Y));
            Bezier.FlattenCubic(into, prev, c1, c2, To);
        }

        public override void Replay(ImpellerPathBuilder builder) =>
            builder.QuadraticCurveTo(
                ImpellerMatrixMapper.ToImpellerPoint(Control),
                ImpellerMatrixMapper.ToImpellerPoint(To));
    }

    internal sealed class CubicSegment(Point c1, Point c2, Point to) : Segment
    {
        public Point C1 { get; } = c1;
        public Point C2 { get; } = c2;
        public Point To { get; } = to;
        public override Point End => To;

        public override void Flatten(List<Point> into)
        {
            var prev = into.Count > 0 ? into[^1] : throw new InvalidOperationException();
            Bezier.FlattenCubic(into, prev, C1, C2, To);
        }

        public override void Replay(ImpellerPathBuilder builder) =>
            builder.CubicCurveTo(
                ImpellerMatrixMapper.ToImpellerPoint(C1),
                ImpellerMatrixMapper.ToImpellerPoint(C2),
                ImpellerMatrixMapper.ToImpellerPoint(To));
    }

    internal static class Bezier
    {
        /// <summary>自适应展平三次贝塞尔（平坦度容差 0.25px，深度上限防退化）。</summary>
        public static void FlattenCubic(List<Point> into, Point p0, Point p1, Point p2, Point p3,
            int depth = 0)
        {
            var mid = new Point((p0.X + p3.X) / 2, (p0.Y + p3.Y) / 2);
            if (depth >= 16 ||
                (Point.Distance(p1, mid) < 0.25 && Point.Distance(p2, mid) < 0.25))
            {
                into.Add(p3);
                return;
            }

            var m01 = Mid(p0, p1);
            var m12 = Mid(p1, p2);
            var m23 = Mid(p2, p3);
            var m012 = Mid(m01, m12);
            var m123 = Mid(m12, m23);
            var mmid = Mid(m012, m123);
            FlattenCubic(into, p0, m01, m012, mmid, depth + 1);
            FlattenCubic(into, mmid, m123, m23, p3, depth + 1);

            static Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        }
    }

    public List<Figure> Figures { get; } = new();

    public FillRule FillRule { get; set; } = FillRule.EvenOdd;

    public ImpellerPathModel Clone()
    {
        var copy = new ImpellerPathModel { FillRule = FillRule };
        foreach (var figure in Figures)
        {
            var f = new Figure(figure.Start, figure.Filled, figure.Closed);
            f.Segments.AddRange(figure.Segments);
            copy.Figures.Add(f);
        }

        return copy;
    }

    public ImpellerPathModel Transformed(in Matrix matrix)
    {
        var copy = new ImpellerPathModel { FillRule = FillRule };
        foreach (var figure in Figures)
        {
            var f = new Figure(figure.Start.Transform(matrix), figure.Filled, figure.Closed);
            foreach (var s in figure.Segments)
            {
                f.Segments.Add(s switch
                {
                    LineSegment l => new LineSegment(l.To.Transform(matrix)),
                    QuadSegment q => new QuadSegment(q.Control.Transform(matrix), q.To.Transform(matrix)),
                    CubicSegment c => new CubicSegment(
                        c.C1.Transform(matrix), c.C2.Transform(matrix), c.To.Transform(matrix)),
                    _ => s,
                });
            }

            copy.Figures.Add(f);
        }

        return copy;
    }

    /// <summary>保守包围盒（含控制点，与 impeller Path.GetBounds 同语义）。</summary>
    public Rect ComputeBounds()
    {
        if (Figures.Count == 0)
            return default;

        var has = false;
        double l = 0, t = 0, r = 0, b = 0;
        foreach (var figure in Figures)
        {
            Include(figure.Start);
            foreach (var s in figure.Segments)
            {
                Include(s.End);
                if (s is QuadSegment q)
                    Include(q.Control);
                else if (s is CubicSegment c)
                {
                    Include(c.C1);
                    Include(c.C2);
                }
            }
        }

        return has ? new Rect(new Point(l, t), new Point(r, b)) : default;

        void Include(Point p)
        {
            if (!has)
            {
                l = r = p.X;
                t = b = p.Y;
                has = true;
                return;
            }

            l = Math.Min(l, p.X);
            t = Math.Min(t, p.Y);
            r = Math.Max(r, p.X);
            b = Math.Max(b, p.Y);
        }
    }

    /// <summary>每条轮廓的展平折线（含起点；闭合轮廓自动闭合首尾）。</summary>
    public List<List<Point>> Flatten()
    {
        var result = new List<List<Point>>();
        foreach (var figure in Figures)
        {
            var poly = new List<Point> { figure.Start };
            foreach (var s in figure.Segments)
                s.Flatten(poly);
            if (figure.Closed && poly.Count > 1 && poly[0] != poly[^1])
                poly.Add(poly[0]);
            result.Add(poly);
        }

        return result;
    }

    public double ComputeContourLength()
    {
        double total = 0;
        foreach (var poly in Flatten())
            for (var i = 1; i < poly.Count; i++)
                total += Point.Distance(poly[i - 1], poly[i]);
        return total;
    }

    /// <summary>点在填充内（展平折线上的 even-odd / non-zero 判定）。
    /// [RenderParity 2026-11-21] 只算 <c>Figure.Filled</c> 轮廓——Skia 的
    /// FillContains 走 FillPath，未填充轮廓不参与命中。</summary>
    public bool FillContains(Point point)
    {
        var contours = FlattenFilledOnly();
        if (FillRule == FillRule.NonZero)
        {
            var winding = 0;
            foreach (var poly in contours)
                winding += WindingNumber(point, poly);
            return winding != 0;
        }
        else
        {
            var crossings = 0;
            foreach (var poly in contours)
                crossings += Math.Abs(WindingNumber(point, poly));
            return (crossings & 1) == 1;
        }
    }

    /// <summary>[RenderParity 2026-11-21] 仅含 Filled 轮廓的展平折线（Skia
    /// FillPath 语义；命中测试与填充路径渲染共用同一份过滤）。</summary>
    internal List<List<Point>> FlattenFilledOnly()
    {
        var result = new List<List<Point>>();
        foreach (var figure in Figures)
        {
            if (!figure.Filled)
                continue;
            var poly = new List<Point> { figure.Start };
            foreach (var s in figure.Segments)
                s.Flatten(poly);
            if (figure.Closed && poly.Count > 1 && poly[0] != poly[^1])
                poly.Add(poly[0]);
            result.Add(poly);
        }

        return result;
    }

    private static int WindingNumber(Point p, List<Point> poly)
    {
        var wn = 0;
        for (var i = 0; i < poly.Count - 1; i++)
        {
            var a = poly[i];
            var b = poly[i + 1];
            if (a.Y <= p.Y)
            {
                if (b.Y > p.Y && Cross(a, b, p) > 0)
                    wn++;
            }
            else if (b.Y <= p.Y && Cross(a, b, p) < 0)
                wn--;
        }

        return wn;
    }

    private static double Cross(Point a, Point b, Point p) =>
        (b.X - a.X) * (p.Y - a.Y) - (p.X - a.X) * (b.Y - a.Y);

    /// <summary>重放到 NImpeller PathBuilder 并取出 ImpellerPath（Take 语义，builder 复用即弃）。
    /// [RenderParity 2026-11-21] fillOnly=true 时跳过未填充轮廓——Skia 的
    /// GeometryImpl 维护独立 FillPath（BeginFigure(isFilled:false) 的轮廓只进
    /// StrokePath），填充绘制/几何裁剪必须用这份；描边用 fillOnly:false 全轮廓。</summary>
    public ImpellerPath ToImpellerPath(bool fillOnly = false)
    {
        using var builder = ImpellerPathBuilder.New();
        foreach (var figure in Figures)
        {
            if (fillOnly && !figure.Filled)
                continue;
            builder.MoveTo(ImpellerMatrixMapper.ToImpellerPoint(figure.Start));
            foreach (var s in figure.Segments)
                s.Replay(builder);
            if (figure.Closed)
                builder.Close();
        }

        return builder.TakePathNew(MapFillType(FillRule));
    }

    public static ImpellerFillType MapFillType(FillRule rule) => rule == FillRule.NonZero
        ? ImpellerFillType.kImpellerFillTypeNonZero
        : ImpellerFillType.kImpellerFillTypeOdd;
}

/// <summary>IGeometryImpl 的公共基：影子模型 + 惰性 ImpellerPath 缓存。</summary>
public class ImpellerGeometryImpl : IGeometryImpl
{
    private ImpellerPathModel _model;
    private ImpellerPath? _cachedPath;
    private ImpellerPath? _cachedFillPath;

    internal ImpellerGeometryImpl(ImpellerPathModel model) => _model = model;

    internal ImpellerPathModel Model => _model;

    /// <summary>替换影子模型（Clone/Open 提交时用）；失效渲染缓存。</summary>
    internal void ResetModel(ImpellerPathModel model)
    {
        _model = model;
        _cachedPath?.Dispose();
        _cachedPath = null;
        _cachedFillPath?.Dispose();
        _cachedFillPath = null;
    }

    internal static ImpellerGeometryImpl FromModel(ImpellerPathModel model) => new(model);

    /// <summary>渲染载荷（惰性构建；impeller Path 不可变，缓存安全）。
    /// 全轮廓版：描边绘制用（Skia StrokePath 语义——未填充轮廓照样描边）。</summary>
    internal ImpellerPath GetOrCreateImpellerPath() => _cachedPath ??= _model.ToImpellerPath();

    /// <summary>[RenderParity 2026-11-21] 是否存在 Filled 轮廓（CPU 判定）：
    /// 没有时**不构造**空 native 路径（空 PathBuilder 的 TakePathNew 是未定义
    /// 面），调用方按 Skia 空 FillPath 语义处理（填充跳过、几何裁剪=裁掉一切）。</summary>
    internal bool HasFilledFigures
    {
        get
        {
            foreach (var f in _model.Figures)
                if (f.Filled)
                    return true;
            return false;
        }
    }

    /// <summary>[RenderParity 2026-11-21] 是否存在任何轮廓（CPU 判定）：全空
    /// 几何不构造 native 路径（描边同样跳过）。</summary>
    internal bool HasAnyFigures => _model.Figures.Count > 0;

    /// <summary>[RenderParity 2026-11-21] 仅 Filled 轮廓的渲染载荷（Skia
    /// FillPath 语义）：填充绘制与 PushGeometryClip 用——未填充轮廓绝不
    /// 被填充/被当裁剪区。**调用方须先查 <see cref="HasFilledFigures"/>**。</summary>
    internal ImpellerPath GetOrCreateImpellerFillPath() =>
        _cachedFillPath ??= _model.ToImpellerPath(fillOnly: true);

    public virtual Rect Bounds => _model.ComputeBounds();

    public virtual double ContourLength => _model.ComputeContourLength();

    public Rect GetRenderBounds(IPen? pen)
    {
        var bounds = Bounds;
        return pen is null || pen.Thickness <= 0
            ? bounds
            : bounds.Inflate(pen.Thickness / 2); // 近似：不含 join 外凸/miter 尖角
    }

    public IGeometryImpl GetWidenedGeometry(IPen pen) =>
        throw new NotSupportedException("Impeller C API 无路径加宽（描边轮廓化）读回。");

    public bool FillContains(Point point) => _model.FillContains(point);

    public IGeometryImpl? Intersect(IGeometryImpl geometry) =>
        throw new NotSupportedException("Impeller C API 无几何布尔运算。");

    /// <summary>12.2 新增：填充交集归类。Impeller C API 无布尔运算，这里退化为
    /// 边界盒粗判（OurBounds 关系）；两边都是 Impeller 几何且明显相离时给 Empty，
    /// 其余保守返回 NotCalculated——**不谎报**精确交集。</summary>
    public IntersectionResult GetFillIntersectionResult(IGeometryImpl other)
    {
        if (other is not ImpellerGeometryImpl impeller)
            return IntersectionResult.NotCalculated;
        var a = Bounds;
        var b = impeller.Bounds;
        if (!a.Intersects(b))
            return IntersectionResult.Empty;
        if (a.Contains(b))
            return IntersectionResult.FullyContains;
        if (b.Contains(a))
            return IntersectionResult.FullyInside;
        return IntersectionResult.Intersects;
    }

    public bool StrokeContains(IPen? pen, Point point)
    {
        if (pen is null || pen.Thickness <= 0)
            return false;
        var half = pen.Thickness / 2 + 0.1;
        foreach (var poly in _model.Flatten())
            for (var i = 1; i < poly.Count; i++)
                if (DistanceToSegment(point, poly[i - 1], poly[i]) <= half)
                    return true;
        return false;
    }

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lengthSq = dx * dx + dy * dy;
        if (lengthSq < double.Epsilon)
            return Point.Distance(p, a);
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lengthSq, 0, 1);
        return Point.Distance(p, new Point(a.X + t * dx, a.Y + t * dy));
    }

    public ITransformedGeometryImpl WithTransform(Matrix transform) =>
        new ImpellerTransformedGeometryImpl(this, transform);

    public bool TryGetPointAtDistance(double distance, out Point point)
    {
        (point, _, var ok) = WalkTo(distance);
        return ok;
    }

    public bool TryGetPointAndTangentAtDistance(double distance, out Point point, out Point tangent)
    {
        (point, tangent, var ok) = WalkTo(distance);
        return ok;
    }

    private (Point Point, Point Tangent, bool Ok) WalkTo(double distance)
    {
        if (distance < 0)
            return (default, default, false);
        foreach (var poly in _model.Flatten())
        {
            for (var i = 1; i < poly.Count; i++)
            {
                var segLen = Point.Distance(poly[i - 1], poly[i]);
                if (distance > segLen)
                {
                    distance -= segLen;
                    continue;
                }

                var t = segLen < double.Epsilon ? 0 : distance / segLen;
                var p = new Point(
                    poly[i - 1].X + (poly[i].X - poly[i - 1].X) * t,
                    poly[i - 1].Y + (poly[i].Y - poly[i - 1].Y) * t);
                var dir = new Point(poly[i].X - poly[i - 1].X, poly[i].Y - poly[i - 1].Y);
                var len = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
                var tangent = len < double.Epsilon
                    ? new Point(1, 0)
                    : new Point(dir.X / len, dir.Y / len);
                return (p, tangent, true);
            }
        }

        return (default, default, false);
    }

    public bool TryGetSegment(double startDistance, double stopDistance, bool startOnBeginFigure,
        out IGeometryImpl? segmentGeometry) =>
        throw new NotSupportedException("Impeller C API 无路径片段（裁段）读回。");
}

/// <summary>矩形几何。</summary>
public sealed class ImpellerRectangleGeometryImpl : ImpellerGeometryImpl
{
    internal ImpellerRectangleGeometryImpl(Rect rect)
        : base(ImpellerPathModelFactory.Rectangle(rect))
    {
    }
}

/// <summary>椭圆几何（四段三次贝塞尔，k = 4/3·(√2−1)，与 Skia Conic 同级精度）。</summary>
public sealed class ImpellerEllipseGeometryImpl : ImpellerGeometryImpl
{
    internal ImpellerEllipseGeometryImpl(Rect rect)
        : base(ImpellerPathModelFactory.Oval(rect))
    {
    }
}

/// <summary>线几何（只有描边可见，填充不含点）。</summary>
public sealed class ImpellerLineGeometryImpl : ImpellerGeometryImpl
{
    internal ImpellerLineGeometryImpl(Point p1, Point p2)
        : base(LineModel(p1, p2))
    {
    }

    private static ImpellerPathModel LineModel(Point p1, Point p2)
    {
        var model = new ImpellerPathModel { FillRule = FillRule.EvenOdd };
        var figure = new ImpellerPathModel.Figure(p1, filled: false, closed: false);
        figure.Segments.Add(new ImpellerPathModel.LineSegment(p2));
        model.Figures.Add(figure);
        return model;
    }
}

/// <summary>IStreamGeometryImpl：Open() 期间往影子模型写，Dispose 提交并失效缓存。</summary>
public sealed class ImpellerStreamGeometryImpl : ImpellerGeometryImpl, IStreamGeometryImpl
{
    internal ImpellerStreamGeometryImpl()
        : base(new ImpellerPathModel())
    {
    }

    public IStreamGeometryImpl Clone()
    {
        var clone = new ImpellerStreamGeometryImpl();
        clone.ResetModel(Model.Clone());
        return clone;
    }

    public IStreamGeometryContextImpl Open() => new Context(this);

    /// <summary>12.2 新增：一次性构建器（IStreamGeometryBuilder 继承 IGeometryContext）。
    /// 直接复用 Context——Dispose 时把影子模型提交回本几何实例。</summary>
    internal IStreamGeometryBuilder CreateBuilder() => new Context(this);

    private sealed class Context : IStreamGeometryContextImpl, IStreamGeometryBuilder
    {
        private readonly ImpellerStreamGeometryImpl _owner;
        private readonly ImpellerPathModel _model;
        private ImpellerPathModel.Figure? _current;

        public Context(ImpellerStreamGeometryImpl owner)
        {
            _owner = owner;
            _model = new ImpellerPathModel { FillRule = owner.Model.FillRule };
        }

        public void Dispose()
        {
            _current = null;
            _owner.ResetModel(_model);
        }

        public void BeginFigure(Point startPoint, bool isFilled)
        {
            _current = new ImpellerPathModel.Figure(startPoint, isFilled, false);
            _model.Figures.Add(_current);
        }

        public void LineTo(Point point, bool isStroked) =>
            EnsureFigure().Segments.Add(new ImpellerPathModel.LineSegment(point));

        public void QuadraticBezierTo(Point controlPoint, Point endPoint, bool isStroked) =>
            EnsureFigure().Segments.Add(new ImpellerPathModel.QuadSegment(controlPoint, endPoint));

        public void CubicBezierTo(Point controlPoint1, Point controlPoint2, Point endPoint, bool isStroked) =>
            EnsureFigure().Segments.Add(
                new ImpellerPathModel.CubicSegment(controlPoint1, controlPoint2, endPoint));

        public void ArcTo(Point point, Size size, double rotationAngle, bool isLargeArc,
            SweepDirection sweepDirection, bool isStroked)
        {
            var figure = EnsureFigure();
            var start = figure.Segments.Count == 0 ? figure.Start : figure.Segments[^1].End;
            ArcMath.AppendArcAsCubics(figure, start, point, size, rotationAngle, isLargeArc, sweepDirection);
        }

        public void EndFigure(bool isClosed)
        {
            if (_current is { } f)
                f.Closed = isClosed;
            _current = null;
        }

        public void SetFillRule(FillRule fillRule) => _model.FillRule = fillRule;

        /// <summary>IStreamGeometryBuilder：把已写好的影子模型包成独立几何。</summary>
        public IGeometryImpl ToGeometry() => ImpellerGeometryImpl.FromModel(_model.Clone());

        private ImpellerPathModel.Figure EnsureFigure() =>
            _current ??= StartImplicitFigure();

        private ImpellerPathModel.Figure StartImplicitFigure()
        {
            var start = _model.Figures.Count > 0 && _model.Figures[^1].Segments.Count > 0
                ? _model.Figures[^1].Segments[^1].End
                : new Point(0, 0);
            var figure = new ImpellerPathModel.Figure(start, true, false);
            _model.Figures.Add(figure);
            return figure;
        }
    }
}

/// <summary>ITransformedGeometryImpl：外层几何 + 变换（预乘进影子模型副本）。</summary>
public sealed class ImpellerTransformedGeometryImpl : ImpellerGeometryImpl, ITransformedGeometryImpl
{
    public ImpellerTransformedGeometryImpl(IGeometryImpl source, Matrix transform)
        : base(ShadowModelOf(source).Transformed(transform))
    {
        SourceGeometry = source;
        Transform = transform;
    }

    public IGeometryImpl SourceGeometry { get; }

    public Matrix Transform { get; }

    /// <summary>[RenderParity 2026-11-21] 外来几何（Skia 侧创建）不再 InvalidCast
    /// 崩渲染循环——诚实 NSE（与 DrawGeometry/DrawBitmap 的跨后端拒绝同款措辞）。</summary>
    private static ImpellerPathModel ShadowModelOf(IGeometryImpl source) =>
        source is ImpellerGeometryImpl impeller
            ? impeller.Model
            : throw new NotSupportedException(
                $"变换几何需要 ImpellerGeometryImpl（收到 {source.GetType().Name}）——跨后端几何共享不受支持。");
}

/// <summary>W3C 端点参数化弧 → 三次贝塞尔（Skia 同源算法）。</summary>
internal static class ArcMath
{
    public static void AppendArcAsCubics(ImpellerPathModel.Figure figure, Point start, Point end,
        Size size, double rotationAngleDeg, bool isLargeArc, SweepDirection sweep)
    {
        var rx = Math.Abs(size.Width);
        var ry = Math.Abs(size.Height);
        if (rx < double.Epsilon || ry < double.Epsilon || start == end)
        {
            figure.Segments.Add(new ImpellerPathModel.LineSegment(end));
            return;
        }

        var phi = rotationAngleDeg * Math.PI / 180.0;
        var cosPhi = Math.Cos(phi);
        var sinPhi = Math.Sin(phi);
        var dx2 = (start.X - end.X) / 2;
        var dy2 = (start.Y - end.Y) / 2;
        var x1p = cosPhi * dx2 + sinPhi * dy2;
        var y1p = -sinPhi * dx2 + cosPhi * dy2;

        // F.6.6 半径校正
        var lambda = x1p * x1p / (rx * rx) + y1p * y1p / (ry * ry);
        if (lambda > 1)
        {
            var s = Math.Sqrt(lambda);
            rx *= s;
            ry *= s;
        }

        var sign = isLargeArc != (sweep == SweepDirection.Clockwise) ? 1 : -1;
        var num = rx * rx * ry * ry - rx * rx * y1p * y1p - ry * ry * x1p * x1p;
        var den = rx * rx * y1p * y1p + ry * ry * x1p * x1p;
        var co = sign * Math.Sqrt(Math.Max(0, den > 0 ? num / den : 0));
        var cxp = co * rx * y1p / ry;
        var cyp = -co * ry * x1p / rx;
        var cx = cosPhi * cxp - sinPhi * cyp + (start.X + end.X) / 2;
        var cy = sinPhi * cxp + cosPhi * cyp + (start.Y + end.Y) / 2;

        double Angle(double ux, double uy, double vx, double vy)
        {
            var dot = ux * vx + uy * vy;
            var len = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
            var a = Math.Acos(Math.Clamp(dot / len, -1, 1));
            return ux * vy - uy * vx < 0 ? -a : a;
        }

        var theta1 = Angle(1, 0, (x1p - cxp) / rx, (y1p - cyp) / ry);
        var dTheta = Angle((x1p - cxp) / rx, (y1p - cyp) / ry, (-x1p - cxp) / rx, (-y1p - cyp) / ry);
        if (sweep == SweepDirection.CounterClockwise && dTheta > 0)
            dTheta -= 2 * Math.PI;
        else if (sweep == SweepDirection.Clockwise && dTheta < 0)
            dTheta += 2 * Math.PI;

        var segments = Math.Max(1, (int)Math.Ceiling(Math.Abs(dTheta) / (Math.PI / 2)));
        var delta = dTheta / segments;
        var t = 4.0 / 3.0 * Math.Tan(delta / 4);
        var theta = theta1;

        Point PointAt(double angle) => new(
            cx + rx * Math.Cos(angle) * cosPhi - ry * Math.Sin(angle) * sinPhi,
            cy + rx * Math.Cos(angle) * sinPhi + ry * Math.Sin(angle) * cosPhi);

        Point TangentAt(double angle) => new(
            -rx * Math.Sin(angle) * cosPhi - ry * Math.Cos(angle) * sinPhi,
            -rx * Math.Sin(angle) * sinPhi + ry * Math.Cos(angle) * cosPhi);

        for (var i = 0; i < segments; i++)
        {
            var t2 = theta + delta;
            var a = PointAt(theta);
            var ta = TangentAt(theta);
            var b = PointAt(t2);
            var tb = TangentAt(t2);
            var p1 = new Point(a.X + t * ta.X, a.Y + t * ta.Y);
            var p2 = new Point(b.X - t * tb.X, b.Y - t * tb.Y);
            figure.Segments.Add(new ImpellerPathModel.CubicSegment(p1, p2, b));
            theta = t2;
        }
    }
}

/// <summary>
/// [R1] 影子模型工厂：矩形/椭圆/圆角矩形的 <see cref="ImpellerPathModel"/>。
/// 用途：虚线描边降级（DrawingContext 需要任意形状的展平折线来切段——
/// 直接基元 DrawRect/DrawRoundedRect 无法携带 dash 信息）。
/// </summary>
internal static class ImpellerPathModelFactory
{
    private const double K = 0.5522847498307936; // 4/3·(√2−1)：圆弧 → 三次贝塞尔控制距

    public static ImpellerPathModel Rectangle(Rect rect)
    {
        var model = new ImpellerPathModel { FillRule = FillRule.EvenOdd };
        var figure = new ImpellerPathModel.Figure(rect.TopLeft, filled: true, closed: true);
        figure.Segments.Add(new ImpellerPathModel.LineSegment(rect.TopRight));
        figure.Segments.Add(new ImpellerPathModel.LineSegment(rect.BottomRight));
        figure.Segments.Add(new ImpellerPathModel.LineSegment(rect.BottomLeft));
        model.Figures.Add(figure);
        return model;
    }

    public static ImpellerPathModel Oval(Rect rect)
    {
        var model = new ImpellerPathModel { FillRule = FillRule.EvenOdd };
        var cx = rect.Center.X;
        var cy = rect.Center.Y;
        var rx = rect.Width / 2;
        var ry = rect.Height / 2;
        var ox = rx * K;
        var oy = ry * K;

        var figure = new ImpellerPathModel.Figure(new Point(cx, cy - ry), filled: true, closed: true);
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(cx + ox, cy - ry), new Point(cx + rx, cy - oy), new Point(cx + rx, cy)));
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(cx + rx, cy + oy), new Point(cx + ox, cy + ry), new Point(cx, cy + ry)));
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(cx - ox, cy + ry), new Point(cx - rx, cy + oy), new Point(cx - rx, cy)));
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(cx - rx, cy - oy), new Point(cx - ox, cy - ry), new Point(cx, cy - ry)));
        model.Figures.Add(figure);
        return model;
    }

    /// <summary>圆角矩形：四条直线 + 四段四分之一椭圆弧（每角独立 x/y 半径）。</summary>
    public static ImpellerPathModel RoundedRect(RoundedRect rr)
    {
        var rect = rr.Rect;
        var model = new ImpellerPathModel { FillRule = FillRule.EvenOdd };
        if (rect.Width <= 0 || rect.Height <= 0)
            return model;

        // 半径夹半边（与 Skia RRect 同防），各自独立。
        double Tlx = Math.Clamp(rr.RadiiTopLeft.X, 0, rect.Width / 2),
               Tly = Math.Clamp(rr.RadiiTopLeft.Y, 0, rect.Height / 2),
               Trx = Math.Clamp(rr.RadiiTopRight.X, 0, rect.Width / 2),
               Try_ = Math.Clamp(rr.RadiiTopRight.Y, 0, rect.Height / 2),
               Brx = Math.Clamp(rr.RadiiBottomRight.X, 0, rect.Width / 2),
               Bry = Math.Clamp(rr.RadiiBottomRight.Y, 0, rect.Height / 2),
               Blx = Math.Clamp(rr.RadiiBottomLeft.X, 0, rect.Width / 2),
               Bly = Math.Clamp(rr.RadiiBottomLeft.Y, 0, rect.Height / 2);

        var l = rect.Left;
        var t = rect.Top;
        var r = rect.Right;
        var b = rect.Bottom;
        var figure = new ImpellerPathModel.Figure(new Point(l + Tlx, t), filled: true, closed: true);

        // 上边 → 右上角（θ 0→90，y-down 顺时针）
        figure.Segments.Add(new ImpellerPathModel.LineSegment(new Point(r - Trx, t)));
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(r - Trx, t + K * Try_), new Point(r - K * Trx, t + Try_), new Point(r, t + Try_)));
        // 右边 → 右下角（θ 90→180）
        figure.Segments.Add(new ImpellerPathModel.LineSegment(new Point(r, b - Bry)));
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(r - K * Brx, b - Bry), new Point(r - Brx, b - K * Bry), new Point(r - Brx, b)));
        // 下边 → 左下角（θ 180→270）
        figure.Segments.Add(new ImpellerPathModel.LineSegment(new Point(l + Blx, b)));
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(l + Blx, b - K * Bly), new Point(l + K * Blx, b - Bly), new Point(l, b - Bly)));
        // 左边 → 左上角（θ 270→360）
        figure.Segments.Add(new ImpellerPathModel.LineSegment(new Point(l, t + Tly)));
        figure.Segments.Add(new ImpellerPathModel.CubicSegment(
            new Point(l, t + Tly - K * Tly), new Point(l + Tlx - K * Tlx, t), new Point(l + Tlx, t)));

        model.Figures.Add(figure);
        return model;
    }
}

/// <summary>
/// [R1] Skia SKPathEffect.CreateDash 的相位语义镜像：沿展平折线按
/// [on,off]×N 模式（奇数长度翻倍、长度×笔宽、Offset×笔宽为相位）切出
/// 「亮段」区间。相位跨轮廓连续（Skia 路径效果同款）。已知近似：每段以
/// DrawLine 收边（无跨段 join）；StreamGeometry 的 isStroked 标志未参与
/// （影子模型不记录该标志，描边/填充共用同一折线）。
/// </summary>
internal static class DashWalker
{
    public static IEnumerable<(Point From, Point To)> Walk(IEnumerable<List<Point>> contours, IPen pen)
    {
        var style = pen.DashStyle;
        return style is null
            ? Enumerable.Empty<(Point, Point)>()
            : Walk(contours, style.Dashes, style.Offset, pen.Thickness);
    }

    public static IEnumerable<(Point From, Point To)> Walk(
        IEnumerable<List<Point>> contours, IReadOnlyList<double>? dashes, double offset, double thickness)
    {
        if (dashes is not { Count: > 0 })
            yield break;

        var t = thickness > 0 ? thickness : 1;
        var n = dashes.Count % 2 == 0 ? dashes.Count : dashes.Count * 2; // Skia：奇数长度翻倍
        var pattern = new double[n];
        double total = 0;
        for (var i = 0; i < n; i++)
        {
            pattern[i] = Math.Max(0, dashes[i % dashes.Count]) * t;
            total += pattern[i];
        }
        if (total <= 1e-12)
            yield break;

        var phase = ((offset * t) % total + total) % total; // Skia：相位 = 进入模式的距离
        var idx = 0;
        while (idx < n && phase >= pattern[idx] - 1e-12)
        {
            phase -= pattern[idx];
            idx++;
        }
        if (idx >= n)
            idx = 0; // 相位恰为整周期
        var remain = pattern[idx] - phase;
        var on = idx % 2 == 0;

        foreach (var contour in contours)
        {
            for (var i = 1; i < contour.Count; i++)
            {
                var a = contour[i - 1];
                var b = contour[i];
                var len = Point.Distance(a, b);
                if (len <= 1e-12)
                    continue;

                double walked = 0;
                while (walked < len - 1e-12)
                {
                    var step = Math.Min(len - walked, remain);
                    if (on && step > 1e-12)
                        yield return (
                            Lerp(a, b, walked / len),
                            Lerp(a, b, (walked + step) / len));

                    walked += step;
                    remain -= step;
                    if (remain <= 1e-12)
                    {
                        // 推进到下一段非零长度区间（全零模式按实线兜底）。
                        var guard = 0;
                        do
                        {
                            idx = (idx + 1) % n;
                            remain += pattern[idx];
                            on = !on;
                            guard++;
                        }
                        while (remain <= 1e-12 && guard <= n + 1);

                        if (guard > n + 1)
                        {
                            remain = double.MaxValue;
                            on = true;
                        }
                    }
                }
            }
        }
    }

    private static Point Lerp(Point a, Point b, double k) => new(
        a.X + (b.X - a.X) * k,
        a.Y + (b.Y - a.Y) * k);
}
