using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using AlphaFormat = Avalonia.Platform.AlphaFormat;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R3 车道（位图与像素）——DrawBitmap 变体矩阵与离屏边界（handoff-impeller-r3.md
// §任务3/§任务4）。
//
// 覆盖分两组：
//   A) 无 GPU 可跑的契约组（DisplayList 记录是纯 CPU）：
//      · 诚实拒绝面（非本后端位图 NSE、无 context 的诚实抛、空矩形早退、
//        完全在外的源早退）——这些路径在纹理上传之前就返回；
//      · 层回放（ImpellerOffscreenLayerImpl 当 IBitmapImpl）——嵌套 DL 路径
//        零纹理上传，是"层回贴"在 C API 无回读前提下的可用性证明；
//      · RenderTargetBitmap/OffscreenLayer 的回读硬边界（Save/Lock 抛清晰
//        异常，绝不黑图装成功）与 DL 记录/Version 的存活证明。
//   B) 真 context 组（能力门控，无 EGL 的环境如实跳过）：
//      · 全源/局部源/越界源（裁剪+等比映射）/透明度调制/插值两档/纯色与渐变
//        遮罩——这些会真的调 DrawTextureRect 原生录制并触发纹理上传。
//        注意不能伪造纹理：SafeHandle 进原生 marshal 需要真句柄
//        （uninitialized SafeHandle 在 SafeHandleMarshaller.FromManaged 处
//        NRE——伪造实例只能做"身份"级测试，见 R3TextureCacheTests）。
//
// 真机像素真值归冒烟（impeller C API 无回读，评估 §C 的硬边界）。
// ============================================================================

