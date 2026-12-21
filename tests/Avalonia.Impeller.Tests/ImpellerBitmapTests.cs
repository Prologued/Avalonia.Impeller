using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using AlphaFormat = Avalonia.Platform.AlphaFormat;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// 位图实现测试（Lane I2）。真值边界：Impeller C API **没有 GPU 回读**，
/// 所以「纹理内容正确」无法直接断言——能力可用（能建 GL 上下文）时以
/// 「上传成功 + GetOpenGLHandle 非零」为证据链；能力不可用时 Assert.Skip
/// （学 Canvas3D 的能力探测跳过写法），绝不假装通过。
/// </summary>
// L806：本类取用进程级共享 GLES 上下文（TestGlContextFactory），必须与其它 GL
// 消费者落在同一互斥域（DisableParallelization 集合）。
[Collection("Impeller Gpu Serial")]
public class ImpellerBitmapTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    private static TestGlContextLease? TryAcquireContext()
    {
        try
        {
            // null loader = 让 Impeller 用平台默认（impeller.h：无 proc 回调时由
            // 库自行解析）。两个重载（string 名 / 原始指针）都收 null，显式定型消歧。
            return TestGlContextFactory.TryAcquire();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---------- 不可变位图：宿主侧（无需 GPU） ----------

    [Fact]
    public void Immutable_WrongPixelLength_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ImpellerBitmapImpl(new PixelSize(2, 2), Dpi96, new byte[15]));
    }

    [Fact]
    public void Immutable_BasicProperties()
    {
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(2, 2), Dpi96, new byte[16]);
        Assert.Equal(1, bitmap.Version);
        Assert.Equal(PixelFormats.Rgba8888, bitmap.Format);
        Assert.Equal(AlphaFormat.Premul, bitmap.AlphaFormat);
        Assert.Equal(new PixelSize(2, 2), bitmap.PixelSize);
        Assert.Equal(Dpi96, bitmap.Dpi);
    }

    [Fact]
    public void Immutable_Lock_ReadsBackSamePixels()
    {
        var pixels = new byte[]
        {
            1, 2, 3, 4,
            5, 6, 7, 8,
            9, 10, 11, 12,
            13, 14, 15, 16,
        };
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(2, 2), Dpi96, pixels);
        using (var frame = bitmap.Lock())
        {
            Assert.Equal(2 * 4, frame.RowBytes);
            Assert.Equal(PixelFormats.Rgba8888, frame.Format);
            Assert.Equal(AlphaFormat.Premul, frame.AlphaFormat);
            var read = new byte[16];
            Marshal.Copy(frame.Address, read, 0, 16);
            Assert.Equal(pixels, read);
        }

        // 不可变位图帧解锁不产生副作用（版本恒 1）。
        Assert.Equal(1, bitmap.Version);
    }

    [Fact]
    public void Immutable_FromPointer_RespectsStrideAndFormat()
    {
        // 2x2 Bgra8888，stride 12（每行 8 像素字节 + 4 字节垫）。
        var src = new byte[]
        {
            10, 20, 30, 40, 1, 2, 3, 4, 0xEE, 0xEE, 0xEE, 0xEE, // row0 + 垫
            50, 60, 70, 80, 5, 6, 7, 8, 0xEE, 0xEE, 0xEE, 0xEE, // row1 + 垫
        };
        var handle = GCHandle.Alloc(src, GCHandleType.Pinned);
        try
        {
            using var bitmap = new ImpellerBitmapImpl(new PixelSize(2, 2), Dpi96, handle.AddrOfPinnedObject(), 12, PixelFormats.Bgra8888, AlphaFormat.Premul);
            using var frame = bitmap.Lock();
            var read = new byte[16];
            Marshal.Copy(frame.Address, read, 0, 16);
            Assert.Equal(new byte[] { 30, 20, 10, 40, 3, 2, 1, 4, 70, 60, 50, 80, 7, 6, 5, 8 }, read);
        }
        finally
        {
            handle.Free();
        }
    }

    [Fact]
    public void Immutable_UnsupportedFormat_Throws()
    {
        Assert.Throws<NotSupportedException>(() =>
            new ImpellerBitmapImpl(new PixelSize(1, 1), Dpi96, IntPtr.Zero, 4, PixelFormats.Gray8, AlphaFormat.Premul));
    }

    [Fact]
    public void Save_WritesPng_AndRejectsJpegOptions()
    {
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(1, 1), Dpi96, new byte[] { 255, 0, 0, 255 });
        using var output = new MemoryStream();
        bitmap.Save(output, options: null);
        Assert.True(output.Length > 8);
        Assert.Equal(0x89, output.GetBuffer()[0]); // PNG 签名头
        Assert.Equal(0x50, output.GetBuffer()[1]);

        Assert.Throws<NotSupportedException>(() => bitmap.Save(new MemoryStream(), new JpegBitmapEncoderOptions()));
    }

    // ---------- 可写位图：宿主侧（无需 GPU） ----------

    [Fact]
    public void Writeable_LockWriteFlush_BumpsVersion_AndRoundTrips()
    {
        using var bitmap = new ImpellerWriteableBitmapImpl(new PixelSize(2, 1), Dpi96, PixelFormats.Bgra8888, AlphaFormat.Premul);
        Assert.Equal(1, bitmap.Version);

        var frame = bitmap.Lock();
        Assert.Equal(2 * 4, frame.RowBytes);
        Assert.Equal(PixelFormats.Bgra8888, frame.Format);
        Assert.Equal(AlphaFormat.Premul, frame.AlphaFormat);
        var write = new byte[] { 10, 20, 30, 255, 40, 50, 60, 255 };
        Marshal.Copy(write, 0, frame.Address, write.Length);
        frame.Dispose();

        Assert.Equal(2, bitmap.Version); // Skia 语义：帧解锁自增。

        using (var readFrame = bitmap.Lock())
        {
            var read = new byte[8];
            Marshal.Copy(readFrame.Address, read, 0, 8);
            Assert.Equal(write, read);
        }
    }

    [Fact]
    public void Writeable_InitialBuffer_IsZeroed()
    {
        using var bitmap = new ImpellerWriteableBitmapImpl(new PixelSize(3, 2), Dpi96, PixelFormats.Rgba8888, AlphaFormat.Premul);
        using var frame = bitmap.Lock();
        var read = new byte[3 * 2 * 4];
        Marshal.Copy(frame.Address, read, 0, read.Length);
        Assert.All(read, b => Assert.Equal(0, b));
        frame.Dispose();
    }

    [Fact]
    public void Writeable_UnsupportedFormat_Throws()
    {
        Assert.Throws<NotSupportedException>(() =>
            new ImpellerWriteableBitmapImpl(new PixelSize(1, 1), Dpi96, PixelFormats.Gray16, AlphaFormat.Premul));
    }

    // ---------- 能力门控：纹理上传（需要真实 Impeller 上下文） ----------

    [Fact]
    public void Immutable_UploadsToTexture_WithNonZeroGlHandle()
    {
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文（headless/无 EGL）——纹理上传路径不可验证");
        var context = contextLease!.Context;
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(2, 2), Dpi96, new byte[16]);
        var texture = bitmap.GetTexture(context);
        Assert.NotNull(texture);
        var handle = texture.GetOpenGLHandle();
        Assert.SkipWhen(handle == 0, "纹理已创建但 OpenGL 句柄惰性创建失败（线程上无可用 GL 上下文）——impeller.h 声明的合法状态");
        Assert.NotEqual(0ul, handle);
    }

    [Fact]
    public void Writeable_ModifyFlush_ReuploadsTexture()
    {
        using var contextLease = TryAcquireContext();
        Assert.SkipUnless(contextLease is not null, "本机无法创建 Impeller OpenGLES 上下文（headless/无 EGL）——纹理重传路径不可验证");
        var context = contextLease!.Context;
        using var bitmap = new ImpellerWriteableBitmapImpl(new PixelSize(2, 2), Dpi96, PixelFormats.Bgra8888, AlphaFormat.Premul);

        var first = bitmap.GetTexture(context);
        Assert.NotNull(first);

        // 写一帧 → 版本自增 → 再取纹理（内部应重传，而非复用旧纹理）。
        var frame = bitmap.Lock();
        var write = new byte[] { 255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255 };
        Marshal.Copy(write, 0, frame.Address, write.Length);
        frame.Dispose();

        var second = bitmap.GetTexture(context);
        Assert.NotNull(second);
        Assert.Equal(2, bitmap.Version);

        // 真值边界：GPU 回读不可用（impeller.h 无此 C API），「新内容真的在纹理里」
        // 无法直接断言；此处只证重传路径不抛、纹理对象可用。
    }
}
