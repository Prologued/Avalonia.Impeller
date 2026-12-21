using System;
using System.Linq;
using Avalonia;
using Avalonia.Impeller.Platform;
using Avalonia.Impeller.Text;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 渐变文字（2026-11-19 lane-b1）——渐变前景经 ColorSource 烘进 ParagraphStyle
// 的装配与缓存门禁。分三层：
//   ① 纯托管：GradientFingerprint 内容判据（无 native、无字体依赖）。
//   ② CPU 侧段落契约（native typography + 字体，TypographyGuard 同款门）：
//      缓存按 (颜色, 渐变指纹) 命中/重建；渐变绘制全程不抛并录进 DisplayList。
//   ③ GPU 像素判据（本机离屏回读可用时）：左半红/右半蓝——这是"native 段落
//      栈真的吃 SetColorSource"的唯一证据链；不可用时如实 Skip，不假绿。
//
// GPU 串行集合：本类与 R5OffscreenReadbackTests 都驱动进程唯一的离屏 GLES
// 栈——xUnit 默认并行跑类，两个 GPU 用例并发时观察到 R5 的层回读偶发
// "B=0"（2026-11-19 实测；单跑全绿）。R4 文本矩阵已有同款串行先例
//（"R4 Text Serial"），这里对 GPU 族照做：同集合的类不并行。
// ============================================================================

[CollectionDefinition("Impeller Gpu Serial", DisableParallelization = true)]
public sealed class ImpellerGpuSerialCollectionDefinition { }

[Collection("Impeller Gpu Serial")]
public sealed class ImpellerGradientTextTests
{
    static ImpellerGradientTextTests()
    {
        // 无头一站式（幂等）——与 R4/TextShaper 测试同款。
        ImpellerTextServices.InstallHeadless();
    }