[Collection("R3 Serial")]
public sealed class R3DrawBitmapMatrixTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    /// <summary>4×4 位图：四象限（红/绿/蓝/透明）。</summary>
    private static byte[] QuadrantPixels() => new byte[]
    {
        255, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255,
        255, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255,
        0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0,
    };

    private static ImpellerBitmapImpl Bitmap() =>
        new(new PixelSize(4, 4), Dpi96, QuadrantPixels());

    /// <summary>构造带伪造 context 的绘制上下文（缝隙在构造器里接线），画完收 DL。</summary>
    private static ImpellerDisplayList? Record(Action<IDrawingContextImpl> draw, ImpellerContext? context = null)
    {
        ImpellerDisplayList? dl = null;
        var ctx = new ImpellerDrawingContextImpl(new PixelSize(64, 64), context, built => dl = built);
        draw(ctx);
        ctx.Dispose(); // Dispose 时 build DL 并回传
        return dl;
    }

    // ---------- A1) 早退路径（纹理上传之前返回——无 GPU 可验证） ----------

    [Fact]
    public void SourceEntirelyOutsideBitmap_DoesNotThrow()
    {
        // 源矩形与位图完全不相交：ClampToBitmap 返回 null → 早退（无绘制），不抛。
        Assert.NotNull(Record(ctx => ctx.DrawBitmap(Bitmap(), 1.0,
            new Rect(10, 10, 4, 4), new Rect(0, 0, 32, 32))));
    }

    [Fact]
    public void EmptyDestOrSource_EarlyReturn_NoThrow()
    {
        Assert.NotNull(Record(ctx =>
        {
            ctx.DrawBitmap(Bitmap(), 1.0, new Rect(0, 0, 4, 4), new Rect(0, 0, 0, 0));
            ctx.DrawBitmap(Bitmap(), 1.0, new Rect(0, 0, 0, 0), new Rect(0, 0, 32, 32));
        }));
    }

    // ---------- A2) 诚实拒绝面 ----------

    [Fact]
    public void ForeignBitmapImpl_ThrowsNotSupported()
    {
        Assert.Throws<NotSupportedException>(() => Record(ctx =>
            ctx.DrawBitmap(new ForeignBitmap(), 1.0, new Rect(0, 0, 4, 4), new Rect(0, 0, 8, 8))));
    }

    [Fact]
    public void NoContext_ThrowsHonestBeforeAnyUpload()
    {
        // handoff-r3 §2：无窗口 context 时位图纹理上传不可用——诚实抛
        //（绝不用 null context 静默返回任何东西）。
        ImpellerDisplayList? dl = null;
        var ctx = new ImpellerDrawingContextImpl(new PixelSize(64, 64), onDisplayListBuilt: built => dl = built);
        Assert.Throws<InvalidOperationException>(() =>
            ctx.DrawBitmap(Bitmap(), 1.0, new Rect(0, 0, 4, 4), new Rect(0, 0, 32, 32)));
        ctx.Dispose();
        Assert.NotNull(dl);
    }

    // ---------- A3) 层回放（无 GPU 回读的可用路径） ----------

    [Fact]
    public void LayerReplay_RecordsWithoutAnyUpload()
    {
        // ImpellerOffscreenLayerImpl 是 DL 记录式层；组合器把它当 IBitmapImpl
        // 回贴（评估 A.3 DrawBitmap 行）。嵌套 DL 路径不需要纹理上传——
        // 全程无 context 也走通，证明这一点。
        var layer = new ImpellerOffscreenLayerImpl(new PixelSize(32, 32), Dpi96);
        using (var layerCtx = layer.CreateDrawingContext())
        {
            layerCtx.DrawRectangle(Brushes.CadetBlue, null, new Rect(0, 0, 32, 32));
        }

        Assert.NotNull(layer.LastDisplayList); // 层记录无需 GPU

        Assert.NotNull(Record(ctx => ctx.DrawBitmap(layer, 1.0,
            new Rect(0, 0, 32, 32), new Rect(8, 8, 64, 64))));
    }

    // ---------- A4) 离屏导出：没有绘制内容时诚实抛（R5 起回读已实现） ----------

    [Fact]
    public void RenderTargetBitmap_SaveAndLock_ThrowWhenNothingWasDrawn()
    {
        // R5 起 Save/Lock 走真回读（自建 EGL 上下文 + 自建 FBO + glReadPixels）。
        // 但"还没有绘制内容"这条边界必须保留：返回空白图与"渲染成功"在调用方
        // 眼里长得一模一样。异常文本点名成员与原因。
        var rtb = new ImpellerRenderTargetBitmapImpl(new PixelSize(16, 16), Dpi96);
        var saveEx = Assert.Throws<NotSupportedException>(
            () => rtb.Save(new MemoryStream(), new PngBitmapEncoderOptions()));
        Assert.Contains("还没有绘制内容", saveEx.Message);
        Assert.Contains("Save", saveEx.Message);

        var lockEx = Assert.Throws<NotSupportedException>(rtb.Lock);
        Assert.Contains("还没有绘制内容", lockEx.Message);
        Assert.Contains("Lock", lockEx.Message);
    }

    [Fact]
    public void RenderTargetBitmap_RecordingSurvives_AndVersionIncrements()
    {
        // 边界的另一半：像素导出（无论走哪条路）都不影响绘制记录。DL 与 Version
        // 照常；回读会按 Version 缓存快照（见 R5OffscreenReadbackTests）。
        var rtb = new ImpellerRenderTargetBitmapImpl(new PixelSize(16, 16), Dpi96);
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 16, 16));
        }

        Assert.NotNull(rtb.LastDisplayList);
        Assert.Equal(1, rtb.Version);

        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawRectangle(Brushes.Green, null, new Rect(0, 0, 8, 8));
        }

        Assert.Equal(2, rtb.Version); // 第二次绘制会话 → 版本递增
        rtb.LastDisplayList!.Dispose();
    }

    [Fact]
    public void OffscreenLayer_SaveAndLock_ThrowWhenNothingWasDrawn()
    {
        var layer = new ImpellerOffscreenLayerImpl(new PixelSize(16, 16), Dpi96);
        Assert.Throws<NotSupportedException>(
            () => layer.Save(new MemoryStream(), new PngBitmapEncoderOptions()));
        Assert.Throws<NotSupportedException>(layer.Lock);
    }
}

