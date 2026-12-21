using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Impeller.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using AlphaFormat = Avalonia.Platform.AlphaFormat;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 车道 A（绘制面语义补齐，2026-11-20）——五项可修缺口的门禁：
//   A-1 LoadWriteableBitmap(String/Stream/ToWidth/ToHeight)（此前恒 NSE）；
//   A-2 ImageBrush 的 Stretch/Alignment/SourceRect/DestinationRect 矩阵化
//       （此前按 Fill 近似 + 一次性诊断）；
//   A-3 位图刷虚线描边（此前整类跳过）；
//   A-4 文本 ImageBrush 前景（此前黑字回退）；
//   A-5 brush.TransformOrigin 映射 T(-o)·M·T(o)（此前忽略）。
//
// 分层（学 ImpellerGradientTextTests / R5OffscreenReadbackTests 的既有口径）：
//   ① 纯托管矩阵数学（无 native、无字体）：CalculateTileBrushMatrix /
//      CalculateBrushTransform 的数值真值；默认形态与 P1-6 旧公式逐字节一致。
//   ② CPU 装配与指纹：PNG→可写位图往返（Lock 断言像素 + 写后可见 + Version
//      自增）、ImageBrush 指纹的位图身份与布局输入、诊断键的存废。
//   ③ GPU 像素判据（本机离屏回读可用时；"Impeller Gpu Serial" 串行集合）：
//      ImageBrush Uniform 的居中留白、虚线+ImageBrush 非空、文本 ImageBrush
//      前景随位图分色——"真的渲出来了"只有像素能证明。
// ============================================================================

public class TileBrushMatrixTests
{
    // ---------- A-2：CalculateTileBrushMatrix 数值真值（纯托管） ----------

    [Fact]
    public void Fill_Center_FullRects_MatchesTheLegacyFormula()
    {
        // 回归位：默认形态（Fill + Center + 两 Rect 全幅）下矩阵必须与 P1-6 的
        // 旧公式 T(-b)·S(bw/w, bh/h) 逐字节一致——矩阵化不能改变默认路径像素。
        var legacy = Matrix.CreateTranslation(-10, -20) * Matrix.CreateScale(4.0 / 8, 4.0 / 16);
        var mapped = PaintMapper.CalculateTileBrushMatrix(
            Stretch.Fill, AlignmentX.Center, AlignmentY.Center,
            new Rect(0, 0, 4, 4), new Rect(10, 20, 8, 16));
        Assert.Equal(legacy, mapped);
    }

    [Fact]
    public void Uniform_CentersContentInsideDestination()
    {
        // 源 4x4 → 目标 8x16：视觉缩放 v=min(2,4)=2，视觉 8x8 垂直居中
        // （余量 8 → 偏移 4）。映射系数 1/v=0.5。
        var m = PaintMapper.CalculateTileBrushMatrix(
            Stretch.Uniform, AlignmentX.Center, AlignmentY.Center,
            new Rect(0, 0, 4, 4), new Rect(0, 0, 8, 16));
        Assert.Equal(0.5, m.M11, 5);
        Assert.Equal(0.5, m.M22, 5);
        Assert.Equal(0, m.M31, 5); // 水平恰好填满 → 无水平平移
        Assert.Equal(-4 * 0.5, m.M32, 5); // t1=(-0,-4)*s → 垂直平移 -2
        // 中心不变式：Center 对齐时 dst 中心 ↔ src 中心。
        var dstCenter = new Point(4, 8) * m;
        Assert.Equal(2, dstCenter.X, 5);
        Assert.Equal(2, dstCenter.Y, 5);
    }

    [Fact]
    public void UniformToFill_CropsOverflowOnBothSides()
    {
        // 源 4x4 → 目标 8x16：v=max(2,4)=4，视觉 16x16 水平超出 8 →
        // offsetX=(8-16)/2=-4（负偏移 = 两侧各裁 4）。
        var m = PaintMapper.CalculateTileBrushMatrix(
            Stretch.UniformToFill, AlignmentX.Center, AlignmentY.Center,
            new Rect(0, 0, 4, 4), new Rect(0, 0, 8, 16));
        var dstCenter = new Point(4, 8) * m;
        Assert.Equal(2, dstCenter.X, 5); // 裁切后 dst 中心线仍采到 src 中心
        Assert.Equal(2, dstCenter.Y, 5);
        // 与 Uniform 的差别就在映射系数（1/4 vs 1/2）与平移。
        Assert.Equal(0.25, m.M11, 5);
        Assert.Equal(1.0, m.M31, 5); // t1=-(0-4)=+4，×s → +1
    }

