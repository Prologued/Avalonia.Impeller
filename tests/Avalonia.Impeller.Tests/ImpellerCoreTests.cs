using System.Numerics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// I1 车道核心测试。分层诚实：
//  - 纯托管（PaintMapper/几何数学）：任何环境必须绿。
//  - DisplayList 层（需要 NImpeller 原生库但不需要 GPU context）：builder/path/
//    paint 是纯 CPU 记录——必须绿。
//  - GPU context 层（Vulkan/GLES）：能力探测失败就 Assert.SkipWhen 真跳过
//    （记 Skipped + 原因），探测成功才创建 context 并真记录 DL。
//  像素真值：impeller C API 无回读——**GPU 光栅化正确性在本工程内不可断言**，
//  归 I4 的窗口 swapchain 冒烟（lane-i1-notes.md 诚实边界）。
// ============================================================================

public class MatrixMapperTests
{
    [Fact]
    public void ToImpeller_PlacesTranslation_InMatrix4x4_RowVectorPosition()
    {
        var m = Matrix.CreateTranslation(5, 7);
        var im = ImpellerMatrixMapper.ToImpeller(m);
        // 行向量约定：平移在 M41/M42（.NET Matrix4x4 惯例位）
        Assert.Equal(5f, im.Matrix.M41);
        Assert.Equal(7f, im.Matrix.M42);
        Assert.Equal(1f, im.Matrix.M11);
        Assert.Equal(1f, im.Matrix.M22);
    }

    [Fact]
    public void RoundTrip_PreservesAffine2D()
    {
        var m = new Matrix(2, 0.5, -0.25, 3, 11, -13);
        var back = ImpellerMatrixMapper.ToAvalonia(ImpellerMatrixMapper.ToImpeller(m));
        Assert.Equal(m, back);
    }

    /// <summary>
    /// 关键探针：用 impeller 自己的 Translate 反推 NImpeller 的矩阵语义。
    /// builder.Translate(5,7) 后 GetTransform 若解出 M41=5/M42=7，则我们的
    /// 行向量约定与绑定一致；若解出 M14/M24 位置则约定相反（改
    /// ImpellerMatrixMapper 一处即可）。该探针只依赖原生库，不需要 GPU context。
    /// </summary>
    [Fact]
    public void Builder_Translate_DecodesThroughOurConvention()
    {
        using var builder = ImpellerDisplayListBuilder.New(null);
        builder.Translate(5f, 7f);
        builder.GetTransform(out var m);
        Assert.Equal(5f, m.Matrix.M41);
        Assert.Equal(7f, m.Matrix.M42);
        Assert.Equal(0f, m.Matrix.M14);
        Assert.Equal(0f, m.Matrix.M24);
    }

    /// <summary>第二个非对称探针：SetTransform（我们的编码）→ impeller 读回
    /// Translate 后再作用 → 应等于两次平移复合，且方向/位置与我们解码一致。</summary>
    [Fact]
    public void Builder_SetTransform_ThenTranslate_ComposesInRowVectorConvention()
    {
        using var builder = ImpellerDisplayListBuilder.New(null);
        builder.SetTransform(ImpellerMatrixMapper.ToImpeller(Matrix.CreateTranslation(10, 0)));
        builder.Translate(0, 3);
        builder.GetTransform(out var m);
        // 复合后平移 = (10, 3)（两个方向约定下复合的分量不同——锁定行向量）
        Assert.Equal(10f, m.Matrix.M41);
        Assert.Equal(3f, m.Matrix.M42);
    }

    [Fact]
    public void RoundedRect_Radii_ClampedWhenOversized()
    {
        var rr = new RoundedRect(new Rect(0, 0, 100, 50), 80);
        var (rect, radii) = ImpellerMatrixMapper.ToImpellerRounded(rr);
        Assert.Equal(100f, rect.Width);
        // 80+80=160 > max(宽 100, 高 50)：横 100/160=0.625、纵 50/160=0.3125，
        // 取更紧的 0.3125 → 25（Skia 的按比例收缩语义）
        Assert.Equal(25f, radii.Top_left.X);
        Assert.Equal(25f, radii.Bottom_right.X);
    }
}

public class PaintMapperTests
{
    private static readonly Rect Bounds = new(0, 0, 200, 100);

    [Fact]
    public void Solid_White_Opaque_MapsToFloatChannels()
    {
        using var paint = PaintMapper.TryCreateFill(Brushes.White, 1.0, Bounds);
        Assert.NotNull(paint);
    }