[Collection("R3 Serial")]
public sealed class R3DrawBitmapRealContextTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    private static TestGlContextLease? TryAcquireContext()
    {
        try
        {
            return TestGlContextFactory.TryAcquire();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ImpellerBitmapImpl Bitmap() => new(
        new PixelSize(4, 4), Dpi96, new byte[]
        {
            255, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255,
            255, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255,
            0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0,
        });

    private static ImpellerDisplayList? Record(ImpellerContext context, Action<IDrawingContextImpl> draw)
    {
        ImpellerDisplayList? dl = null;
        var ctx = new ImpellerDrawingContextImpl(new PixelSize(64, 64), context, built => dl = built);
        draw(ctx);
        ctx.Dispose();
        return dl;
    }

    // ---------- B) 变体矩阵（真纹理 + 原生 DrawTextureRect 录制） ----------

    [Fact]
    public void FullSource_FullDest_RecordsDisplayList()
    {
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文（headless/无 EGL）——DrawTextureRect 录制路径不可验证");
        var context = contextLease!.Context;
        Assert.NotNull(Record(context!, ctx => ctx.DrawBitmap(Bitmap(), 1.0,
            new Rect(0, 0, 4, 4), new Rect(8, 8, 32, 32))));
    }

    [Fact]
    public void PartialSourceRect_RecordsDisplayList()
    {
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文——变体矩阵不可验证");
        var context = contextLease!.Context;
        Assert.NotNull(Record(context!, ctx => ctx.DrawBitmap(Bitmap(), 1.0,
            new Rect(1, 1, 2, 2), new Rect(8, 8, 16, 16))));
    }

    [Fact]
    public void OutOfBoundsSource_ClampsAndMapsProportionally_Records()
    {
        // 越界源矩形：既有语义（裁剪 + 等比映射）——不抛、照录。
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文——变体矩阵不可验证");
        var context = contextLease!.Context;
        Assert.NotNull(Record(context!, ctx => ctx.DrawBitmap(Bitmap(), 1.0,
            new Rect(-2, -2, 8, 8), new Rect(4, 4, 48, 48))));
    }

    [Fact]
    public void OpacityModulation_RecordsDisplayList()
    {
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文——变体矩阵不可验证");
        var context = contextLease!.Context;
        Assert.NotNull(Record(context!, ctx => ctx.DrawBitmap(Bitmap(), 0.5,
            new Rect(0, 0, 4, 4), new Rect(8, 8, 32, 32))));
    }

    [Fact]
    public void InterpolationOptions_BothSamplingLevels_Records()
    {
        // 插值档位映射（None→Nearest、Low/Medium/High→Linear）已由
        // EffectMapperTests.Sampling_TwoModeHonestDegradation 逐档钉死；
        // 这里钉绘制路径在两档下都可用（RenderOptions 经 PushRenderOptions 进入）。
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文——变体矩阵不可验证");
        var context = contextLease!.Context;
        Assert.NotNull(Record(context!, ctx =>
        {
            foreach (var mode in new[] { BitmapInterpolationMode.None, BitmapInterpolationMode.HighQuality })
            {
                ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = mode });
                ctx.DrawBitmap(Bitmap(), 1.0, new Rect(0, 0, 4, 4), new Rect(8, 8, 32, 32));
                ctx.PopRenderOptions();
            }
        }));
    }

    [Fact]
    public void SolidOpacityMask_RecordsDisplayList()
    {
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文——遮罩路径不可验证");
        var context = contextLease!.Context;
        Assert.NotNull(Record(context!, ctx => ctx.DrawBitmap(
            Bitmap(), Brushes.Gray, new Rect(0, 0, 4, 4), new Rect(8, 8, 32, 32))));
    }

    [Fact]
    public void GradientOpacityMask_GoesThroughBrushPainter_Records()
    {
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文——遮罩路径不可验证");
        var context = contextLease!.Context;
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Colors.White, 0),
                new GradientStop(Colors.Transparent, 1),
            },
        };
        Assert.NotNull(Record(context!, ctx => ctx.DrawBitmap(
            Bitmap(), brush, new Rect(0, 0, 4, 4), new Rect(8, 8, 32, 32))));
    }
}

/// <summary>非本后端的位图替身（DrawBitmap 的类型门用例）。</summary>
internal sealed class ForeignBitmap : IBitmapImpl
{
    public PixelSize PixelSize => new(4, 4);

    public Vector Dpi => new(96, 96);

    public int Version => 1;

    public void Save(Stream stream, BitmapEncoderOptions? options) => throw new InvalidOperationException("替身不编码");

    public void Dispose()
    {
    }
}