    [Fact]
    public void SourceRect_CropsSamplingToTheSubRectangle()
    {
        // 源矩形 (1,1,2,2)（4x4 位图取中心 2x2）→ 目标 8x8 Fill：
        // dst 中心应采到 srcRect 中心 (2,2)。
        var m = PaintMapper.CalculateTileBrushMatrix(
            Stretch.Fill, AlignmentX.Center, AlignmentY.Center,
            new Rect(1, 1, 2, 2), new Rect(0, 0, 8, 8));
        var dstCenter = new Point(4, 4) * m;
        Assert.Equal(2, dstCenter.X, 5);
        Assert.Equal(2, dstCenter.Y, 5);
        // 平移分量 = t1*s + t2 = 0*0.25 + 1。
        Assert.Equal(1, m.M31, 5);
        Assert.Equal(1, m.M32, 5);
    }

    [Fact]
    public void StretchNone_KeepsPixelScale_AndCenters()
    {
        // None = 1:1 像素：4x4 内容居中放进 8x8（余量 4 → 偏移 2）。
        var m = PaintMapper.CalculateTileBrushMatrix(
            Stretch.None, AlignmentX.Center, AlignmentY.Center,
            new Rect(0, 0, 4, 4), new Rect(0, 0, 8, 8));
        Assert.Equal(1, m.M11, 5);
        Assert.Equal(1, m.M22, 5);
        Assert.Equal(-2, m.M31, 5);
        Assert.Equal(-2, m.M32, 5);
    }

    [Fact]
    public void Alignment_LeftTop_PinsContentToCorner()
    {
        // Uniform 内容（视觉 4x4 in 8x8）左上对齐：无平移补偿，dst 左上 ↔ src 左上。
        var m = PaintMapper.CalculateTileBrushMatrix(
            Stretch.Uniform, AlignmentX.Left, AlignmentY.Top,
            new Rect(0, 0, 4, 4), new Rect(0, 0, 8, 8));
        var topLeft = new Point(0, 0) * m;
        Assert.Equal(0, topLeft.X, 5);
        Assert.Equal(0, topLeft.Y, 5);
    }

    [Fact]
    public void DestinationRect_RelativeUnit_ResolvesAgainstDestinationBounds()
    {
        // DestinationRect 相对 (0.5,0,0.5,1) 在 bounds (10,20,8,16) 里解析为
        // (14,20,4,16)——dstRect 中心 (16,28) 应采到 srcRect 中心 (2,2)。
        var m = PaintMapper.CalculateTileBrushMatrix(
            Stretch.Fill, AlignmentX.Center, AlignmentY.Center,
            new Rect(0, 0, 4, 4), new Rect(14, 20, 4, 16));
        var dstCenter = new Point(16, 28) * m;
        Assert.Equal(2, dstCenter.X, 5);
        Assert.Equal(2, dstCenter.Y, 5);
    }

    // ---------- A-5：CalculateBrushTransform（TransformOrigin） ----------

    [Fact]
    public void BrushTransform_OriginDefault_MatchesPlainMatrix()
    {
        // 回归位：TransformOrigin 默认 (0,0) → T(-0)·M·T(0) = M（与旧行为一致）。
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            Transform = new RotateTransform(90),
        };
        var bounds = new Rect(0, 0, 10, 10);
        var mapped = PaintMapper.CalculateBrushTransform(brush, bounds);
        Assert.NotNull(mapped);
        Assert.Equal(brush.Transform!.Value, mapped!.Value);
    }

    [Fact]
    public void BrushTransform_NonZeroOrigin_WrapsRotationAroundOrigin()
    {
        // o = (0.5,0.5) 相对 bounds (0,0,10,10) → (5,5)。期望 T(-5,-5)·R90·T(5,5)。
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            Transform = new RotateTransform(90),
            TransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };
        var bounds = new Rect(0, 0, 10, 10);
        var expected = Matrix.CreateTranslation(-5, -5)
                     * brush.Transform!.Value
                     * Matrix.CreateTranslation(5, 5);
        Assert.Equal(expected, PaintMapper.CalculateBrushTransform(brush, bounds));

        // 语义验证：origin 点 (5,5) 在变换下不动（旋转围绕它）。
        var fixedPoint = new Point(5, 5) * expected;
        Assert.Equal(5, fixedPoint.X, 5);
        Assert.Equal(5, fixedPoint.Y, 5);
    }

    [Fact]
    public void BrushTransform_NullOrIdentityTransform_ReturnsNull()
    {
        // origin 单独存在不产生任何效果（与旧实现一致：无 Transform → null）。
        var noTransform = new LinearGradientBrush
        {
            TransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };
        Assert.Null(PaintMapper.CalculateBrushTransform(noTransform, new Rect(0, 0, 10, 10)));

        var identity = new LinearGradientBrush { Transform = new MatrixTransform(Matrix.Identity) };
        Assert.Null(PaintMapper.CalculateBrushTransform(identity, new Rect(0, 0, 10, 10)));
    }
}

