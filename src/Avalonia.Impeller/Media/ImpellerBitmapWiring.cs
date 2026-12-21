using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Media;

/// <summary>
/// I2 位图能力的默认挂接（填充 I1 的 <see cref="ImpellerBitmapHooks"/> 缝隙；
/// 挂接点在 ImpellerRenderInterface.BitmapHooks，由 I4/App 组合时执行
/// <c>renderInterface.BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(context)</c>，
/// 或 I1 在构造器里直接调用本工厂——勿改他人文件）。
///
/// P0-1（2026-11-18）：Stream/File 装载钩子已接上自带的
/// <see cref="ImpellerPngDecoder"/>（Avalonia.Impeller 不引 SkiaSharp/
/// System.Drawing，Avalonia.Base 也没有解码器——解码器此前整体缺席，
/// 所有 <c>new Bitmap(stream)</c> 都抛 NSE）。支持面见解码器的类注释：
/// 8/16 位灰度/RGB/灰度+alpha/RGBA、1/2/4/8 位调色板、非隔行、5 种行过滤器；
/// 解码后转预乘 RGBA8888 交给纹理缓存。JPEG/BMP/GIF/WebP 与 Adam7 隔行
/// **显式拒绝**（点名格式），不静默返回空图。
///
/// MemoryBitmapLoader / WriteableBitmapFactory / BitmapResizer 全量提供；
/// Resizer 走纯 C# 双线性（预乘空间，None→最近邻）。
/// </summary>
public static class ImpellerBitmapWiring
{
    /// <summary>装载时未声明 DPI 的位图使用的默认 DPI（与 Skia 后端一致：96）。</summary>
    public static readonly Vector DefaultDpi = new(96, 96);

    /// <summary>
    /// 构造默认钩子。<paramref name="context"/> 目前只用于未来直传纹理的源
    /// （位图自身按需惰性上传，见 ImpellerBitmapBase.GetTexture），可传 null。
    /// </summary>
    public static ImpellerBitmapHooks CreateDefaultHooks(ImpellerContext? context = null)
    {
        _ = context;
        return new ImpellerBitmapHooks
        {
            StreamBitmapLoader = LoadBitmap,
            FileBitmapLoader = LoadBitmap,
            MemoryBitmapLoader = (format, alphaFormat, data, size, dpi, stride) =>
                new ImpellerBitmapImpl(size, dpi, data, stride, format, alphaFormat),
            WriteableBitmapFactory = (size, dpi, format, alphaFormat) =>
                new ImpellerWriteableBitmapImpl(size, dpi, format, alphaFormat),
            BitmapResizer = Resize,
            // 车道 A-1（2026-11-20）：LoadWriteableBitmap(String/Stream/ToWidth/ToHeight)
            // 此前恒 NSE——new WriteableBitmap(pngStream) 类用法直接炸。
            WriteableStreamBitmapLoader = LoadWriteableBitmap,
            WriteableFileBitmapLoader = LoadWriteableBitmap,
            WriteableBitmapResizer = ResizeWriteable,
        };
    }

    /// <summary>
    /// 从流装载一张 PNG（P0-1）。流被完整读入（调用方仍拥有它，本方法不关闭）。
    /// 解码失败/格式不支持以异常上抛——Avalonia 的 <c>Bitmap(Stream)</c> 契约
    /// 本来就是"装载失败即抛"。
    /// </summary>
    public static IBitmapImpl LoadBitmap(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var image = ImpellerPngDecoder.Decode(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return new ImpellerBitmapImpl(
            new PixelSize(image.Width, image.Height), DefaultDpi, image.Rgba8888Premultiplied);
    }

    /// <summary>从文件装载一张 PNG（P0-1）。文件句柄在本方法内关闭。</summary>
    public static IBitmapImpl LoadBitmap(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        using var file = File.OpenRead(fileName);
        return LoadBitmap(file);
    }

    /// <summary>ResizeBitmap：只缩放本后端位图；插值 None→最近邻，其余→双线性。</summary>
    public static IBitmapImpl Resize(IBitmapImpl source, PixelSize destinationSize, BitmapInterpolationMode interpolationMode)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is not ImpellerBitmapBase bitmap)
        {
            throw new NotSupportedException(
                $"ResizeBitmap 只接受本后端创建的位图（收到 {source.GetType().Name}）");
        }

        var pixels = bitmap.GetRgbaSnapshot();
        var nearest = interpolationMode == BitmapInterpolationMode.None;
        var resampled = PixelResampler.Resample(
            pixels,
            bitmap.PixelSize.Width,
            bitmap.PixelSize.Height,
            destinationSize.Width,
            destinationSize.Height,
            nearest);
        return new ImpellerBitmapImpl(destinationSize, bitmap.Dpi, resampled);
    }

    // ---- 可写位图装载（车道 A-1，2026-11-20） ----------------------------------
    //
    // PNG-only 边界与 LoadBitmap 同口径（自带解码器；JPEG 等点名拒绝）。
    // Skia 参照：WriteableBitmap(Stream/String) = 解码 → 可写副本；
    // ToWidth/ToHeight 保持宽高比（等比缩放由 ImpellerRenderInterface 的
    // ResizeWriteableOr 计算，与 LoadBitmapToWidth 的 ResizeOr 同式）。

    /// <summary>
    /// 从流装载一张 PNG 为**可写**位图（车道 A-1）。像素初值 = 解码结果
    /// （Rgba8888 预乘布局，Lock() 如实报告该布局）；帧解锁后 Version 自增、
    /// 纹理重传——与 CreateWriteableBitmap 造出的可写位图同一生命周期。
    /// </summary>
    public static IWriteableBitmapImpl LoadWriteableBitmap(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var image = ImpellerPngDecoder.Decode(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return new ImpellerWriteableBitmapImpl(
            new PixelSize(image.Width, image.Height),
            DefaultDpi,
            PixelFormats.Rgba8888,
            Avalonia.Platform.AlphaFormat.Premul,
            image.Rgba8888Premultiplied);
    }

    /// <summary>从文件装载一张 PNG 为可写位图（车道 A-1）。文件句柄在本方法内关闭。</summary>
    public static IWriteableBitmapImpl LoadWriteableBitmap(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        using var file = File.OpenRead(fileName);
        return LoadWriteableBitmap(file);
    }

    /// <summary>
    /// 可写位图缩放（ToWidth/ToHeight 的等比目标尺寸已由调用方算好）：
    /// 快照 → 双线性（None→最近邻）→ 新可写位图。只接受本后端可写位图。
    /// </summary>
    public static IWriteableBitmapImpl ResizeWriteable(
        IWriteableBitmapImpl source, PixelSize destinationSize, BitmapInterpolationMode interpolationMode)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is not ImpellerWriteableBitmapImpl bitmap)
        {
            throw new NotSupportedException(
                $"可写位图缩放只接受本后端创建的可写位图（收到 {source.GetType().Name}）");
        }

        var pixels = bitmap.GetRgbaSnapshot();
        var nearest = interpolationMode == BitmapInterpolationMode.None;
        var resampled = PixelResampler.Resample(
            pixels,
            bitmap.PixelSize.Width,
            bitmap.PixelSize.Height,
            destinationSize.Width,
            destinationSize.Height,
            nearest);
        return new ImpellerWriteableBitmapImpl(
            destinationSize, bitmap.Dpi, PixelFormats.Rgba8888,
            Avalonia.Platform.AlphaFormat.Premul, resampled);
    }
}
