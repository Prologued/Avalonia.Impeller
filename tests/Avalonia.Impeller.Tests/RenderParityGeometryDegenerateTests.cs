using Avalonia;
using Avalonia.Media;
using Xunit;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// [RenderParity 车道 2026-11-21] 段类型完备与退化几何的行为锚点
// （任务清单第 2 项；Skia 同类输入的行为为参照）：
//   ① 二次/三次/弧段：端点精确落在目标点、展平折线连续无跳变、
//      椭圆弧长近似在容差内（k=4/3(√2−1) 三次贝塞尔的固有精度）；
//   ② 闭合语义：EndFigure(true) 的轮廓折线首尾相接；
//   ③ 退化输入：零长线段/空几何/半径为零的弧——确定性无操作，
//      绝不抛、绝不产生假命中（Skia：确定性 no-op / 退化路径）；
//   ④ TryGetPointAtDistance 的折线行走边界（负距离/超全长）。
// ============================================================================

public class RenderParityGeometryDegenerateTests
{
    // ---- ① 段类型完备 -----------------------------------------------------------

    [Fact]
    public void StreamGeometry_QuadCubicArc_AllReachExactEndpoints()
    {
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.QuadraticBezierTo(new Point(10, 20), new Point(20, 0), true);
            ctx.CubicBezierTo(new Point(30, -10), new Point(40, 10), new Point(50, 0), true);
            ctx.ArcTo(new Point(70, 0), new Size(10, 10), 0, false, SweepDirection.Clockwise, true);
            ctx.EndFigure(false);
        }