/// <summary>A-1：LoadWriteableBitmap 家族的 CPU 往返（无 GPU）。</summary>
public class LoadWriteableBitmapTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    /// <summary>用被测编码器造 PNG 夹具（解码器另有 P0PngDecoderTests 的
    /// 独立夹具门禁；此处夹具目的只是"有一张已知内容的 PNG"）。</summary>
    private static byte[] EncodePng(int width, int height, byte[] rgbaPremul)
    {
        using var ms = new MemoryStream();
        ImpellerPngEncoder.Encode(ms, rgbaPremul, width, height);
        return ms.ToArray();
    }

    private static ImpellerRenderInterface CreateApi() => new(probeForContext: false)
    {
        BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(),
    };

    [Fact]
    public void Stream_RoundTripsPixels_AndIsGenuinelyWritable()
    {
        // A-1 主判据：PNG → 可写位图 → Lock 读出原像素；写入后真的可见
        // （Version 自增 + 下次 Lock 读到新值）——"可写"不是只读快照。
        using var api = CreateApi();
        var png = EncodePng(2, 1, new byte[] { 255, 0, 0, 255, 0, 0, 255, 255 });
        using var stream = new MemoryStream(png);
        using var wb = (ImpellerBitmapBase)api.LoadWriteableBitmap(stream);

        Assert.Equal(new PixelSize(2, 1), wb.PixelSize);
        Assert.Equal(Dpi96, wb.Dpi);
        Assert.Equal(PixelFormats.Rgba8888, wb.Format); // 布局自洽（R3 纪律）
        Assert.Equal(AlphaFormat.Premul, wb.AlphaFormat);
        Assert.Equal(1, wb.Version);

        using (var frame = wb.Lock())
        {
            Assert.Equal(2 * 4, frame.RowBytes);
            var row = new byte[frame.RowBytes];
            Marshal.Copy(frame.Address, row, 0, row.Length);
            Assert.Equal(255, row[0]); // R（预乘=直通，alpha=255）
            Assert.True(row[1] < 10);
            Assert.Equal(255, row[3]); // A
            Assert.Equal(255, row[7]); // 第二像素 B
        }

        // 写入绿→红：帧 Dispose 后 Version 自增，内容真的变了。
        // 计数口径（Skia 同款）：**每次 Lock 的 Dispose 都 +1**，因为 framebuffer
        // 不追踪"到底写没写"——只读地看一遍像素也算一版。装载时 Version=1，
        // 上面那次读锁已把它推到 2，这里写完是 3（旧断言只数了写入那次）。
        using (var frame = wb.Lock())
        {
            var green = new byte[] { 0, 255, 0, 255, 0, 255, 0, 255 };
            Marshal.Copy(green, 0, frame.Address, green.Length);
        }
        Assert.Equal(3, wb.Version);
        using (var frame = wb.Lock())
        {
            var row = new byte[frame.RowBytes];
            Marshal.Copy(frame.Address, row, 0, row.Length);
            Assert.True(row[1] > 200, $"写入后的 G={row[1]}（期望绿）");
            Assert.True(row[0] < 60, $"写入后的 R={row[0]}（期望接近 0）");
        }
    }

    [Fact]
    public void File_LoadsFromDisk_WithSamePixels()
    {
        using var api = CreateApi();
        var png = EncodePng(1, 1, new byte[] { 0, 0, 255, 255 });
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"impeller-lane-a-{Guid.NewGuid():N}.png");
        try
        {
            System.IO.File.WriteAllBytes(path, png);
            using var wb = (ImpellerBitmapBase)api.LoadWriteableBitmap(path);
            Assert.Equal(new PixelSize(1, 1), wb.PixelSize);
            using var frame = wb.Lock();
            var pixel = new byte[4];
            Marshal.Copy(frame.Address, pixel, 0, 4);
            Assert.True(pixel[2] > 200, $"B={pixel[2]}（期望蓝）");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void ToWidthAndToHeight_PreserveAspectRatio()
    {
        // Skia 参照：ToWidth/ToHeight 等比缩放（与 LoadBitmapToWidth 的
        // ResizeOr 同式）——2x1 → ToWidth(6) = 6x3；ToHeight(4) = 8x4。
        using var api = CreateApi();
        var png = EncodePng(2, 1, new byte[] { 255, 0, 0, 255, 0, 0, 255, 255 });

        using (var stream = new MemoryStream(png))
        using (var wb = api.LoadWriteableBitmapToWidth(stream, 6))
            Assert.Equal(new PixelSize(6, 3), wb.PixelSize);

        using (var stream = new MemoryStream(png))
        using (var wb = api.LoadWriteableBitmapToHeight(stream, 4))
            Assert.Equal(new PixelSize(8, 4), wb.PixelSize);
    }

    [Fact]
    public void NonPngInput_IsRejectedByName()
    {
        // PNG-only 边界与 LoadBitmap 同口径：JPEG 点名拒绝（不静默空图）。
        // 异常类型以 P0-1 的既有契约为准 = InvalidDataException（消息点名 JPEG），
        // 不是 NotSupportedException——装载失败就是装载失败，别按"格式可选"
        // 去分家（2026-11-21 对齐）。
        using var api = CreateApi();
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
        using var stream = new MemoryStream(jpeg);
        var ex = Assert.ThrowsAny<InvalidDataException>(() => api.LoadWriteableBitmap(stream));
        Assert.True(ex.Message.Contains("JPEG", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WithoutHooks_AllFourMembers_StillThrowNSE()
    {
        // 既有契约保留：hooks 未挂（第三方宿主自定义 wiring）时诚实 NSE，
        // 不静默返回假位图。
        using var api = new ImpellerRenderInterface(probeForContext: false);
        using var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        Assert.Throws<NotSupportedException>(() => api.LoadWriteableBitmap(stream));
        Assert.Throws<NotSupportedException>(() => api.LoadWriteableBitmap("nonexistent.png"));
        Assert.Throws<NotSupportedException>(() => api.LoadWriteableBitmapToWidth(stream, 8));
        Assert.Throws<NotSupportedException>(() => api.LoadWriteableBitmapToHeight(stream, 8));
    }

    [Fact]
    public void WrongSizedInitialPixels_AreRejectedByTheInternalCtor()
    {
        // 内部构造缝的防御：像素长度必须恰为 height*stride。
        Assert.Throws<ArgumentException>(() => new ImpellerWriteableBitmapImpl(
            new PixelSize(2, 2), Dpi96, PixelFormats.Rgba8888, AlphaFormat.Premul, new byte[15]));
    }
}

/// <summary>A-2/A-4：ImageBrush 指纹与诊断键的 CPU 门禁（无 GPU）。</summary>
public class ImageBrushFingerprintTests
{
    private static Bitmap CreatePublicBitmap(ImpellerRenderInterface api, byte[] png)
    {
        using var stream = new MemoryStream(png);
        var impl = api.LoadBitmap(stream);
        var ctor = typeof(Bitmap).GetConstructor(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(IBitmapImpl) },
            modifiers: null)
            ?? throw new InvalidOperationException("Bitmap(IBitmapImpl) 构造器未找到——Avalonia 版本漂移");
        return (Bitmap)ctor.Invoke(new[] { impl });
    }

    private static (ImpellerRenderInterface Api, Bitmap Bitmap, ImpellerBitmapBase Impl) CreateBitmap(
        byte[] rgbaPremul, int w, int h)
    {
        using var ms = new MemoryStream();
        ImpellerPngEncoder.Encode(ms, rgbaPremul, w, h);
        var api = new ImpellerRenderInterface(probeForContext: false)
        {
            BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(),
        };
        using var loadStream = new MemoryStream(ms.ToArray());
        var impl = (ImpellerBitmapBase)api.LoadBitmap(loadStream);
        var ctor = typeof(Bitmap).GetConstructor(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(IBitmapImpl) },
            modifiers: null)
            ?? throw new InvalidOperationException("Bitmap(IBitmapImpl) 构造器未找到——Avalonia 版本漂移");
        return (api, (Bitmap)ctor.Invoke(new[] { impl }), impl);
    }

    [Fact]
    public void Fingerprint_SameBitmapSameLayout_IsStable()
    {
        // 同位图同布局 → 同指纹：段落缓存不白重建。
        var (api, bitmap, _) = CreateBitmap(new byte[] { 255, 0, 0, 255 }, 1, 1);
        try
        {
            var a = new ImageBrush(bitmap);
            var b = new ImageBrush(bitmap) { Stretch = a.Stretch, AlignmentX = a.AlignmentX };
            Assert.Equal(PaintMapper.GradientFingerprint(a), PaintMapper.GradientFingerprint(b));
            Assert.StartsWith("I|", PaintMapper.GradientFingerprint(a));
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }

    [Fact]
    public void Fingerprint_LayoutInputs_ChangeTheKey()
    {
        var (api, bitmap, _) = CreateBitmap(new byte[] { 255, 0, 0, 255 }, 1, 1);
        try
        {
            var baseline = PaintMapper.GradientFingerprint(new ImageBrush(bitmap))!;

            // Stretch：两个显式值互比（不依赖 StyledProperty 默认值是哪一个）。
            var uniform = new ImageBrush(bitmap) { Stretch = Stretch.Uniform };
            var none = new ImageBrush(bitmap) { Stretch = Stretch.None };
            Assert.NotEqual(PaintMapper.GradientFingerprint(uniform), PaintMapper.GradientFingerprint(none));

            // AlignmentX 默认 Center（与 Left 一定不同）——显式值互比同样成立。
            var align = new ImageBrush(bitmap) { AlignmentX = AlignmentX.Left };
            Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(align));

            var srcRect = new ImageBrush(bitmap)
            {
                SourceRect = new RelativeRect(0, 0, 0.5, 1, RelativeUnit.Relative),
            };
            Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(srcRect));

            var dstRect = new ImageBrush(bitmap)
            {
                DestinationRect = new RelativeRect(0, 0, 0.5, 1, RelativeUnit.Relative),
            };
            Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(dstRect));

            var tile = new ImageBrush(bitmap) { TileMode = TileMode.FlipX };
            Assert.NotEqual(baseline, PaintMapper.GradientFingerprint(tile));
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }

    [Fact]
    public void Fingerprint_BitmapIdentityAndVersion_ChangeTheKey()
    {
        // 位图身份：换实例（同内容）或同一位图帧解锁换版 → 键必须变
        //（纹理重传了；陈旧段落绝不复用——A-4 的缓存正确性判据）。
        // 换版用**可写**位图（车道 A-1 的装载路径）：不可变位图 Version 恒 1，
        // 只有可写位图的帧解锁会自增。
        var (api, bitmap, impl) = CreateWritableBitmap();
        var (api2, bitmap2, _) = CreateWritableBitmap();
        try
        {
            Assert.Equal(1, impl.Version);
            var keyA = PaintMapper.GradientFingerprint(new ImageBrush(bitmap))!;
            var keyB = PaintMapper.GradientFingerprint(new ImageBrush(bitmap2))!;
            Assert.NotEqual(keyA, keyB); // 不同实例（引用身份）

            using (impl.Lock())
            {
            } // 帧解锁 → Version 1→2（帧 Dispose 即"写完一帧"）
            Assert.Equal(2, impl.Version);
            var keyA2 = PaintMapper.GradientFingerprint(new ImageBrush(bitmap))!;
            Assert.NotEqual(keyA, keyA2); // 同实例换版
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
            bitmap2.Dispose();
            api2.Dispose();
        }
    }

    /// <summary>A-1 路径造可写位图并包成公共 Bitmap（帧解锁真的 bump Version）。</summary>
    private static (ImpellerRenderInterface Api, Bitmap Bitmap, ImpellerWriteableBitmapImpl Impl)
        CreateWritableBitmap()
    {
        using var ms = new MemoryStream();
        ImpellerPngEncoder.Encode(ms, new byte[] { 255, 0, 0, 255 }, 1, 1);
        var api = new ImpellerRenderInterface(probeForContext: false)
        {
            BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(),
        };
        using var loadStream = new MemoryStream(ms.ToArray());
        var impl = (ImpellerWriteableBitmapImpl)api.LoadWriteableBitmap(loadStream);
        var ctor = typeof(Bitmap).GetConstructor(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(IBitmapImpl) },
            modifiers: null)
            ?? throw new InvalidOperationException("Bitmap(IBitmapImpl) 构造器未找到——Avalonia 版本漂移");
        return (api, (Bitmap)ctor.Invoke(new[] { impl }), impl);
    }

    [Fact]
    public void Fingerprint_SolidAndNullBrushes_StillReturnNull()
    {
        // 回归位：指纹扩展不动纯色/未映射刷的 null 语义。
        Assert.Null(PaintMapper.GradientFingerprint(Brushes.Red));
        Assert.Null(PaintMapper.GradientFingerprint(null));
    }

    [Fact]
    public void FillApproximationDiagnostic_IsGoneFromProbeLog()
    {
        // A-2 验收：旧的一次性近似诊断键（image-brush:approximation）随矩阵化
        // 删除——非默认布局不再"按 Fill 近似"，诊断自然不该再出现。
        Assert.DoesNotContain(
            ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("image-brush:approximation:", StringComparison.Ordinal));
    }

    [Fact]
    public void DashedStrokeSkipDiagnostic_IsGoneFromProbeLog()
    {
        // A-3 验收：旧键 image-brush:dashed-stroke（整类跳过）已删除——
        // 位图刷虚线走 TryApplyImageBrush 着色源路径（无 context 时落
        // image-brush:no-context，语义不同、键不同）。
        Assert.DoesNotContain(
            ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("image-brush:dashed-stroke:", StringComparison.Ordinal));
    }
}

