using System.Numerics;
using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Xunit;
using AMatrix = Avalonia.Matrix;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 平台表面车道（2026-11-21）——行向量约定（p' = p·M，平移在 M41/M42）的
// CPU 侧指纹。这条约定承载两次真实事故：
//  * 2026-11（Canvas3D GPU 重写）：MVP 写成 P*V（列向量直觉）→ 整场景只剩
//    清屏色、零 GL 错误——最终靠缩放矩阵探针 + 交换乘序三轮真机二分定位，
//    修成 V*V 序（v·(V·P) = (v·V)·P，视图先作用；Canvas3DControl.cs 的
//    "行向量约定：v·(V·P)"注释即那次教训）；
//  * 2026-11-21（本车道复核）：GizmoOverlay.Project 仍是 P*V 形
//    （数值复核：视锥内的点经 v·(P·V) 得 w≤0 或野 NDC——跨车道请求，见
//    docs/audit/2026-11-21/impeller-lane-platform-report.md）。
// 纯推理绕不开这类 bug（两种乘法都能自圆其说），所以这里把约定落成可断言
// 的指纹：.NET 的 Vector4.Transform 是行向量、平移在第 4 行；本后端矩阵
// 映射（ImpellerMatrixMapper）与 Y 翻转（ImpellerYFlip）与之逐位一致；
// V*P 与 P*V 对同一相机/同一世界点给出**不同**结果且只有前者把目标点投到
// 屏幕中心。
// ============================================================================

public class PlatformSurfaceMatrixFingerprintTests
{
    [Fact]
    public void SystemNumerics_Transform_Is_RowVector_TranslationInM41M42()
    {
        // 整个仓库矩阵约定的地基（ImpellerMatrixMapper 类头引的 2026-11-17
        // Translate 探针实测）：v·M，平移写 M41/M42（第 4 **行**）。
        var m = AMatrix.Identity.ToMatrix4x4ForProbe();
        m.M41 = 5f;
        m.M42 = -3f;
        var p = Vector4.Transform(new Vector4(0f, 0f, 0f, 1f), m);
        Assert.Equal(5f, p.X, 4f);
        Assert.Equal(-3f, p.Y, 4f);
        Assert.Equal(0f, p.Z, 4f);
        Assert.Equal(1f, p.W, 4f);
    }

    [Fact]
    public void MatrixMapper_RoundTrips_Translation_In_RowFour()
    {
        // Avalonia（M31/M32 平移）↔ Impeller（M41/M42 平移）：换算是唯一
        // 事实源，往返必须无损——错一格就是所有呈现内容平移错位。
        var source = new AMatrix(1, 0, 0, 1, 11.5, -7.25);
        var round = ImpellerMatrixMapper.ToAvalonia(ImpellerMatrixMapper.ToImpeller(source));
        Assert.Equal(source.M11, round.M11, 5);
        Assert.Equal(source.M12, round.M12, 5);
        Assert.Equal(source.M21, round.M21, 5);
        Assert.Equal(source.M22, round.M22, 5);
        Assert.Equal(source.M31, round.M31, 5);
        Assert.Equal(source.M32, round.M32, 5);

        var imp = ImpellerMatrixMapper.ToImpeller(source).Matrix;
        Assert.Equal(11.5f, imp.M41, 4f);
        Assert.Equal(-7.25f, imp.M42, 4f);
    }

    [Fact]
    public void YFlip_Puts_Its_Translation_In_RowFour_Too()
    {
        // y' = height − y：scaleY=-1（对角）+ translateY=height（M42）。
        // 行向量约定下对 (x, y) 作用一次的指纹：
        var flip = ImpellerYFlip.WrapMatrixFor(isYFlipped: true, new PixelSize(0, 100));
        Assert.NotNull(flip);
        var m = flip!.Value.Matrix;
        Assert.Equal(-1f, m.M22, 5f);
        Assert.Equal(100f, m.M42, 5f);
        Assert.Equal(1f, m.M11, 5f);
        Assert.Equal(1f, m.M33, 5f);
        Assert.Equal(1f, m.M44, 5f);

        var top = Vector4.Transform(new Vector4(3f, 0f, 0f, 1f), m);   // 顶行
        var bottom = Vector4.Transform(new Vector4(3f, 100f, 0f, 1f), m); // 底行
        Assert.Equal(100f, top.Y, 4f);
        Assert.Equal(0f, bottom.Y, 4f);

        // 不翻转 = 不包装（无谓的 identity 包装会多一层 DL 开销）。
        Assert.Null(ImpellerYFlip.WrapMatrixFor(isYFlipped: false, new PixelSize(100, 100)));
    }

    [Fact]
    public void ViewTimesProjection_Puts_The_Target_AtNdcCenter_ProjectionTimesView_DoesNot()
    {
        // 乘序指纹（2026-11 真机事故 + 2026-11-21 GizmoOverlay 复核的可执行
        // 版）：右-handed look-at（.NET CreateLookAt：zaxis = eye−target，
        // 相机看 −Z）+ 透视（M34=−1 的行向量钩子）。
        var eye = new Vector3(200f, -50f, -300f);
        var target = Vector3.Zero;
        var view = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1.5f, 1f, 1e6f);

        // 正确序（真机修成的那版）：v·(V·P) —— 目标点（正对相机）应落 NDC
        // 中心且 w>0。
        var right = Vector4.Transform(new Vector4(target, 1f), view * proj);
        Assert.True(right.W > 0.0001f, $"V*P must give positive w, got {right.W}");
        Assert.Equal(0f, right.X / right.W, 4f);
        Assert.Equal(0f, right.Y / right.W, 4f);

        // 错误序（历史 bug 形）：v·(P·V) —— 同一点 w≤0（投影后"在相机后"，
        // 屏幕上就是什么都不剩）或 NDC 野值。断言**两种结果不同**而不是断言
        // 具体坏值——把"乘序有影响"本身钉成回归 tripwire。
        var wrong = Vector4.Transform(new Vector4(target, 1f), proj * view);
        var samePoint = MathF.Abs(wrong.X - right.X) < 1e-3f
                     && MathF.Abs(wrong.Y - right.Y) < 1e-3f
                     && MathF.Abs(wrong.W - right.W) < 1e-3f;
        Assert.False(samePoint, "P*V must NOT agree with V*P for an off-axis camera");
        Assert.True(wrong.W <= 0.0001f || MathF.Abs(wrong.X / wrong.W) > 0.01f,
            $"P*V must put the on-target point off-center or behind (got w={wrong.W}, ndc=({wrong.X / wrong.W},{wrong.Y / wrong.W}))");
    }
}

// ---- 测试本地小扩展（不进生产面） -------------------------------------------
internal static class ProbeMatrixExtensions
{
    /// <summary>Avalonia 2D 仿射 → 4x4（与 ImpellerMatrixMapper 相同的行向量
    /// 落位；测试本地副本避免为了断言而把生产映射的输出形状抄进断言）。</summary>
    public static Matrix4x4 ToMatrix4x4ForProbe(this in AMatrix m) => new(
        (float)m.M11, (float)m.M12, 0f, 0f,
        (float)m.M21, (float)m.M22, 0f, 0f,
        0f, 0f, 1f, 0f,
        (float)m.M31, (float)m.M32, 0f, 1f);

    public static AMatrix WithTranslation(double tx, double ty)
        => new(1, 0, 0, 1, tx, ty);
}
