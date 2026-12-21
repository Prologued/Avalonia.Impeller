using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;

namespace Avalonia.Impeller.Media;

/// <summary>
/// Avalonia 像素格式 → Impeller 纹理格式的纯转换（Lane I2，图像与滤镜批次）。
///
/// 事实边界（来自 impeller.h 3133 行真值 + NImpeller 3.50.0.1 反射 dump）：
/// NImpeller 只暴露 <c>kImpellerPixelFormatRGBA8888</c> 一种可上传格式
/// （ImpellerTextureCreateWithContentsNew），且要求**紧密排列**（tightly packed，
/// 行距 = width * 4，不能带 stride）。Impeller 合成管线按 premultiplied alpha
/// 消费纹理（C API 没有 alpha 类型旋钮），因此所有输入最终都归一到
/// 「内存序 R,G,B,A + 预乘 alpha」。
///
/// 行序：Avalonia 的 ILockedFramebuffer.Address 指向**顶行**（top-down），
/// ImpellerTextureCreateWithContentsNew 的内容也按顶行优先解读，两边一致，
/// 不做行序翻转。
///
/// 本类是纯函数（除 ArgumentNullException/NotSupportedException 外无副作用），
/// headless 全覆盖测试见 tests/Avalonia.Impeller.Tests/PixelConvertersTests.cs。
/// </summary>
internal static class PixelConverters
{
    /// <summary>Impeller RGBA8888 每像素字节数（上传目标布局）。</summary>
    public const int Rgba8888BytesPerPixel = 4;

    /// <summary>
    /// 判断给定 Avalonia 像素格式能否转换。与 Avalonia.Skia 12.1.1 的
    /// ToSkColorType 支持集对齐（Rgb565/Bgra8888/Rgba8888/Rgb32），另加
    /// Bgr24/Rgb24/Bgr32 三个直接字节序换算（decompiled 真值：Skia 只认 4 种，
    /// 其余抛 "Unknown pixel format"）。Gray*/索引/Rgba64/Bgr555/Bgr565 不支持。
    /// </summary>
    public static bool IsSupported(PixelFormat format) =>
        format == PixelFormats.Rgba8888
        || format == PixelFormats.Bgra8888
        || format == PixelFormats.Rgb32
        || format == PixelFormats.Rgb565
        || format == PixelFormats.Bgr24
        || format == PixelFormats.Rgb24
        || format == PixelFormats.Bgr32;

    /// <summary>源格式每像素字节数。不支持的模式抛 NotSupportedException。</summary>
    public static int GetBytesPerPixel(PixelFormat format)
    {
        if (format == PixelFormats.Rgba8888
            || format == PixelFormats.Bgra8888
            || format == PixelFormats.Rgb32
            || format == PixelFormats.Bgr32)
        {
            return 4;
        }

        if (format == PixelFormats.Bgr24 || format == PixelFormats.Rgb24)
        {
            return 3;
        }

        if (format == PixelFormats.Rgb565)
        {
            return 2;
        }

        throw new NotSupportedException($"Avalonia.Impeller 不支持的像素格式：{format}");
    }

    /// <summary>
    /// 把带 stride 的源像素缓冲转换为紧密排列的 RGBA8888 预乘像素。
    /// 返回数组长度恒为 <c>width * height * 4</c>。见类注释的布局与行序约定。
    /// </summary>
    public static byte[] ToRgba8888Premultiplied(
        ReadOnlySpan<byte> source,
        int sourceStride,
        int width,
        int height,
        PixelFormat format,
        AlphaFormat alphaFormat)
    {
        if (width < 0 || height < 0)
        {
            throw new ArgumentOutOfRangeException(width < 0 ? nameof(width) : nameof(height));
        }

        var bpp = GetBytesPerPixel(format);
        if (sourceStride < width * bpp)
        {
            throw new ArgumentException($"stride（{sourceStride}）小于一整行所需（{width * bpp}）", nameof(sourceStride));
        }

        if (source.Length < checked((height - 1) * (long)sourceStride) + checked(width * (long)bpp))
        {
            throw new ArgumentException("源缓冲小于 stride * height", nameof(source));
        }

        var result = new byte[checked(width * (long)height * 4)];
        ToRgba8888Premultiplied(source, sourceStride, width, height, format, alphaFormat, result);
        return result;
    }

    /// <summary>
    /// 核心转换（span 进、span 出）。<paramref name="destination"/> 长度必须恰好
    /// 为 <c>width * height * 4</c>；逐像素字节序见各私有方法，舍入公式固定为
    /// <c>(v * a + 127) / 255</c>（预乘）与 <c>(v * 255 + (max / 2)) / max</c>（565 展开），
    /// 测试按这些公式做字节级断言。
    /// </summary>
    public static void ToRgba8888Premultiplied(
        ReadOnlySpan<byte> source,
        int sourceStride,
        int width,
        int height,
        PixelFormat format,
        AlphaFormat alphaFormat,
        Span<byte> destination)
    {
        if (destination.Length != checked(width * (long)height * 4))
        {
            throw new ArgumentException("目标长度必须等于 width * height * 4", nameof(destination));
        }

        // 复用参数校验（stride/长度）。
        GetBytesPerPixel(format);
        if (sourceStride < width * GetBytesPerPixel(format))
        {
            throw new ArgumentException("stride 小于一整行", nameof(sourceStride));
        }

        var dstOffset = 0;
        for (var y = 0; y < height; y++)
        {
            var row = source.Slice(y * sourceStride, width * GetBytesPerPixel(format));
            ConvertRow(row, width, format, alphaFormat, destination.Slice(dstOffset, width * 4));
            dstOffset += width * 4;
        }
    }

