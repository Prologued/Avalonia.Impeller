using System.Buffers.Binary;
using System.IO.Compression;

namespace Avalonia.Impeller.Media;

/// <summary>
/// 无损 PNG 解码器（P0-1，2026-11-18）：本后端位图装载路径的默认解码器。
///
/// 为什么自带一个：Avalonia.Impeller 不引 SkiaSharp/System.Drawing/ImageSharp
/// （发布包里只有 Avalonia + NImpeller 两个依赖），而 Avalonia.Base 程序集里
/// **没有**任何图像解码器（ilspycmd 逐类型核对：只有 PNG 编码选项类型，没有解码
/// 实现——Skia 的解码器住在 Avalonia.Skia，本库刻意不引用它）。所以 P0-1 之前
/// 任何真实应用的 `new Bitmap(stream)` 都会在 `LoadBitmap` 处抛 NSE。
///
/// 支持面（诚实清单；README §Bitmap decoding 同步）：
///  - 颜色类型 0/2/4/6（Gray / RGB / GrayAlpha / RGBA），位深 8 与 16
///    （16 位取高字节——8 位目标下这是 Skia/浏览器共用的取舍）；
///  - 调色板（颜色类型 3），位深 1/2/4/8，含 tRNS 透明索引；
///  - 灰度/RGB 的 tRNS 透明色键；
///  - 非隔行（interlace=0）。Adam7 隔行**显式拒绝**（不静默解出花屏）；
///  - 全部 5 种行过滤器（None/Sub/Up/Average/Paeth）；
///  - 每块 CRC 校验（坏字节当场失败，而不是把噪声当像素）。
///
/// 输出**恒为**紧密排列的 RGBA8888 **预乘** alpha（本后端纹理上传的目标布局，
/// 与 <see cref="PixelConverters"/> 出口一致）。PNG 文件里是直通 alpha，
/// 预乘在这里做；舍入公式 (v * a + 127) / 255，与 PixelConverters 相同。
/// 不解析/不应用 gAMA、iCCP、sRGB、pHYs（DPI 恒 96，与 Skia 后端一致）。
/// </summary>
internal static class ImpellerPngDecoder
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Robust（2026-11-21）：解码像素数上限，默认 128M 像素（=512 MiB
    /// RGBA 输出，与纹理缓存的 512 MiB 预算同一量级——超过它的位图反正会立刻
    /// 顶爆缓存账）。基线没有任何上限：一个几 KB 的恶意/损坏 PNG 头（如
    /// 32768×32768）就能驱动 1-4 GB 的分配，以 OutOfMemoryException 收场
    /// 而不是点名的拒绝——对"装载用户文件"的入口，这是 DoS 形状的洞。
    /// 域宽裕但有限：覆盖主流相机照片（12-50 Mpx），拒绝的是海报级超大图。
    /// 环境变量 <c>DASHSTUDIO_IMPELLER_MAX_DECODE_PIXELS</c> 覆盖（≤0 = 无上限，
    /// 解析失败回落默认并记一条诊断——与纹理缓存预算同一纪律）。</summary>
    public const long DefaultMaxDecodedPixels = 128L * 1024 * 1024;

    private const string MaxPixelsEnvName = "DASHSTUDIO_IMPELLER_MAX_DECODE_PIXELS";

    /// <summary>测试注入缝（internal + IVT）：非 null 时覆盖环境/默认。
    /// Robust 测试用它钉"上限在 IHDR 处即刻生效"，不动真实环境变量。</summary>
    internal static long? MaxPixelsOverrideForTests
    {
        get => _maxPixelsOverrideForTests;
        set => _maxPixelsOverrideForTests = value;
    }

    private static long? _maxPixelsOverrideForTests;

    /// <summary>当前生效的解码像素上限（测试可注入；null = 读环境/默认）。
    /// 每次解码解析环境（读一次 env 的纳秒级成本淹没在解码里；也免去缓存
    /// 后测试要重置的负担）。</summary>
    internal static long EffectiveMaxDecodedPixels()
    {
        if (_maxPixelsOverrideForTests is { } v) return v;
        var raw = Environment.GetEnvironmentVariable(MaxPixelsEnvName);
        if (string.IsNullOrWhiteSpace(raw)) return DefaultMaxDecodedPixels;
        if (long.TryParse(raw, out var parsed)) return parsed > 0 ? parsed : long.MaxValue;
        ImpellerBackendDiagnostics.Note("png-decode",
            $"{MaxPixelsEnvName}='{raw}' is not a number → default {DefaultMaxDecodedPixels} pixels");
        return DefaultMaxDecodedPixels;
    }

    /// <summary>认出知名位图格式名（仅用于错误消息归类，不做解码）。
    /// 认不出返回 null——那时签名不匹配确实是"损坏/非图像"。</summary>
    private static string? IdentifyKnownFormat(ReadOnlySpan<byte> d)
    {
        static bool Has(ReadOnlySpan<byte> s, params byte[] magic)
            => s.Length >= magic.Length && s[..magic.Length].SequenceEqual(magic);

        if (Has(d, 0xFF, 0xD8, 0xFF)) return "JPEG";
        if (Has(d, (byte)'B', (byte)'M')) return "BMP";
        if (Has(d, (byte)'G', (byte)'I', (byte)'F', (byte)'8')) return "GIF";
        if (Has(d, (byte)'R', (byte)'I', (byte)'F', (byte)'F') && d.Length >= 12
            && d.Slice(8, 4).SequenceEqual("WEBP"u8)) return "WebP";
        if (Has(d, 0x00, 0x00, 0x01, 0x00)) return "ICO";
        if (Has(d, 0x49, 0x49, 0x2A, 0x00) || Has(d, 0x4D, 0x4D, 0x00, 0x2A)) return "TIFF";
        return null;
    }

    /// <summary>解码结果：像素恒为 width*height*4 的 RGBA8888 预乘。</summary>
    public readonly record struct PngImage(int Width, int Height, byte[] Rgba8888Premultiplied);

    /// <summary>
    /// 解码 PNG。<paramref name="data"/> 必须是完整的 PNG 文件字节。
    /// 格式合法但不在支持面内 → <see cref="NotSupportedException"/>（点名哪一项）；
    /// 字节损坏 → <see cref="InvalidDataException"/>。两者都由调用方
    /// （<see cref="ImpellerBitmapWiring"/> 的装载钩子）原样上抛——位图装载失败
    /// 必须是可见的失败，绝不返回一张空图。
    /// </summary>
    public static PngImage Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < Signature.Length || !data[..Signature.Length].SequenceEqual(Signature))
        {
            // 契约（P0-1 起钉死，见 P0PngDecoderTests.LoadBitmap_NotAPng_*）：
            // 签名不匹配一律 InvalidDataException，消息里**点名**认出来的格式
            // （JPEG/BMP/…）——调用方要的是"装载失败且知道给错了什么"，不是
            // 异常类型分家。车道 A 曾按 NotSupportedException 写新用例，那条
            // 与既有契约冲突，已按既有契约改测试（2026-11-21）。
            string? known = IdentifyKnownFormat(data);
            string what = known is not null
                ? $"不是 PNG（这是 {known}）"
                : "不是 PNG（签名不匹配，且不属于任何已知位图格式）";
            throw new InvalidDataException(
                what + "。Avalonia.Impeller 目前只解码 PNG；" +
                "JPEG/BMP/GIF/WebP 不在支持面内（不引入 SkiaSharp/System.Drawing）。");
        }

        int width = 0, height = 0, bitDepth = 0, colorType = -1;
        byte[]? palette = null;
        byte[]? paletteAlpha = null;
        byte[]? transparencyKey = null;
        using var idat = new MemoryStream();
        var sawHeader = false;
        var sawEnd = false;

        var offset = Signature.Length;
        while (offset + 12 <= data.Length && !sawEnd)
        {
            var chunkLength = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));
            if (chunkLength < 0 || (long)offset + 12 + chunkLength > data.Length)
                throw new InvalidDataException($"PNG 块长度越界（offset={offset}, length={chunkLength}）。");

            var type = data.Slice(offset + 4, 4);
            var payload = data.Slice(offset + 8, chunkLength);
            var storedCrc = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 8 + chunkLength, 4));
            var computedCrc = ComputeCrc(type, payload);
            if (storedCrc != computedCrc)
            {
                throw new InvalidDataException(
                    $"PNG 块 CRC 校验失败（{System.Text.Encoding.ASCII.GetString(type)}: " +
                    $"stored=0x{storedCrc:X8}, computed=0x{computedCrc:X8}）。");
            }

            if (type.SequenceEqual("IHDR"u8))
            {
                if (chunkLength != 13)
                    throw new InvalidDataException("IHDR 长度必须是 13。");
                if (sawHeader)
                {
                    // Robust（2026-11-21）：规范规定 IHDR 唯一且必须在最前。
                    // 基线静默接受第二份 IHDR 并用它的尺寸覆盖——恶意/损坏
                    // 文件可以借此在中途改写解码参数（IDAT 已按旧尺寸累积）。
                    throw new InvalidDataException("PNG IHDR 块重复（规范规定唯一）。");
                }

                width = BinaryPrimitives.ReadInt32BigEndian(payload[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
                bitDepth = payload[8];
                colorType = payload[9];
                var compression = payload[10];
                var filterMethod = payload[11];
                var interlace = payload[12];
                sawHeader = true;

                if (width <= 0 || height <= 0)
                    throw new InvalidDataException($"PNG 尺寸非法（{width}x{height}）。");
                if (compression != 0)
                    throw new NotSupportedException($"PNG 压缩方法 {compression} 不受支持（规范只定义 0）。");
                if (filterMethod != 0)
                    throw new NotSupportedException($"PNG 过滤器方法 {filterMethod} 不受支持（规范只定义 0）。");
                if (interlace != 0)
                {
                    throw new NotSupportedException(
                        "PNG Adam7 隔行扫描（interlace=1）不受支持——请用图像工具另存为非隔行后重试；" +
                        "本后端不静默解出花屏。");
                }

                ValidateColorDepth(colorType, bitDepth);

                // Robust（2026-11-21）：像素数上限在 IHDR 处即刻拒绝——见
                // DefaultMaxDecodedPixels 的注释（基线会继续走到多 GB 分配）。
                var maxPixels = EffectiveMaxDecodedPixels();
                if ((long)width * height > maxPixels)
                {
                    throw new NotSupportedException(
                        $"PNG {width}x{height} = {(long)width * height} 像素超过解码上限 {maxPixels} " +
                        $"（默认 {DefaultMaxDecodedPixels}；{MaxPixelsEnvName} 可调）。" +
                        "上限防止损坏/恶意文件驱动数 GB 分配；如确需更大图，请显式调高该环境变量。");
                }
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (chunkLength == 0 || chunkLength % 3 != 0)
                    throw new InvalidDataException($"PLTE 长度非法（{chunkLength} 不是 3 的正倍数）。");
                palette = payload.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (colorType == 3)
                    paletteAlpha = payload.ToArray();
                else if (colorType is 0 or 2)
                    transparencyKey = payload.ToArray();
                // 其它颜色类型下的 tRNS 按规范应被忽略（4/6 自带 alpha）。
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(payload);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawEnd = true;
            }

            offset += 12 + chunkLength;
        }

        if (!sawHeader)
            throw new InvalidDataException("PNG 缺少 IHDR 块。");
        if (idat.Length == 0)
            throw new InvalidDataException("PNG 缺少 IDAT 块。");
        if (colorType == 3 && palette is null)
            throw new InvalidDataException("调色板 PNG（colorType=3）缺少 PLTE 块。");

        var channels = colorType switch
        {
            0 => 1, // Gray
            2 => 3, // RGB
            3 => 1, // palette index
            4 => 2, // GrayAlpha
            _ => 4, // RGBA (6); 其它值在 IHDR 处已被 ValidateColorDepth 拒绝
        };

        var bitsPerPixel = channels * bitDepth;
        var bytesPerRow = (int)(((long)width * bitsPerPixel + 7) / 8);
        var expectedLength = (long)height * (bytesPerRow + 1);
        if (expectedLength > int.MaxValue)
            throw new NotSupportedException($"PNG 解码后行缓冲过大（{expectedLength} 字节）。");

        var raw = Inflate(idat, (int)expectedLength);
        var filterBpp = Math.Max(1, (bitsPerPixel + 7) / 8);
        Unfilter(raw, height, bytesPerRow, filterBpp);

        var pixels = new byte[checked(width * (long)height * 4)];
        Convert(raw, pixels, width, height, colorType, bitDepth, bytesPerRow,
            palette, paletteAlpha, transparencyKey);

        return new PngImage(width, height, pixels);
    }

    private static byte[] Inflate(MemoryStream idat, int expectedLength)
    {
        // PNG 的 IDAT 是 zlib 流（RFC 1950）——ZLibStream 会吃 2 字节头并校验
        // Adler-32 尾巴，所以不需要（也不该）手剥 zlib 头。
        idat.Position = 0;
        var raw = new byte[expectedLength];
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true);
        var read = 0;
        while (read < raw.Length)
        {
            var n = zlib.Read(raw, read, raw.Length - read);
            if (n <= 0)
                break;
            read += n;
        }

        if (read != raw.Length)
            throw new InvalidDataException($"PNG 解压后长度不足（{read}/{raw.Length} 字节）。");
        return raw;
    }

    private static void ValidateColorDepth(int colorType, int bitDepth)
    {
        var ok = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => false,
        };

        if (!ok)
        {
            throw new NotSupportedException(
                $"PNG 颜色类型 {colorType} + 位深 {bitDepth} 不受支持" +
                "（支持 0/2/4/6 的 8/16 位，以及调色板 3 的 1/2/4/8 位）。");
        }
    }

    /// <summary>
    /// 逐行反过滤（就地）。第 0 行之前的上一行按全 0 处理（规范语义）。
    /// <paramref name="bpp"/> = 每像素字节数（位深 &lt; 8 时按 1，规范如此）。
    /// </summary>
    private static void Unfilter(byte[] raw, int height, int bytesPerRow, int bpp)
    {
        var previous = new byte[bytesPerRow];
        var current = new byte[bytesPerRow];
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * (bytesPerRow + 1);
            var filter = raw[rowOffset];
            var row = new Span<byte>(raw, rowOffset + 1, bytesPerRow);

            switch (filter)
            {
                case 0: // None
                    break;
                case 1: // Sub
                    for (var i = bpp; i < bytesPerRow; i++)
                        row[i] = (byte)(row[i] + row[i - bpp]);
                    break;
                case 2: // Up
                    for (var i = 0; i < bytesPerRow; i++)
                        row[i] = (byte)(row[i] + previous[i]);
                    break;
                case 3: // Average
                    for (var i = 0; i < bytesPerRow; i++)
                    {
                        var left = i >= bpp ? row[i - bpp] : (byte)0;
                        row[i] = (byte)(row[i] + ((left + previous[i]) >> 1));
                    }
                    break;
                case 4: // Paeth
                    for (var i = 0; i < bytesPerRow; i++)
                    {
                        var left = i >= bpp ? row[i - bpp] : (byte)0;
                        var upLeft = i >= bpp ? previous[i - bpp] : (byte)0;
                        row[i] = (byte)(row[i] + Paeth(left, previous[i], upLeft));
                    }
                    break;
                default:
                    throw new InvalidDataException($"PNG 行过滤器 {filter} 未定义（第 {y} 行）。");
            }

            row.CopyTo(current);
            (previous, current) = (current, previous);
        }
    }

    /// <summary>Paeth 预测器（规范原文的整数版本，无浮点）。</summary>
    private static byte Paeth(byte left, byte up, byte upLeft)
    {
        var p = left + up - upLeft;
        var pa = Math.Abs(p - left);
        var pb = Math.Abs(p - up);
        var pc = Math.Abs(p - upLeft);
        if (pa <= pb && pa <= pc)
            return left;
        return pb <= pc ? up : upLeft;
    }

    /// <summary>反过滤后的行缓冲 → 紧密 RGBA8888 预乘。</summary>
    private static void Convert(
        byte[] raw, byte[] destination, int width, int height, int colorType, int bitDepth,
        int bytesPerRow, byte[]? palette, byte[]? paletteAlpha, byte[]? transparencyKey)
    {
        for (var y = 0; y < height; y++)
        {
            var row = new ReadOnlySpan<byte>(raw, y * (bytesPerRow + 1) + 1, bytesPerRow);
            var dst = new Span<byte>(destination, y * width * 4, width * 4);

            switch (colorType)
            {
                case 0: // Gray (+ optional tRNS key)
                    ConvertGray(row, dst, width, bitDepth, transparencyKey);
                    break;
                case 2: // RGB (+ optional tRNS key)
                    ConvertRgb(row, dst, width, bitDepth, transparencyKey);
                    break;
                case 3: // Palette
                    ConvertPalette(row, dst, width, bitDepth, palette!, paletteAlpha);
                    break;
                case 4: // GrayAlpha
                    ConvertGrayAlpha(row, dst, width, bitDepth);
                    break;
                default: // 6 — RGBA
                    ConvertRgba(row, dst, width, bitDepth);
                    break;
            }
        }
    }

    private static void ConvertGray(ReadOnlySpan<byte> row, Span<byte> dst, int width, int bitDepth, byte[]? key)
    {
        int transparentSample = -1;
        if (key is { Length: >= 2 })
            transparentSample = (key[0] << 8) | key[1];

        for (var x = 0; x < width; x++)
        {
            int sample;
            int alpha;
            switch (bitDepth)
            {
                case 16:
                {
                    var hi = row[x * 2];
                    var full = (hi << 8) | row[x * 2 + 1];
                    sample = hi;                       // 8 位目标取高字节
                    alpha = full == transparentSample ? 0 : 255;
                    break;
                }

                case 8:
                {
                    var b = row[x];
                    sample = b;
                    alpha = b == (transparentSample & 0xFF) ? 0 : 255;
                    break;
                }

                default: // 1/2/4 bit packed
                {
                    var perByte = 8 / bitDepth;
                    var b = row[x / perByte];
                    var shift = (perByte - 1 - x % perByte) * bitDepth;
                    var rawSample = (b >> shift) & ((1 << bitDepth) - 1);
                    sample = rawSample * 255 / ((1 << bitDepth) - 1);
                    alpha = rawSample == transparentSample ? 0 : 255;
                    break;
                }
            }

            WritePixel(dst, x, sample, sample, sample, alpha);
        }
    }

    private static void ConvertRgb(ReadOnlySpan<byte> row, Span<byte> dst, int width, int bitDepth, byte[]? key)
    {
        var hasKey = key is { Length: >= 6 };
        var defaultAlpha = 255;
        for (var x = 0; x < width; x++)
        {
            int r, g, b;
            if (bitDepth == 16)
            {
                r = row[x * 6];
                g = row[x * 6 + 2];
                b = row[x * 6 + 4];
            }
            else
            {
                r = row[x * 3];
                g = row[x * 3 + 1];
                b = row[x * 3 + 2];
            }

            var alpha = defaultAlpha;
            if (hasKey)
            {
                var kr = (key![0] << 8) | key[1];
                var kg = (key[2] << 8) | key[3];
                var kb = (key[4] << 8) | key[5];
                var match = bitDepth == 16
                    ? row[x * 6] == kr >> 8 && row[x * 6 + 2] == kg >> 8 && row[x * 6 + 4] == kb >> 8
                    : r == (kr & 0xFF) && g == (kg & 0xFF) && b == (kb & 0xFF);
                if (match)
                    alpha = 0;
            }

            WritePixel(dst, x, r, g, b, alpha);
        }
    }

    private static void ConvertPalette(ReadOnlySpan<byte> row, Span<byte> dst, int width, int bitDepth,
        byte[] palette, byte[]? paletteAlpha)
    {
        var entries = palette.Length / 3;
        for (var x = 0; x < width; x++)
        {
            int index;
            switch (bitDepth)
            {
                case 8:
                    index = row[x];
                    break;
                case 4:
                    index = (x & 1) == 0 ? row[x / 2] >> 4 : row[x / 2] & 0x0F;
                    break;
                case 2:
                    index = (row[x / 4] >> ((3 - x % 4) * 2)) & 0x03;
                    break;
                default: // 1
                    index = (row[x / 8] >> (7 - x % 8)) & 0x01;
                    break;
            }

            if (index >= entries)
            {
                // 越界索引：按透明黑处理（规范未定义；不越界读才是硬要求）。
                WritePixel(dst, x, 0, 0, 0, 0);
                continue;
            }

            var alpha = paletteAlpha is { } a && index < a.Length ? a[index] : 255;
            WritePixel(dst, x, palette[index * 3], palette[index * 3 + 1], palette[index * 3 + 2], alpha);
        }
    }

    private static void ConvertGrayAlpha(ReadOnlySpan<byte> row, Span<byte> dst, int width, int bitDepth)
    {
        for (var x = 0; x < width; x++)
        {
            int g, a;
            if (bitDepth == 16)
            {
                g = row[x * 4];
                a = row[x * 4 + 2];
            }
            else
            {
                g = row[x * 2];
                a = row[x * 2 + 1];
            }

            WritePixel(dst, x, g, g, g, a);
        }
    }

    private static void ConvertRgba(ReadOnlySpan<byte> row, Span<byte> dst, int width, int bitDepth)
    {
        for (var x = 0; x < width; x++)
        {
            if (bitDepth == 16)
            {
                WritePixel(dst, x, row[x * 8], row[x * 8 + 2], row[x * 8 + 4], row[x * 8 + 6]);
            }
            else
            {
                WritePixel(dst, x, row[x * 4], row[x * 4 + 1], row[x * 4 + 2], row[x * 4 + 3]);
            }
        }
    }

    /// <summary>
    /// 直通 RGBA → 预乘 RGBA8888（本后端内部布局）。舍入公式与
    /// <see cref="PixelConverters"/> 相同：(v * a + 127) / 255。
    /// a=0 时 RGB 归 0（预乘空间的语义，避免下游缩放把垃圾 RGB 拉成暗边）。
    /// </summary>
    private static void WritePixel(Span<byte> dst, int x, int r, int g, int b, int a)
    {
        var o = x * 4;
        if (a == 255)
        {
            dst[o] = (byte)r;
            dst[o + 1] = (byte)g;
            dst[o + 2] = (byte)b;
            dst[o + 3] = 255;
        }
        else if (a == 0)
        {
            dst[o] = 0;
            dst[o + 1] = 0;
            dst[o + 2] = 0;
            dst[o + 3] = 0;
        }
        else
        {
            dst[o] = (byte)((r * a + 127) / 255);
            dst[o + 1] = (byte)((g * a + 127) / 255);
            dst[o + 2] = (byte)((b * a + 127) / 255);
            dst[o + 3] = (byte)a;
        }
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in payload)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }
}