    private static LinearGradientBrush RedBlueGradient() => new()
    {
        StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop { Color = Colors.Red, Offset = 0 },
            new GradientStop { Color = Colors.Blue, Offset = 1 },
        },
    };

    // ---------- ① GradientFingerprint（纯托管） ----------

    [Fact]
    public void Fingerprint_IdenticalContentDifferentInstances_AreEqual()
    {
        // 同内容两个实例 → 同指纹：缓存不因换实例白重建。
        Assert.Equal(
            PaintMapper.GradientFingerprint(RedBlueGradient()),
            PaintMapper.GradientFingerprint(RedBlueGradient()));
    }

    [Fact]
    public void Fingerprint_NonGradientBrushes_ReturnNull()
    {
        // 纯色与 null → 无指纹（固态路径按颜色判缓存）；渐变族（含空停止点的）
        // 一律有指纹——空停止点照样要区分"现在没画"与"刚改成了空"。
        Assert.Null(PaintMapper.GradientFingerprint(Brushes.Red));
        Assert.Null(PaintMapper.GradientFingerprint(null));
        Assert.NotNull(PaintMapper.GradientFingerprint(new RadialGradientBrush()));
    }

    [Fact]
    public void Fingerprint_AnyContentChange_ChangesTheKey()
    {
        var baseline = PaintMapper.GradientFingerprint(RedBlueGradient());

        // 停止点颜色。
        var stopColor = RedBlueGradient();
        stopColor.GradientStops[1].Color = Colors.Green;
        Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(stopColor));

        // 停止点 Offset。
        var offset = RedBlueGradient();
        offset.GradientStops[0].Offset = 0.25;
        Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(offset));

        // SpreadMethod。
        var spread = RedBlueGradient();
        spread.SpreadMethod = GradientSpreadMethod.Reflect;
        Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(spread));

        // 刷子不透明度。
        var opacity = RedBlueGradient();
        opacity.Opacity = 0.5;
        Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(opacity));

        // 渐变几何（起点）。
        var geometry = RedBlueGradient();
        geometry.StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative);
        Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(geometry));

        // brush.Transform。
        var transform = RedBlueGradient();
        transform.Transform = new RotateTransform(30);
        Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(transform));

        // 类型判别：radial/conic 与 linear 同内容也不同键。
        Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(new RadialGradientBrush
        {
            GradientStops = { new GradientStop { Color = Colors.Red, Offset = 0 } },
        }));
    }

    [Fact]
    public void Fingerprint_TransformOrigin_IsNowPartOfTheKey()
    {
        // 车道 A-5（2026-11-20）反转：MapGradientTransform 起读 TransformOrigin
        // （T(-o)·M·T(o)，Skia 同式）——指纹必须与映射的输入逐项对齐，改它
        // **必须**触发段落重建，否则旋转刷子的文字会留陈旧段落。
        // 回归位：默认 (0,0)（未显式设置）与显式 (0,0) 指纹相等。
        var a = RedBlueGradient();
        var b = RedBlueGradient();
        Assert.Equal(PaintMapper.GradientFingerprint(a), PaintMapper.GradientFingerprint(b));

        b.TransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        Assert.NotEqual(PaintMapper.GradientFingerprint(a), PaintMapper.GradientFingerprint(b));

        // 只在**有 Transform** 时 origin 才参与映射；但指纹无条件纳入（简单且
        // 安全：无 Transform 的刷子改 origin 不改视觉，多一次无害重建）。
        var noTransform = RedBlueGradient();
        noTransform.Transform = null;
        var noTransformMoved = RedBlueGradient();
        noTransformMoved.Transform = null;
        noTransformMoved.TransformOrigin = new RelativePoint(1, 1, RelativeUnit.Relative);
        Assert.NotEqual(
            PaintMapper.GradientFingerprint(noTransform),
            PaintMapper.GradientFingerprint(noTransformMoved));
    }

    [Fact]
    public void Fingerprint_IsCultureInvariant()
    {
        // 缓存键不能随线程区域设置漂移（"R" + InvariantCulture）。
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture =
                System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            var fr = PaintMapper.GradientFingerprint(RedBlueGradient());
            System.Globalization.CultureInfo.CurrentCulture =
                System.Globalization.CultureInfo.GetCultureInfo("ja-JP");
            var ja = PaintMapper.GradientFingerprint(RedBlueGradient());
            Assert.Equal(fr, ja);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }
    }

    // ---------- ② 段落装配与缓存（native typography 门） ----------

    private static GlyphTypeface? TryCreateDefaultTypeface()
    {
        var mgr = ImpellerFontManager.Shared;
        var family = mgr.GetDefaultFontFamilyName();
        if (string.IsNullOrEmpty(family))
            return null;
        if (!mgr.TryCreateGlyphTypeface(family, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var platform))
            return null;
        return new GlyphTypeface(platform!);
    }

    private static ImpellerGlyphRunImpl? TryShapeRun(string text)
    {
        var typeface = TryCreateDefaultTypeface();
        if (typeface is null)
            return null;
        var buffer = new ImpellerTextShaper().ShapeText(
            text.AsMemory(), new TextShaperOptions(typeface, 20d));
        var glyphInfos = Enumerable.Range(0, buffer.Length).Select(i => buffer[i]).ToArray();
        return ImpellerGlyphRunImpl.Create(typeface, 20d, glyphInfos, new Point(4, 24));
    }

    private static ImpellerColorSource? TryCreateSource(IBrush brush)
    {
        try
        {
            return PaintMapper.TryCreateColorSource(brush, new Rect(0, 0, 200, 30));
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException)
        {
            Assert.Skip($"NImpeller 原生库不可用：{ex.GetType().Name}");
            return null;
        }
    }

    [Fact]
    public void ParagraphCache_SameGradientKey_ReusesParagraph()
    {
        TypographyGuard.RequireNativeTypography();
        var run = TryShapeRun("grad");
        Assert.SkipUnless(run is not null, "无可用系统字体");

        var key = PaintMapper.GradientFingerprint(RedBlueGradient())!;
        using var source1 = TryCreateSource(RedBlueGradient());
        using var source2 = TryCreateSource(RedBlueGradient());
        Assert.NotNull(source1);
        Assert.NotNull(source2);

        var white = PaintMapper.ToImpellerColor(Colors.White, 1.0);
        var first = run!.GetOrCreateParagraph(white, source1, key);
        var second = run.GetOrCreateParagraph(white, source2, key);
        Assert.Same(first.Paragraph, second.Paragraph); // 内容指纹相等 → 缓存命中
    }

    [Fact]
    public void ParagraphCache_GradientContentChange_RebuildsParagraph()
    {
        TypographyGuard.RequireNativeTypography();
        var run = TryShapeRun("grad");
        Assert.SkipUnless(run is not null, "无可用系统字体");

        var keyA = PaintMapper.GradientFingerprint(RedBlueGradient())!;
        var mutated = RedBlueGradient();
        mutated.GradientStops[1].Color = Colors.Green; // 原地改内容：指纹必须变
        var keyB = PaintMapper.GradientFingerprint(mutated)!;
        Assert.NotEqual(keyA, keyB);

        using var sourceA = TryCreateSource(RedBlueGradient());
        using var sourceB = TryCreateSource(mutated);
        Assert.NotNull(sourceA);
        Assert.NotNull(sourceB);

        var white = PaintMapper.ToImpellerColor(Colors.White, 1.0);
        var a = run!.GetOrCreateParagraph(white, sourceA, keyA);
        var b = run.GetOrCreateParagraph(white, sourceB, keyB);
        Assert.NotSame(a.Paragraph, b.Paragraph); // 指纹变 → 重建（旧段落已被替换处置）

        // 渐变 → 纯色：键 null ≠ 指纹串 → 再重建（历史"换色重建"语义的推广）。
        var black = PaintMapper.ToImpellerColor(Colors.Black, 1.0);
        var c = run.GetOrCreateParagraph(black, null, null);
        Assert.NotSame(b.Paragraph, c.Paragraph);

        // 纯色 → 同纯色：命中（回归位——别把历史缓存行为改没了）。
        var c2 = run.GetOrCreateParagraph(black, null, null);
        Assert.Same(c.Paragraph, c2.Paragraph);
    }

    [Fact]
    public void DrawGlyphRun_GradientForeground_RecordsIntoDisplayList()
    {
        TypographyGuard.RequireNativeTypography();
        var run = TryShapeRun("gradient text");
        Assert.SkipUnless(run is not null, "无可用系统字体");

        ImpellerDisplayList? captured = null;
        using (var ctx = new ImpellerDrawingContextImpl(new PixelSize(200, 48), dl => captured = dl))
        {
            ctx.DrawGlyphRun(RedBlueGradient(), run!);
            // 同 run 紧接着纯色绘制：渐变→纯色的缓存替换路径全程不抛。
            ctx.DrawGlyphRun(Brushes.Black, run);
        }

        Assert.NotNull(captured); // Dispose 时真把 DL 建出来了——装配路径全程未抛
    }

    [Fact]
    public void DrawGlyphRun_EmptyStopsGradient_FallsBackToRepresentativeColor()
    {
        // 无停止点 → TryCreateColorSource 返回 null → 代表色回退（诚实限制）。
        // 断言方式：不抛 + DL 建出来（颜色值本身是 ToImpellerColor 的纯函数，
        // 由 R1 的 RepresentativeColor 用例钉住）。
        TypographyGuard.RequireNativeTypography();
        var run = TryShapeRun("flat");
        Assert.SkipUnless(run is not null, "无可用系统字体");

        var empty = new LinearGradientBrush(); // 无 GradientStops
        Assert.Null(PaintMapper.TryCreateColorSource(empty, new Rect(0, 0, 100, 20)));

        ImpellerDisplayList? captured = null;
        using (var ctx = new ImpellerDrawingContextImpl(new PixelSize(120, 40), dl => captured = dl))
            ctx.DrawGlyphRun(empty, run!);
        Assert.NotNull(captured);
    }

    // ---------- ③ GPU 像素判据（离屏回读可用时） ----------

    [Fact]
    public void GradientGlyphRun_PixelTruth_ColorVariesAcrossTheRun()
    {
        TypographyGuard.RequireNativeTypography();
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        // fix-2 同款（2026-11-22）：栅栏能力是独立于 IsAvailable 的环境事实
        //（ANGLE 退化时 glFenceSync 返回 NULL），缺失即诚实跳过。
        Assert.SkipUnless(
            ImpellerOffscreenRenderer.FenceSyncAvailable(out var fenceReason),
            $"本机栅栏回读不可用：{fenceReason}");

        var run = TryShapeRun("HHHHHHHHHH");
        Assert.SkipUnless(run is not null, "无可用系统字体");

        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(200, 48), new Vector(96, 96));
        using (var ctx = rt.CreateDrawingContext())
        {
            ctx.Clear(Colors.Transparent);
            ctx.DrawGlyphRun(RedBlueGradient(), run!);
        }

        using var frame = rt.Lock();
        // 采样窗取 run 实际行盒（BaselineOrigin=（4,24）、20px 字号 → 字形带
        // y∈[6,34]、x∈[4, 4+AdvanceWidth]）；同带内左 1/4 vs 右 1/4 比色：
        // 渐变被尊重 → 左红右蓝；退化代表色 → 两侧同为紫；native 不吃
        // ColorSource → 两侧同白/同黑。先分开诊断"没渲出"与"渲了但不渐变"。
        var x0 = (int)Math.Floor(run!.BaselineOrigin.X);
        var x1 = (int)Math.Ceiling(run.BaselineOrigin.X + run.AdvanceWidth);
        var y0 = 6;
        var y1 = 34;
        var quarter = Math.Max(1, (x1 - x0) / 4);
        long leftR = 0, leftB = 0, rightR = 0, rightB = 0, leftN = 0, rightN = 0, total = 0;
        var row = new byte[frame.RowBytes];
        for (var y = y0; y <= y1; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(
                System.IntPtr.Add(frame.Address, y * frame.RowBytes), row, 0, row.Length);
            for (var x = x0; x <= x1 && x < 200; x++)
            {
                if (row[x * 4 + 3] < 60)
                    continue; // 透明背景/抗锯齿边
                total++;
                if (x < x0 + quarter)
                {
                    leftR += row[x * 4];
                    leftB += row[x * 4 + 2];
                    leftN++;
                }
                else if (x > x1 - quarter)
                {
                    rightR += row[x * 4];
                    rightB += row[x * 4 + 2];
                    rightN++;
                }
            }
        }

        Assert.True(total > 200,
            $"文字覆盖区几乎没采到着色像素（total={total}）——段落根本没渲出来");
        Assert.True(leftN > 0 && rightN > 0, $"左右采样窗一侧为空（left={leftN}, right={rightN}）");

        var leftRedness = leftR / (double)leftN - leftB / (double)leftN;
        var rightBlueness = rightB / (double)rightN - rightR / (double)rightN;
        Assert.True(leftRedness > 40,
            $"左侧应偏红（实际 red-blue 差 {leftRedness:F1}）——渐变未被尊重或方向反了");
        Assert.True(rightBlueness > 40,
            $"右侧应偏蓝（实际 blue-red 差 {rightBlueness:F1}）——渐变未被尊重或方向反了");
    }
}