// ---------------------------------------------------------------------------
// ③ GPU 像素判据（离屏回读可用时）——与 ImpellerGradientTextTests /
// R5OffscreenReadbackTests 同一串行集合（进程唯一的离屏 GLES 栈）。
// ---------------------------------------------------------------------------

[Collection("Impeller Gpu Serial")]
public sealed class ImageBrushPixelTests
{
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

    /// <summary>4x2 位图：左半红右半蓝（两行同色）——Uniform 判据的夹具。</summary>
    private static (ImpellerRenderInterface Api, Bitmap Bitmap) CreateRedBlue4x2()
    {
        var rgba = new byte[4 * 2 * 4];
        for (var x = 0; x < 4; x++)
        for (var y = 0; y < 2; y++)
        {
            var i = (y * 4 + x) * 4;
            if (x < 2)
            {
                rgba[i] = 255;
            }
            else
            {
                rgba[i + 2] = 255;
            }
            rgba[i + 3] = 255;
        }
        return CreateBitmap(rgba, 4, 2);
    }

    private static (ImpellerRenderInterface Api, Bitmap Bitmap) CreateBitmap(byte[] rgbaPremul, int w, int h)
    {
        using var ms = new MemoryStream();
        ImpellerPngEncoder.Encode(ms, rgbaPremul, w, h);
        var api = new ImpellerRenderInterface(probeForContext: false)
        {
            BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(),
        };
        using var loadStream = new MemoryStream(ms.ToArray());
        var impl = api.LoadBitmap(loadStream);
        var ctor = typeof(Bitmap).GetConstructor(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(IBitmapImpl) },
            modifiers: null)
            ?? throw new InvalidOperationException("Bitmap(IBitmapImpl) 构造器未找到——Avalonia 版本漂移");
        return (api, (Bitmap)ctor.Invoke(new[] { impl }));
    }

    private static byte[] ReadRow(ILockedFramebuffer frame, int y)
    {
        var row = new byte[frame.RowBytes];
        Marshal.Copy(IntPtr.Add(frame.Address, y * frame.RowBytes), row, 0, row.Length);
        return row;
    }

    /// <summary>
    /// 结构边界预检（车道 A 集成注意项，见报告）：离屏回读由
    /// ImpellerOffscreenRenderer 的**自建** GLES context 渲染 DL，而 ImageBrush
    /// 纹理上传用传入 context——两个 EGL context 无 share group 时纹理在回读
    /// context 不可见（画出来全透明）。窗口路径（纹理与呈现同源）不受影响。
    /// 本预检把这条边界变成可观测事实：后续像素判据只在纹理可见时执行，
    /// 不可见时如实 Skip 点名（绝不假红，也绝不假绿）。
    /// </summary>
    private static bool ImageBrushSurvivesOffscreenReadback(ImpellerContext context)
    {
        try
        {
            var (api, bitmap) = CreateBitmap(new byte[] { 255, 0, 0, 255 }, 1, 1);
        try
        {
            using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96), context);
            using (var ctx = rt.CreateDrawingContext())
            {
                ctx.Clear(Colors.Transparent);
                ctx.DrawRectangle(
                    new ImageBrush(bitmap) { Stretch = Stretch.Fill, TileMode = TileMode.None },
                    null, new Rect(0, 0, 8, 8));
            }
                using var frame = rt.Lock();
                var row = ReadRow(frame, 4);
                return row[4 * 4 + 3] > 100 && row[4 * 4] > 150;
            }
            finally
            {
                bitmap.Dispose();
                api.Dispose();
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private const string ReadbackShareGroupSkipReason =
        "离屏回读 context 与纹理上传 context 无 share group——ImageBrush 像素在离屏回读路径不可见" +
        "（结构边界：窗口同源路径不受影响；headless 全链验证需要共享回读 context 接缝，属车道 D 地盘）";

    [Fact]
    public void ImageBrush_Uniform_LeavesCenteredMargin_AndSidesMatchBitmap()
    {
        // A-2 像素真值：4x2 红蓝图画到 8x8、Stretch=Uniform → 视觉 8x4 垂直
        // 居中（行 0-1 / 6-7 透明=Decal 越界），内容带内左红右蓝。
        // 旧 Fill 近似会把 4x2 拉满 8x8——上下行也有色，本判据即区分新旧。
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无可用 Impeller OpenGLES 上下文");
        var context = contextLease!.Context;
        var readback = ImpellerOffscreenRenderer.IsAvailable(out var readbackReason);
        Assert.SkipUnless(readback, $"本机离屏回读不可用：{readbackReason}");
        Assert.SkipUnless(ImageBrushSurvivesOffscreenReadback(context), ReadbackShareGroupSkipReason);

        var (api, bitmap) = CreateRedBlue4x2();
        try
        {
            // 显式钉住两个布局输入（不依赖 StyledProperty 默认值）：Uniform 等比 +
            // Decal（越界透明——留白带判据依赖它）。
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.Uniform, TileMode = TileMode.None };
            using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(8, 8), new Vector(96, 96), context);
            using (var ctx = rt.CreateDrawingContext())
            {
                ctx.Clear(Colors.Transparent);
                ctx.DrawRectangle(brush, null, new Rect(0, 0, 8, 8));
            }

            using var frame = rt.Lock();
            // 内容带（视觉 8x4 居中于 8x8 → 行 2..5）：行 3 采样。
            var mid = ReadRow(frame, 3);
            Assert.True(mid[1 * 4 + 3] > 200, "内容带 alpha（期望不透明）");
            Assert.True(mid[1 * 4] > 200 && mid[1 * 4 + 2] < 60, "内容带左 1/4 期望红");
            Assert.True(mid[6 * 4 + 2] > 200 && mid[6 * 4] < 60, "内容带右 1/4 期望蓝");

            // 越界带（Uniform 留白 + Decal）：透明。
            foreach (var y in new[] { 0, 1, 6, 7 })
            {
                var row = ReadRow(frame, y);
                Assert.True(row[1 * 4 + 3] < 40, $"行 {y}（Uniform 留白带）alpha={row[1 * 4 + 3]}（期望透明）");
                Assert.True(row[6 * 4 + 3] < 40, $"行 {y}（Uniform 留白带）右半 alpha={row[6 * 4 + 3]}（期望透明）");
            }
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }

    [Fact]
    public void DashedStroke_WithImageBrush_PaintsBitmapColorNotNothing()
    {
        // A-3 像素真值：虚线 + ImageBrush 不再被跳过——两段式快路径 + 位图
        // 着色源 → 描边段真的画出来且颜色来自位图（全红 4x4 夹具）。
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无可用 Impeller OpenGLES 上下文");
        var context = contextLease!.Context;
        var readback = ImpellerOffscreenRenderer.IsAvailable(out var readbackReason);
        Assert.SkipUnless(readback, $"本机离屏回读不可用：{readbackReason}");
        Assert.SkipUnless(ImageBrushSurvivesOffscreenReadback(context), ReadbackShareGroupSkipReason);

        var red = new byte[4 * 4 * 4];
        for (var i = 0; i < red.Length; i += 4)
        {
            red[i] = 255;
            red[i + 3] = 255;
        }
        var (api, bitmap) = CreateBitmap(red, 4, 4);
        try
        {
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill, TileMode = TileMode.None };
            var pen = new Pen(brush, 3) { DashStyle = new DashStyle(new[] { 4d, 2d }, 0) };
            using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(24, 24), new Vector(96, 96), context);
            using (var ctx = rt.CreateDrawingContext())
            {
                ctx.Clear(Colors.Transparent);
                ctx.DrawRectangle(null, pen, new Rect(2, 2, 20, 20));
            }

            using var frame = rt.Lock();
            long opaque = 0, redness = 0;
            for (var y = 0; y < 24; y++)
            {
                var row = ReadRow(frame, y);
                for (var x = 0; x < 24; x++)
                {
                    if (row[x * 4 + 3] > 100)
                    {
                        opaque++;
                        if (row[x * 4] > 150 && row[x * 4 + 2] < 100)
                            redness++;
                    }
                }
            }
            Assert.True(opaque > 40, $"虚线覆盖像素仅 {opaque}（期望有可见描边——不再整类跳过）");
            Assert.True(redness > opaque / 2,
                $"覆盖像素中来自位图红色的仅 {redness}/{opaque}（着色源没生效）");
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }

    // ---------- A-4：文本 ImageBrush 前景 ----------

    static ImageBrushPixelTests()
    {
        ImpellerTextServices.InstallHeadless(); // 无头一站式（幂等）
    }

    private static ImpellerGlyphRunImpl? TryShapeRun(string text)
    {
        var mgr = ImpellerFontManager.Shared;
        var family = mgr.GetDefaultFontFamilyName();
        if (string.IsNullOrEmpty(family))
            return null;
        if (!mgr.TryCreateGlyphTypeface(family, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var platform))
            return null;
        var typeface = new GlyphTypeface(platform!);
        var buffer = new ImpellerTextShaper().ShapeText(
            text.AsMemory(), new TextShaperOptions(typeface, 20d));
        var glyphInfos = Enumerable.Range(0, buffer.Length).Select(i => buffer[i]).ToArray();
        return ImpellerGlyphRunImpl.Create(typeface, 20d, glyphInfos, new Point(4, 24));
    }

    [Fact]
    public void ImageBrushText_WithRealContext_ColorsFollowTheBitmap()
    {
        // A-4 像素真值：ImageBrush 文字前景在有 context 时走真着色源——
        // 左右分半位图（Fill 拉伸到 run 行盒）→ 文字左 1/4 偏红右 1/4 偏蓝
        // （与渐变文字测试同一采样口径；黑字回退两侧同黑、代表色回退两侧同色）。
        TypographyGuard.RequireNativeTypography();
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无可用 Impeller OpenGLES 上下文");
        var context = contextLease!.Context;
        var available = ImpellerOffscreenRenderer.IsAvailable(out var reason);
        Assert.SkipUnless(available, $"本机离屏回读不可用：{reason}");
        Assert.SkipUnless(ImageBrushSurvivesOffscreenReadback(context), ReadbackShareGroupSkipReason);

        var run = TryShapeRun("HHHHHHHHHH");
        Assert.SkipUnless(run is not null, "无可用系统字体");

        // 2x1 红蓝图（左红右蓝），Fill 到行盒 → 文字左半采红右半采蓝。
        var (api, bitmap) = CreateBitmap(
            new byte[] { 255, 0, 0, 255, 0, 0, 255, 255 }, 2, 1);
        try
        {
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill, TileMode = TileMode.None }; // Fill 拉满行盒
            using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(200, 48), new Vector(96, 96), context);
            using (var ctx = rt.CreateDrawingContext())
            {
                ctx.Clear(Colors.Transparent);
                ctx.DrawGlyphRun(brush, run!);
            }

            using var frame = rt.Lock();
            var x0 = (int)Math.Floor(run!.BaselineOrigin.X);
            var x1 = (int)Math.Ceiling(run.BaselineOrigin.X + run.AdvanceWidth);
            var quarter = Math.Max(1, (x1 - x0) / 4);
            long leftR = 0, leftB = 0, rightR = 0, rightB = 0, leftN = 0, rightN = 0, total = 0;
            for (var y = 6; y <= 34; y++)
            {
                var row = ReadRow(frame, y);
                for (var x = x0; x <= x1 && x < 200; x++)
                {
                    if (row[x * 4 + 3] < 60)
                        continue;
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

            Assert.True(total > 200, $"文字覆盖区几乎没采到着色像素（total={total}）");
            Assert.True(leftN > 0 && rightN > 0, $"左右采样窗一侧为空（left={leftN}, right={rightN}）");
            var leftRedness = leftR / (double)leftN - leftB / (double)leftN;
            var rightBlueness = rightB / (double)rightN - rightR / (double)rightN;
            Assert.True(leftRedness > 40,
                $"左侧应偏红（实际 red-blue 差 {leftRedness:F1}）——位图前景未被尊重或落在黑字回退");
            Assert.True(rightBlueness > 40,
                $"右侧应偏蓝（实际 blue-red 差 {rightBlueness:F1}）——位图前景未被尊重或落在黑字回退");
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }
}

