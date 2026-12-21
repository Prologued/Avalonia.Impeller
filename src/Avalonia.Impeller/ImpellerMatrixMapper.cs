using System.Numerics;
using Avalonia;
using NImpeller;

namespace Avalonia.Impeller;

/// <summary>
/// Avalonia.Matrix（行向量约定：p' = p·M，平移在 M31/M32）与
/// NImpeller 的 <see cref="ImpellerMatrix"/>（包着 System.Numerics.Matrix4x4）
/// 之间的纯映射。全部车道共用；这是矩阵约定的**唯一**换算点——若 I4 的
/// 真机冒烟发现输出镜像/转置，只改这一个文件。
/// <para>
/// 约定依据（2026-11-17 用 DisplayListBuilder 的 Translate 探针实测）：
/// NImpeller 按 .NET 惯例行向量语义消费 Matrix4x4——平移写在 M41/M42，
/// 参见 ImpellerMatrixMapperTests.Builder_Translate_DecodesThroughOurConvention。
/// </para>
/// </summary>
public static class ImpellerMatrixMapper
{
    /// <summary>Avalonia 2D 仿射矩阵 → Impeller 4x4（平移落 M41/M42）。</summary>
    public static ImpellerMatrix ToImpeller(in Matrix m) => new()
    {
        Matrix = new Matrix4x4(
            (float)m.M11, (float)m.M12, 0f, 0f,
            (float)m.M21, (float)m.M22, 0f, 0f,
            0f, 0f, 1f, 0f,
            (float)m.M31, (float)m.M32, 0f, 1f),
    };

    /// <summary>Impeller 4x4 → Avalonia 2D 仿射（丢弃 Z/W 行列；非仿射输入会被压扁）。</summary>
    public static Matrix ToAvalonia(in ImpellerMatrix im)
    {
        var m = im.Matrix;
        return new Matrix(
            m.M11, m.M12,
            m.M21, m.M22,
            m.M41, m.M42);
    }

    public static ImpellerRect ToImpellerRect(in Rect r) => new()
    {
        X = (float)r.X,
        Y = (float)r.Y,
        Width = (float)r.Width,
        Height = (float)r.Height,
    };

    public static ImpellerPoint ToImpellerPoint(Point p) => new() { X = (float)p.X, Y = (float)p.Y };

    public static ImpellerISize ToImpellerISize(PixelSize s) => new(s.Width, s.Height);

    /// <summary>RoundedRect 四角半径 → impeller 半径，并按 Skia 语义做比例
    /// 收缩：相邻角半径之和超过边长时等比缩小。Avalonia 12 的 RoundedRect
    /// 暴露 RadiiTopLeft/TopRight/BottomRight/BottomLeft（各为 Vector，
    /// X=水平半径 Y=垂直半径）——与 impeller 的 RoundingRadii 一一对应。</summary>
    public static (ImpellerRect Rect, ImpellerRoundingRadii Radii) ToImpellerRounded(
        in RoundedRect rr)
    {
        return ToImpellerRounded(rr.Rect, rr.RadiiTopLeft, rr.RadiiTopRight, rr.RadiiBottomRight, rr.RadiiBottomLeft);
    }

    /// <summary>[R1] BoxShadow 用：目标矩形（已 Inflate/Deflate 过）+ 半径模板
    /// 整体加 delta（Spread 的半径分量；负值夹 0），共用同一份比例收缩逻辑。</summary>
    public static (ImpellerRect Rect, ImpellerRoundingRadii Radii) ToImpellerRounded(
        Rect rect, RoundedRect radiiTemplate, double radiiDelta)
    {
        Vector Shift(Vector v) => new(Math.Max(0, v.X + radiiDelta), Math.Max(0, v.Y + radiiDelta));
        return ToImpellerRounded(
            rect,
            Shift(radiiTemplate.RadiiTopLeft),
            Shift(radiiTemplate.RadiiTopRight),
            Shift(radiiTemplate.RadiiBottomRight),
            Shift(radiiTemplate.RadiiBottomLeft));
    }

    private static (ImpellerRect Rect, ImpellerRoundingRadii Radii) ToImpellerRounded(
        Rect rect, Vector tl, Vector tr, Vector br, Vector bl)
    {
        double tlX = tl.X, tlY = tl.Y;
        double trX = tr.X, trY = tr.Y;
        double brX = br.X, brY = br.Y;
        double blX = bl.X, blY = bl.Y;

        if (rect.Width > 0 && rect.Height > 0)
        {
            var scale = Math.Min(
                1.0,
                Math.Min(
                    rect.Width / Math.Max(tlX + trX, double.Epsilon),
                    Math.Min(
                        rect.Width / Math.Max(blX + brX, double.Epsilon),
                        Math.Min(
                            rect.Height / Math.Max(tlY + blY, double.Epsilon),
                            rect.Height / Math.Max(trY + brY, double.Epsilon)))));
            tlX *= scale; tlY *= scale;
            trX *= scale; trY *= scale;
            brX *= scale; brY *= scale;
            blX *= scale; blY *= scale;
        }

        var radii = new ImpellerRoundingRadii
        {
            Top_left = new ImpellerPoint { X = (float)tlX, Y = (float)tlY },
            Top_right = new ImpellerPoint { X = (float)trX, Y = (float)trY },
            Bottom_left = new ImpellerPoint { X = (float)blX, Y = (float)blY },
            Bottom_right = new ImpellerPoint { X = (float)brX, Y = (float)brY },
        };
        return (ToImpellerRect(rect), radii);
    }
}
