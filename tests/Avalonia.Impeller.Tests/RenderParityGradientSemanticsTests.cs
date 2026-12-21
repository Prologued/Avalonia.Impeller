using Avalonia;
using Avalonia.Media;
using NImpeller;
using Xunit;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// [RenderParity 车道 2026-11-21] 渐变绘制面与 Avalonia.Skia 的语义对齐门禁。
// 参照真值：Avalonia.Skia 12.1.1 DrawingContextImpl.ConfigureGradientBrush 的
// 反编译（ilspycmd），本文件把其中可 CPU 断言的几何/代数逐条钉住：
//   ① 径向各向异性半径：radius = RadiusX（不是 max(rx,ry)），ry≠rx 用
//      T(-c)·S(1, ry/rx)·T(c) 局部矩阵把圆拉成椭圆；
//   ② 焦点（GradientOrigin ≠ Center）：两点锥形（focal,0)→(center,rx)，
//      各向异性下焦点先逆变换到「圆空间」（y: (fy−cy)·rx/ry + cy）；
//   ③ 刷子变换共轭（T(-o)·M·T(o)）与椭圆缩放的复合顺序（先椭圆后刷子）；
//   ④ 渐变不透明度**单次**落点：整份乘子烘进停止点 alpha（双重折减回归位）；
//   ⑤ 指纹与映射输入逐项对齐：GradientOrigin 参与映射后必须进指纹
//      （否则焦点改动会留陈旧渐变文字段落）。
// 像素真值（锥形 Pad 语义、焦点内外过渡）归真机清单（见车道报告），
// C API 无回读，headless 不装作验证。
// ============================================================================

public class RenderParityGradientSemanticsTests
{
    private static readonly Rect Bounds = new(0, 0, 100, 100);

    private static RadialGradientBrush Radial(
        double rx = 0.5, double ry = 0.5,
        RelativePoint? center = null, RelativePoint? origin = null)
        => new()
        {
            RadiusX = new RelativeScalar(rx, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(ry, RelativeUnit.Relative),
            Center = center ?? new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = origin ?? new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop { Color = Colors.Red, Offset = 0 },
                new GradientStop { Color = Colors.Blue, Offset = 1 },
            },
        };

    // ---- ① 各向异性半径 -----------------------------------------------------

    [Fact]
    public void Radial_AnisotropicRadius_UsesRadiusX_NotMax()
    {
        // Skia 真值：radius = RadiusX.ToValue(width)。旧实现取 max(rx, ry)——
        // rx=50/ry=100 时半径翻倍，椭圆渐变整体错形。
        var g = PaintMapper.ResolveRadialGeometry(Radial(rx: 0.5, ry: 1.0), Bounds);
        Assert.Equal(50.0, g.Radius, 3);
        Assert.False(g.FocalDiffers); // 默认 GradientOrigin == Center。
    }

    [Fact]
    public void Radial_AnisotropicRadius_LocalMatrixStretchesY()
    {
        // 局部矩阵 = T(-c)·S(1, ry/rx)·T(c)：M11=1、M22=ry/rx、
        // M32 = cy·(1−k)（x 平移为 0）。矩阵把「圆空间」映回椭圆空间：
        // 中心不动、y 距离放大 k 倍。
        var g = PaintMapper.ResolveRadialGeometry(Radial(rx: 0.5, ry: 1.0), Bounds);
        Assert.NotNull(g.LocalMatrix);
        var m = g.LocalMatrix!.Value;
        Assert.Equal(1.0, m.M11, 4);
        Assert.Equal(2.0, m.M22, 4); // ry/rx = 100/50
        Assert.Equal(0.0, m.M31, 4);
        Assert.Equal(50.0 * (1 - 2.0), m.M32, 4); // cy(1−k) = 50·(−1)

        // 语义探针：中心不动，中心正下方 25px（圆空间）映到椭圆空间 50px。
        var below = g.Center + new Vector(0, 25);
        var mapped = below.Transform(m);
        Assert.Equal(50.0, mapped.X, 3);
        Assert.Equal(100.0, mapped.Y, 3);
    }

    [Fact]
    public void Radial_IsotropicRadius_HasNoLocalMatrix()
    {
        // rx == ry：无椭圆缩放（Skia 同——局部矩阵仅在 rx≠ry 时构造）。
        var g = PaintMapper.ResolveRadialGeometry(Radial(), Bounds);
        Assert.Null(g.LocalMatrix);
        Assert.Equal(50.0, g.Radius, 3);
    }

    // ---- ② 焦点（GradientOrigin） -------------------------------------------

    [Fact]
    public void Radial_FocalPoint_MarksTwoPointAndKeepsPixelFocal()
    {
        // 焦点 ≠ 中心 → 两点锥形路径；焦点保持像素坐标（各向同性下无需换算）。
        var g = PaintMapper.ResolveRadialGeometry(
            Radial(origin: new RelativePoint(0.25, 0.5, RelativeUnit.Relative)), Bounds);
        Assert.True(g.FocalDiffers);
        Assert.Equal(25.0, g.Focal.X, 3);
        Assert.Equal(50.0, g.Focal.Y, 3);
        Assert.Equal(50.0, g.Radius, 3); // 锥形端圆 = (center, rx)。
    }