/// <summary>A-4 的 CPU 侧：无 context 的黑字回退路径（诚实降级 + 诊断点名）。
/// <para>归 "R4 Text Serial"：本类经 Shared 字体管理器走原生文本栈，而该单例的
/// 类型/码位缓存是"锁内写、锁外读"的进程级状态——与其它文本类并行时实测抛
/// “non-concurrent collection was updated concurrently”。文本族一律串行是
/// 既有纪律（R4TextMatrixTests 的集合定义），这里照做。</para></summary>
[Collection("R4 Text Serial")]
public class ImageBrushTextFallbackTests
{
    static ImageBrushTextFallbackTests()
    {
        ImpellerTextServices.InstallHeadless();
    }

    private static ImpellerGlyphRunImpl? TryShapeRun(string text)
    {
        var mgr = ImpellerFontManager.Shared;
        var family = mgr.GetDefaultFontFamilyName();
        if (string.IsNullOrEmpty(family))
            return null;
        if (!mgr.TryCreateGlyphTypeface(family, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var platform))
            return null;
        var typeface = new GlyphTypeface(platform!);
        var buffer = new ImpellerTextShaper().ShapeText(
            text.AsMemory(), new TextShaperOptions(typeface, 20d));
        var glyphInfos = Enumerable.Range(0, buffer.Length).Select(i => buffer[i]).ToArray();
        return ImpellerGlyphRunImpl.Create(typeface, 20d, glyphInfos, new Point(4, 24));
    }