        var poly = geometry.Model.Flatten()[0];
        Assert.Equal(new Point(0, 0), poly[0]);
        // 二次/三次段的终点由段定义精确给出（FlattenCubic 末点原样 Add）。
        Assert.Contains(new Point(20, 0), poly);
        Assert.Contains(new Point(50, 0), poly);
        Assert.True(poly.IndexOf(new Point(20, 0)) < poly.IndexOf(new Point(50, 0)));
        // 弧段终点由圆心解算的浮点几何给出（W3C F.6.5 语义：圆心被解得使两端点
        // 落在椭圆上）——1e-6 容差，与 Skia 的 arc→cubic 同级精度。
        Assert.Equal(70.0, poly[^1].X, 6);
        Assert.Equal(0.0, poly[^1].Y, 6);
    }

    [Fact]
    public void StreamGeometry_FlattenedPolyline_IsContinuous()
    {
        // 展平折线相邻点必须稠密（贝塞尔递归的平坦度保证：无长距离跳变）。
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.CubicBezierTo(new Point(0, 100), new Point(100, 100), new Point(100, 0), true);
            ctx.EndFigure(true);
        }

        var poly = geometry.Model.Flatten()[0];
        Assert.True(poly.Count >= 8, $"半圆弧展平点数 {poly.Count} 过少");
        // fix-2（2026-11-22）：闭合轮廓的最后一步是 Flatten() 对 Closed 图显式
        // `poly.Add(poly[0])` 的**直线弦**（本例 (100,0)→(0,0) 恰 100px）——
        // 直线段一步就是精确表示，不存在平坦度误差；平坦度预算约束的是贝塞尔
        // 递归产生的内部步。基线把弦步也按 30px 预算查，第 191 步（闭合弦）
        // 必然误红。这里先把闭合点钉死为"恰为起点"（弦的正确性由恒等承载），
        // 再对内部步查预算。
        Assert.Equal(poly[0], poly[^1]);
        for (var i = 1; i < poly.Count - 1; i++)
        {
            var step = Avalonia.Point.Distance(poly[i - 1], poly[i]);
            Assert.True(step < 30.0, $"第 {i} 步长 {step} 超过平坦度预算（折线断裂）");
        }
    }

    [Fact]
    public void OvalFactory_ContourLengthApproximatesPiAPlusB()
    {
        // 椭圆周长 ≈ π(a+b)（Ramanujan 一阶）；k 常数三次贝塞尔近似的固有
        // 误差 ~0.1%——2% 容差是段级近似与周长公式共同的预算。
        var geometry = new ImpellerEllipseGeometryImpl(new Rect(0, 0, 100, 60));
        var expected = Math.PI * (50.0 + 30.0);
        Assert.InRange(geometry.ContourLength, expected * 0.98, expected * 1.02);
    }

    [Fact]
    public void ArcTo_ZeroRadii_DegeneratesToLine()
    {
        // Skia AddArcToPath 同款护栏：半径过小 → 直接连线到端点。
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.ArcTo(new Point(30, 0), new Size(0, 0), 0, false, SweepDirection.Clockwise, true);
            ctx.EndFigure(false);
        }

        var poly = geometry.Model.Flatten()[0];
        Assert.Equal(2, poly.Count); // 起点直达终点：一条直线段。
        Assert.Equal(new Point(30, 0), poly[^1]);
    }

    // ---- ② 闭合语义 ---------------------------------------------------------------

    [Fact]
    public void ClosedFigure_FlattenedPolyline_ClosesFirstToLast()
    {
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.LineTo(new Point(10, 0), true);
            ctx.LineTo(new Point(10, 10), true);
            ctx.EndFigure(true); // 闭合。
        }

        var poly = geometry.Model.Flatten()[0];
        Assert.Equal(poly[0], poly[^1]);
    }

    [Fact]
    public void OpenFigure_FlattenedPolyline_DoesNotClose()
    {
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.LineTo(new Point(10, 0), true);
            ctx.LineTo(new Point(10, 10), true);
            ctx.EndFigure(false);
        }

        var poly = geometry.Model.Flatten()[0];
        Assert.NotEqual(poly[0], poly[^1]);
    }

    // ---- ③ 退化输入 -----------------------------------------------------------------

    [Fact]
    public void ZeroLengthLineGeometry_FillsNothing_ContourZero()
    {
        // Skia：零长轮廓不参与填充（StrokeContains 视笔帽而定，填充恒否）。
        var geometry = new ImpellerLineGeometryImpl(new Point(5, 5), new Point(5, 5));
        Assert.Equal(0.0, geometry.ContourLength, 6);
        Assert.False(geometry.FillContains(new Point(5, 5)));
        Assert.False(geometry.FillContains(new Point(50, 50)));
    }

    [Fact]
    public void EmptyStreamGeometry_AllQueriesAreDegenerate_NoThrow()
    {
        var geometry = new ImpellerStreamGeometryImpl();
        Assert.Equal(default, geometry.Bounds);
        Assert.Equal(0.0, geometry.ContourLength, 6);
        Assert.False(geometry.FillContains(new Point(1, 1)));
        Assert.False(geometry.StrokeContains(new Pen(Brushes.Black, 4), new Point(1, 1)));
        Assert.False(geometry.TryGetPointAtDistance(0, out _));
    }

    [Fact]
    public void DegenerateSizes_RectAndOvalGeometries_NoThrow()
    {
        // 工厂层退化输入（Skia：零宽路径，确定性无操作——包围盒照实、
        // 零面积，绝不在装配/查询上抛）。
        var rect = new ImpellerRectangleGeometryImpl(new Rect(0, 0, 0, 100));
        Assert.Equal(0.0, rect.Bounds.Width, 6);
        Assert.Equal(100.0, rect.Bounds.Height, 6);
        Assert.False(rect.FillContains(new Point(0, 50))); // 零宽：无内点。

        var oval = new ImpellerEllipseGeometryImpl(new Rect(0, 0, -10, 10));
        Assert.False(oval.FillContains(new Point(100, 100))); // 明确外部点。
    }

    // ---- ④ 折线行走边界 ---------------------------------------------------------------

    [Fact]
    public void WalkTo_NegativeDistance_Fails_ClosedFigureWalksFullContour()
    {
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.LineTo(new Point(30, 0), true);
            ctx.LineTo(new Point(30, 10), true);
            ctx.LineTo(new Point(0, 10), true);
            ctx.EndFigure(true); // 矩形闭合 → 周长 30+10+30+10 = 80。
        }

        Assert.False(geometry.TryGetPointAtDistance(-1, out _));
        Assert.True(geometry.TryGetPointAtDistance(80.0 - 0.5, out var nearEnd));
        Assert.True(nearEnd.Y > 0, "末端应在回程（左边或底边）上");
        // 超全长 → false（不环绕到下周期）。
        Assert.False(geometry.TryGetPointAtDistance(80.0 + 1, out _));
    }

    [Fact]
    public void TryGetPointAndTangent_MidSegment_IsUnitLength()
    {
        var geometry = new ImpellerStreamGeometryImpl();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.LineTo(new Point(40, 0), true);
            ctx.EndFigure(false);
        }

        Assert.True(geometry.TryGetPointAndTangentAtDistance(20, out var p, out var t));
        Assert.Equal(20.0, p.X, 4);
        Assert.Equal(0.0, p.Y, 4);
        Assert.Equal(1.0, Math.Sqrt(t.X * t.X + t.Y * t.Y), 4);
    }
}