    [Fact]
    public void Radial_FocalAnisotropic_AdjustsFocalIntoCircleSpace()
    {
        // Skia 真值：各向异性时焦点 y 先映射进缩放后的「圆空间」：
        // fy' = (fy − cy)·rx/ry + cy。x 不动。
        var g = PaintMapper.ResolveRadialGeometry(
            Radial(rx: 0.5, ry: 1.0, origin: new RelativePoint(0.5, 0.75, RelativeUnit.Relative)),
            Bounds);
        Assert.True(g.FocalDiffers);
        Assert.Equal(50.0, g.Focal.X, 3);
        Assert.Equal((75.0 - 50.0) * 50.0 / 100.0 + 50.0, g.Focal.Y, 3); // 62.5
    }

    [Fact]
    public void Radial_FocalEqualsCenter_UsesPlainRadial()
    {
        // 焦点 == 中心（默认）：绝不走锥形（Skia：focal.Equals(center) 分支）。
        var g = PaintMapper.ResolveRadialGeometry(Radial(), Bounds);
        Assert.False(g.FocalDiffers);
    }

    // ---- ③ 刷子变换复合顺序 ---------------------------------------------------

    [Fact]
    public void Radial_BrushTransform_ComposesAfterEllipseScale()
    {
        // Skia 真值：val13(椭圆缩放) * val15(刷子共轭)——先椭圆后刷子。
        // 顺序敏感探针（中心点对两种顺序同值，特意取 (50,75)）：
        //   正确序：椭圆 (50,75)→(50,100)，再绕 (0,0) 旋转 90° → (−100, 50)；
        //   颠倒序：先旋转 → (−75, 50)，椭圆 y 缩放不动 y=50 → (−75, 50)。
        // 两值不同，断言即真正钉住复合顺序。
        var brush = Radial(rx: 0.5, ry: 1.0);
        brush.Transform = new RotateTransform(90);
        brush.TransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);

        var g = PaintMapper.ResolveRadialGeometry(brush, Bounds);
        Assert.NotNull(g.LocalMatrix);
        var probe = g.Center + new Vector(0, 25); // (50, 75)
        var mapped = probe.Transform(g.LocalMatrix!.Value);
        Assert.Equal(-100.0, mapped.X, 2);
        Assert.Equal(50.0, mapped.Y, 2);
    }

    // ---- ④ 不透明度单次落点 ---------------------------------------------------

    [Fact]
    public void MapGradientStops_BakesOpacityIntoStopAlpha()
    {
        // 整份乘子烘进停止点 alpha（Skia 把不透明度留给 paint alpha；本后端
        // 落点在 stops——两种引擎语义下都恰好一次，见 PaintMapper.ApplyCommon）。
        var gradient = Radial();
        var (colors, stops) = PaintMapper.MapGradientStops(gradient, 0.5);
        Assert.Equal(2, colors.Length);
        foreach (var c in colors)
            Assert.Equal(0.5f, c.Alpha, 4);
        Assert.Equal(0f, stops[0], 4);
        Assert.Equal(1f, stops[1], 4);
    }

    [Fact]
    public void MapGradientStops_FullMultiplier_KeepsStopAlpha()
    {
        var (colors, _) = PaintMapper.MapGradientStops(Radial(), 1.0);
        foreach (var c in colors)
            Assert.Equal(1f, c.Alpha, 4);
    }

    [Fact]
    public void MapGradientStops_SortsByOffset()
    {
        var gradient = Radial();
        // 乱序停止点（Offset 降序写入）。
        gradient.GradientStops.Clear();
        gradient.GradientStops.Add(new GradientStop { Color = Colors.Blue, Offset = 1 });
        gradient.GradientStops.Add(new GradientStop { Color = Colors.Red, Offset = 0 });
        var (colors, stops) = PaintMapper.MapGradientStops(gradient, 1.0);
        Assert.Equal(0f, stops[0], 4);
        Assert.Equal(1f, stops[1], 4);
        Assert.Equal(1f, colors[0].Red, 4); // Red 在前。
    }

    // ---- ⑤ 指纹与映射输入对齐 -------------------------------------------------

    [Fact]
    public void Fingerprint_GradientOrigin_NowChangesTheKey()
    {
        // RenderParity 2026-11-21 反转：GradientOrigin 参与映射（两点锥形）→
        // 必须进指纹，否则改焦点不重建渐变文字段落（陈旧缓存）。
        var a = Radial();
        var b = Radial(origin: new RelativePoint(0.25, 0.5, RelativeUnit.Relative));
        Assert.NotEqual(PaintMapper.GradientFingerprint(a), PaintMapper.GradientFingerprint(b));
    }

    [Fact]
    public void Fingerprint_RadialSameGradientOrigin_IsStable()
    {
        Assert.Equal(
            PaintMapper.GradientFingerprint(Radial()),
            PaintMapper.GradientFingerprint(Radial()));
    }

    // ---- 装配冒烟（native 拒绝时跳过，绝不装作通过） ---------------------------

    [Fact]
    public void Radial_Focal_AssemblesNativeConicalSource()
    {
        var brush = Radial(origin: new RelativePoint(0.25, 0.5, RelativeUnit.Relative));
        ImpellerColorSource? source = null;
        try
        {
            source = PaintMapper.TryCreateColorSource(brush, Bounds, 1.0);
        }
        catch (DllNotFoundException)
        {
            // 无 native 库的纯托管环境：几何断言（上方用例）已覆盖，此处诚实 Skip。
            Assert.Skip("NImpeller 原生库不可用——跳过原生源装配");
        }
        // 原生可用时装配必须成功（null 是回归，不是跳过）。
        Assert.NotNull(source);
        using var _ = source;
    }
}