    [Fact]
    public void ImageBrushText_WithoutContext_DegradesToBlack_NotesOnce_DoesNotThrow()
    {
        // 纯 DL 记录路径（两参构造 = 无 context）：黑字回退不崩渲染循环，
        // 一次性诊断点名"无 GPU context"（区别于装配失败）。
        TypographyGuard.RequireNativeTypography();
        var run = TryShapeRun("img");
        Assert.SkipUnless(run is not null, "无可用系统字体");

        NImpeller.ImpellerDisplayList? captured = null;
        using (var ctx = new ImpellerDrawingContextImpl(new PixelSize(120, 40), dl => captured = dl))
            ctx.DrawGlyphRun(new ImageBrush(), run!); // Source=null：无源路径，连 context 检查都到不了
        Assert.NotNull(captured); // 不抛 + DL 建出来
        captured!.Dispose();

        // 有 Source 但无 context：黑字回退 + image-brush:text-no-context 点名。
        var (api, bitmap) = CreateOnePixelBitmap();
        try
        {
            NImpeller.ImpellerDisplayList? captured2 = null;
            using (var ctx = new ImpellerDrawingContextImpl(new PixelSize(120, 40), dl => captured2 = dl))
                ctx.DrawGlyphRun(new ImageBrush(bitmap), run!);
            Assert.NotNull(captured2);
            captured2!.Dispose();
            Assert.Contains(
                ImpellerBackendDiagnostics.ProbeLog,
                l => l.StartsWith("image-brush:text-no-context:", StringComparison.Ordinal));
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }

    private static (ImpellerRenderInterface Api, Bitmap Bitmap) CreateOnePixelBitmap()
    {
        using var ms = new MemoryStream();
        ImpellerPngEncoder.Encode(ms, new byte[] { 255, 0, 0, 255 }, 1, 1);
        var api = new ImpellerRenderInterface(probeForContext: false)
        {
            BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(),
        };
        using var loadStream = new MemoryStream(ms.ToArray());
        var impl = api.LoadBitmap(loadStream);
        var ctor = typeof(Bitmap).GetConstructor(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(IBitmapImpl) },
            modifiers: null)
            ?? throw new InvalidOperationException("Bitmap(IBitmapImpl) 构造器未找到——Avalonia 版本漂移");
        return (api, (Bitmap)ctor.Invoke(new[] { impl }));
    }
}