    /// <summary>RGBA8888 预乘 → RGBA8888 直通（不做任何换算），供直接布局复用。</summary>
    public static bool IsPassThrough(PixelFormat format, AlphaFormat alphaFormat) =>
        format == PixelFormats.Rgba8888 && alphaFormat == AlphaFormat.Premul;

    private static void ConvertRow(ReadOnlySpan<byte> row, int width, PixelFormat format, AlphaFormat alphaFormat, Span<byte> dst)
    {
        if (format == PixelFormats.Rgba8888)
        {
            for (var x = 0; x < width; x++)
            {
                var i = x * 4;
                byte r = row[i], g = row[i + 1], b = row[i + 2], a = row[i + 3];
                WritePremul(dst, x, r, g, b, a, alphaFormat);
            }
        }
        else if (format == PixelFormats.Bgra8888 || format == PixelFormats.Bgr32)
        {
            // Bgra8888：B,G,R,A；Bgr32：B,G,R,X（alpha 字节未定义，按不透明处理）。
            var opaque = format == PixelFormats.Bgr32;
            for (var x = 0; x < width; x++)
            {
                var i = x * 4;
                byte b = row[i], g = row[i + 1], r = row[i + 2];
                var a = opaque || alphaFormat == AlphaFormat.Opaque ? (byte)255 : row[i + 3];
                WritePremul(dst, x, r, g, b, a, opaque ? AlphaFormat.Opaque : alphaFormat);
            }
        }
        else if (format == PixelFormats.Rgb32)
        {
            // Avalonia.Rgb32 = SkiaSharp Rgb888x（decompiled ToSkColorType 真值）：内存序 R,G,B,X。
            for (var x = 0; x < width; x++)
            {
                var i = x * 4;
                WritePremul(dst, x, row[i], row[i + 1], row[i + 2], 255, AlphaFormat.Opaque);
            }
        }
        else if (format == PixelFormats.Rgb24)
        {
            for (var x = 0; x < width; x++)
            {
                var i = x * 3;
                WritePremul(dst, x, row[i], row[i + 1], row[i + 2], 255, AlphaFormat.Opaque);
            }
        }
        else if (format == PixelFormats.Bgr24)
        {
            for (var x = 0; x < width; x++)
            {
                var i = x * 3;
                WritePremul(dst, x, row[i + 2], row[i + 1], row[i], 255, AlphaFormat.Opaque);
            }
        }
        else if (format == PixelFormats.Rgb565)
        {
            for (var x = 0; x < width; x++)
            {
                var i = x * 2;
                var v = (ushort)(row[i] | (row[i + 1] << 8)); // little-endian
                var r5 = (v >> 11) & 0x1F;
                var g6 = (v >> 5) & 0x3F;
                var b5 = v & 0x1F;
                WritePremul(dst, x, Expand5To8(r5), Expand6To8(g6), Expand5To8(b5), 255, AlphaFormat.Opaque);
            }
        }
        else
        {
            throw new NotSupportedException($"Avalonia.Impeller 不支持的像素格式：{format}");
        }
    }

    /// <summary>按 alpha 语义写入 RGBA（预乘目标）。舍入公式：(v * a + 127) / 255。</summary>
    private static void WritePremul(Span<byte> dst, int x, byte r, byte g, byte b, byte a, AlphaFormat alphaFormat)
    {
        var o = x * 4;
        switch (alphaFormat)
        {
            case AlphaFormat.Premul:
                dst[o] = r;
                dst[o + 1] = g;
                dst[o + 2] = b;
                dst[o + 3] = a;
                break;
            case AlphaFormat.Unpremul:
                dst[o] = (byte)((r * a + 127) / 255);
                dst[o + 1] = (byte)((g * a + 127) / 255);
                dst[o + 2] = (byte)((b * a + 127) / 255);
                dst[o + 3] = a;
                break;
            case AlphaFormat.Opaque:
                dst[o] = r;
                dst[o + 1] = g;
                dst[o + 2] = b;
                dst[o + 3] = 255;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(alphaFormat), alphaFormat, null);
        }
    }

    /// <summary>5 位 → 8 位展开，舍入公式：(v * 255 + 15) / 31。</summary>
    private static byte Expand5To8(int v) => (byte)((v * 255 + 15) / 31);

    /// <summary>6 位 → 8 位展开，舍入公式：(v * 255 + 31) / 63。</summary>
    private static byte Expand6To8(int v) => (byte)((v * 255 + 31) / 63);
}