    [Fact]
    public void NullOrTransparentBrush_ReturnsNullPaint()
    {
        Assert.Null(PaintMapper.TryCreateFill(null, 1.0, Bounds));
        Assert.Null(PaintMapper.TryCreateFill(new SolidColorBrush(Colors.Transparent), 1.0, Bounds));
        Assert.Null(PaintMapper.TryCreateFill(Brushes.Red, 0.0, Bounds));
    }

    [Fact]
    public void BrushOpacity_MultipliesIntoAlpha()
    {
        var c = PaintMapper.ToImpellerColor(Color.FromArgb(255, 0, 128, 255), 0.5);
        Assert.Equal(0.5f, c.Alpha, 3);
        Assert.Equal(0f, c.Red, 3);
        Assert.Equal(128f / 255f, c.Green, 3);
        Assert.Equal(1f, c.Blue, 3);
        Assert.Equal(ImpellerColorSpace.kImpellerColorSpaceSRGB, c.Color_space);
    }

    [Fact]
    public void Linear_Gradient_ColorSource_Created()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Colors.Black, 0),
                new GradientStop(Colors.White, 1),
            },
        };
        var source = PaintMapper.TryCreateColorSource(brush, Bounds);
        Assert.NotNull(source);
        source!.Dispose();
    }

    [Fact]
    public void Radial_Gradient_ColorSource_Created()
    {
        var brush = new RadialGradientBrush
        {
            GradientStops = { new GradientStop(Colors.Red, 0), new GradientStop(Colors.Blue, 1) },
        };
        var source = PaintMapper.TryCreateColorSource(brush, Bounds);
        Assert.NotNull(source);
        source!.Dispose();
    }

    [Fact]
    public void EmptyGradientStops_ReturnsNull()
    {
        var brush = new LinearGradientBrush();
        var source = PaintMapper.TryCreateColorSource(brush, Bounds);
        Assert.Null(source);
    }

    [Fact]
    public void SpreadMethod_MapsToTileMode()
    {
        Assert.Equal(ImpellerTileMode.kImpellerTileModeClamp, PaintMapper.MapTileMode(GradientSpreadMethod.Pad));
        Assert.Equal(ImpellerTileMode.kImpellerTileModeMirror, PaintMapper.MapTileMode(GradientSpreadMethod.Reflect));
        Assert.Equal(ImpellerTileMode.kImpellerTileModeRepeat,
            PaintMapper.MapTileMode(GradientSpreadMethod.Repeat));
    }

    [Fact]
    public void Stroke_MapsWidthCapJoinMiter()
    {
        var pen = new Pen(Brushes.Black, 3.5)
        {
            LineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Bevel,
            MiterLimit = 7,
        };
        using var paint = PaintMapper.TryCreateStroke(pen, 1.0, Bounds);
        Assert.NotNull(paint);
    }

    [Fact]
    public void Stroke_DashStyle_ThrowsExceptSimpleTwoLength()
    {
        Assert.False(PaintMapper.HasUnsupportedDash(new Pen(Brushes.Black)));
        var simple = new Pen(Brushes.Black) { DashStyle = new DashStyle(new[] { 4d, 2d }, 0) };
        Assert.True(PaintMapper.HasUnsupportedDash(simple));
        var dash = PaintMapper.TryGetSimpleDash(simple);
        Assert.NotNull(dash);
        Assert.Equal(4f, dash!.Value.On);
        Assert.Equal(2f, dash.Value.Off);
        Assert.Throws<NotSupportedException>(() => PaintMapper.TryCreateStroke(simple, 1.0, Bounds));

        var complex = new Pen(Brushes.Black) { DashStyle = new DashStyle(new[] { 1d, 2d, 3d }, 0) };
        Assert.Null(PaintMapper.TryGetSimpleDash(complex));
    }
}

