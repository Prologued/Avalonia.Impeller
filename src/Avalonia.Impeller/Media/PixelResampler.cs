namespace Avalonia.Impeller.Media;

/// <summary>
/// 纯 C# 双线性/最近邻重采样（Lane I2），用于 ResizeBitmap / LoadBitmapToWidth/Height。
/// 工作在 RGBA8888 预乘空间（预乘空间线性重采样才是正确合成语义）；输出紧密排列。
/// 插值模式与 SamplingMapper 的诚实降级一致：None→最近邻，其余→双线性。
/// </summary>
internal static class PixelResampler
{
    /// <summary>把 width×height 的预乘 RGBA 重采样到 targetWidth×targetHeight。</summary>
    public static byte[] Resample(ReadOnlySpan<byte> pixels, int width, int height, int targetWidth, int targetHeight, bool nearestNeighbor)
    {
        if (width <= 0 || height <= 0 || targetWidth <= 0 || targetHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pixels), "源/目标尺寸必须为正");
        }

        if (pixels.Length != checked(width * (long)height * 4))
        {
            throw new ArgumentException("像素长度必须等于 width * height * 4", nameof(pixels));
        }

        var result = new byte[checked(targetWidth * (long)targetHeight * 4)];
        var scaleX = (double)width / targetWidth;
        var scaleY = (double)height / targetHeight;
        for (var y = 0; y < targetHeight; y++)
        {
            // 目标像素中心映射回源坐标（Skia/Skia 的 pixel-center 约定）。
            var srcY = (y + 0.5) * scaleY - 0.5;
            int y0, y1;
            double fy;
            if (srcY < 0)
            {
                y0 = y1 = 0;
                fy = 0;
            }
            else if (srcY >= height - 1)
            {
                y0 = y1 = height - 1;
                fy = 0;
            }
            else
            {
                y0 = (int)srcY;
                y1 = y0 + 1;
                fy = srcY - y0;
            }

            for (var x = 0; x < targetWidth; x++)
            {
                var srcX = (x + 0.5) * scaleX - 0.5;
                int x0, x1;
                double fx;
                if (srcX < 0)
                {
                    x0 = x1 = 0;
                    fx = 0;
                }
                else if (srcX >= width - 1)
                {
                    x0 = x1 = width - 1;
                    fx = 0;
                }
                else
                {
                    x0 = (int)srcX;
                    x1 = x0 + 1;
                    fx = srcX - x0;
                }

                var o = (y * targetWidth + x) * 4;
                if (nearestNeighbor)
                {
                    var s = (y0 * width + x0) * 4;
                    result[o] = pixels[s];
                    result[o + 1] = pixels[s + 1];
                    result[o + 2] = pixels[s + 2];
                    result[o + 3] = pixels[s + 3];
                }
                else
                {
                    var p00 = (y0 * width + x0) * 4;
                    var p01 = (y0 * width + x1) * 4;
                    var p10 = (y1 * width + x0) * 4;
                    var p11 = (y1 * width + x1) * 4;
                    for (var c = 0; c < 4; c++)
                    {
                        var top = pixels[p00 + c] + (pixels[p01 + c] - pixels[p00 + c]) * fx;
                        var bottom = pixels[p10 + c] + (pixels[p11 + c] - pixels[p10 + c]) * fx;
                        result[o + c] = (byte)Math.Round(top + (bottom - top) * fy);
                    }
                }
            }
        }

        return result;
    }
}