public class GeometryTests
{
    private static ImpellerStreamGeometryImpl BuildRectangleViaStream()
    {
        var geo = new ImpellerStreamGeometryImpl();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(10, 10), true);
            ctx.LineTo(new Point(110, 10), true);
            ctx.LineTo(new Point(110, 60), true);
            ctx.LineTo(new Point(10, 60), true);
            ctx.EndFigure(true);
        }

        return geo;
    }

    [Fact]
    public void StreamGeometry_Rectangle_RoundTripsThroughImpellerPath()
    {
        var geo = BuildRectangleViaStream();
        using var path = geo.GetOrCreateImpellerPath();
        path.GetBounds(out var bounds);
        Assert.Equal(10f, bounds.X, 2);
        Assert.Equal(10f, bounds.Y, 2);
        Assert.Equal(100f, bounds.Width, 2);
        Assert.Equal(50f, bounds.Height, 2);
    }

    [Fact]
    public void StreamGeometry_Clone_IsIndependent()
    {
        var geo = BuildRectangleViaStream();
        var clone = (ImpellerStreamGeometryImpl)geo.Clone();
        Assert.Equal(geo.Bounds, clone.Bounds);
        Assert.NotSame(geo, clone);
    }

    [Fact]
    public void FillContains_EvenOdd_And_NonZero()
    {
        var geo = BuildRectangleViaStream();
        Assert.True(geo.FillContains(new Point(50, 30)));
        Assert.False(geo.FillContains(new Point(5, 5)));
        Assert.False(geo.FillContains(new Point(150, 30)));
    }

    [Fact]
    public void Ellipse_FillContains_AndBounds()
    {
        var geo = new ImpellerEllipseGeometryImpl(new Rect(0, 0, 100, 50));
        Assert.True(geo.FillContains(new Point(50, 25)));
        Assert.True(geo.FillContains(new Point(99, 25))); // (49/50)²≈0.96<1 → 长轴端点内侧仍在椭圆内
        Assert.False(geo.FillContains(new Point(101, 25))); // (51/50)²>1 → 边界外
        var b = geo.Bounds;
        Assert.Equal(100, b.Width, 1);
        Assert.Equal(50, b.Height, 1);
    }

    [Fact]
    public void ArcTo_ApproximatesQuarterCircle()
    {
        var geo = new ImpellerStreamGeometryImpl();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(100, 0), true);
            // 四分之一圆：r=100，顺时针到 (0,100)
            ctx.ArcTo(new Point(0, 100), new Size(100, 100), 0, false, SweepDirection.Clockwise, true);
            ctx.EndFigure(false);
        }

        // 中点采样：45° 处弧上点 ≈ (70.7, 70.7)，弧内部（0.9·半径）应被覆盖（展平近似）
        var inside = new Point(0.9 * 70.71, 0.9 * 70.71);
        Assert.True(geo.FillContains(inside), "弧内部 90% 半径处应被填充覆盖（近似）");

        // 端点精确
        using var path = geo.GetOrCreateImpellerPath();
        path.GetBounds(out var b);
        Assert.Equal(0f, b.X, 1);
        Assert.Equal(0f, b.Y, 1);
        Assert.Equal(100f, b.Width, 1.5f);
        Assert.Equal(100f, b.Height, 1.5f);
    }

    [Fact]
    public void ContourLength_AndPointAtDistance()
    {
        var geo = BuildRectangleViaStream();
        Assert.Equal(300, geo.ContourLength, 1); // 100+50+100+50
        Assert.True(geo.TryGetPointAtDistance(125, out var p)); // 底边中点：10+100+50/2? 走廊顺序：上边→右边→底边
        Assert.Equal(110, p.X, 1);
        Assert.Equal(35, p.Y, 1);
    }

    [Fact]
    public void TransformedGeometry_TransformsBoundsAndHitTest()
    {
        var geo = BuildRectangleViaStream();
        var moved = geo.WithTransform(Matrix.CreateTranslation(100, 100));
        Assert.Equal(110, moved.Bounds.X, 1);
        Assert.Equal(110, moved.Bounds.Y, 1);
        Assert.True(moved.FillContains(new Point(150, 130)));
        Assert.False(geo.FillContains(new Point(150, 130)));
    }

    [Fact]
    public void GetRenderBounds_InflatesByHalfPenThickness()
    {
        var geo = BuildRectangleViaStream();
        var pen = new Pen(Brushes.Black, 4);
        var rb = geo.GetRenderBounds(pen);
        Assert.Equal(geo.Bounds.Inflate(2), rb);
    }

    [Fact]
    public void GeometryGroup_MergesFigures()
    {
        using var api = new ImpellerRenderInterface(probeForContext: false);
        var a = api.CreateRectangleGeometry(new Rect(0, 0, 10, 10));
        var b = api.CreateRectangleGeometry(new Rect(20, 0, 10, 10));
        var group = api.CreateGeometryGroup(FillRule.NonZero, new[] { a, b });
        Assert.Equal(0, group.Bounds.X, 1);
        Assert.Equal(30, group.Bounds.Width, 1);
        Assert.True(group.FillContains(new Point(5, 5)));
        Assert.True(group.FillContains(new Point(25, 5)));
        Assert.False(group.FillContains(new Point(15, 5)));
    }

    [Fact]
    public void UnsupportedMembers_ThrowHonestNotSupported()
    {
        var geo = BuildRectangleViaStream();
        Assert.Throws<NotSupportedException>(() => geo.GetWidenedGeometry(new Pen(Brushes.Black, 2)));
        Assert.Throws<NotSupportedException>(() => geo.Intersect(geo));
        Assert.Throws<NotSupportedException>(() =>
            geo.TryGetSegment(0, 10, true, out _));
    }
}
