using Avalonia.Media;
using Avalonia.Media.Imaging;
using NImpeller;

namespace Avalonia.Impeller.Media;

/// <summary>
/// Avalonia 效果 → Impeller 滤镜的映射（Lane I2）。
///
/// 反射真值（NImpeller 3.50.0.1）：ImpellerImageFilter 只有 Blur / Matrix / Dilate /
/// Erode / Compose / FragmentProgram 六种工厂；**没有** Skia 的 CreateDropShadow 单体。
/// 因此 DropShadow 用「Blur∘Translate 图像滤镜 + SrcIn 颜色滤镜染 alpha」组合实现，
/// 由 Images 分部的 PushEffect 走两层 SaveLayer 语义落地（阴影在下、原图在上），
/// 与 Skia 的 SKImageFilter.CreateDropShadow 视觉等价；代价是内容录制进 DisplayList
/// 后回放两次（标准做法）。Avalonia 12.1.1 公共效果面只有 IBlurEffect /
/// IDropShadowEffect（无 ColorMatrixEffect，反射真值），其它 IEffect 诚实抛
/// NotSupportedException——Avalonia 对未实现 IDrawingContextImplWithEffects 的后端
/// 自带 CPU 回退路径，这里拒绝的是「接上了但装作支持」。
/// </summary>
internal static class EffectMapper
{
    /// <summary>
    /// Blur 半径 → 高斯 sigma。与 Avalonia.Skia 12.1.1 的 SkBlurRadiusToSigma 逐位一致
    /// （decompiled 真值）：<c>0.288675f * radius + 0.5f</c>，radius&lt;=0 时为 0。
    /// </summary>
    public static float BlurRadiusToSigma(double radius)
    {
        if (radius <= 0.0)
        {
            return 0f;
        }

        return 0.288675f * (float)radius + 0.5f;
    }

    /// <summary>
    /// BlurEffect → Impeller 图像滤镜。Radius&lt;=0 返回 null（恒等变换——Skia 同样返回
    /// null，让 SaveLayer 退化成普通 layer）。tile mode 取 Clamp（Skia CreateBlur
    /// 两参重载的默认值）。
    /// </summary>
    public static ImpellerImageFilter? TryCreateBlur(IBlurEffect blur)
    {
        ArgumentNullException.ThrowIfNull(blur);
        if (blur.Radius <= 0.0)
        {
            return null;
        }

        var sigma = BlurRadiusToSigma(blur.Radius);
        return ImpellerImageFilter.CreateBlurNew(sigma, sigma, ImpellerTileMode.kImpellerTileModeClamp);
    }

    /// <summary>
    /// [R1] 任意半径的 blur 滤镜（BoxShadow 用——BoxShadow.Blur 不是 IBlurEffect）。
    /// 与 Skia BoxShadowFilter.Create 的 SKImageFilter.CreateBlur(sigma, sigma)
    /// 同公式同 Clamp。radius&lt;=0 返回 null（调用方跳过滤镜）。
    /// </summary>
    public static ImpellerImageFilter? CreateBlurFilter(double radius)
    {
        if (radius <= 0.0)
        {
            return null;
        }

        var sigma = BlurRadiusToSigma(radius);
        return ImpellerImageFilter.CreateBlurNew(sigma, sigma, ImpellerTileMode.kImpellerTileModeClamp);
    }

    /// <summary>纯平移图像滤镜（阴影偏移用）。</summary>
    public static ImpellerImageFilter CreateTranslate(double offsetX, double offsetY) =>
        ImpellerImageFilter.CreateMatrixNew(
            new ImpellerMatrix { Matrix = System.Numerics.Matrix4x4.CreateTranslation((float)offsetX, (float)offsetY, 0f) },
            ImpellerTextureSampling.kImpellerTextureSamplingLinear);

    /// <summary>DropShadow 的空间分量：Blur ∘ Translate（sigma 为 0 时只剩平移）。</summary>
    public static ImpellerImageFilter TryCreateDropShadowGeometry(IDropShadowEffect shadow)
    {
        ArgumentNullException.ThrowIfNull(shadow);
        var sigma = shadow.BlurRadius > 0.0 ? BlurRadiusToSigma(shadow.BlurRadius) : 0f;
        if (sigma <= 0f)
        {
            return CreateTranslate(shadow.OffsetX, shadow.OffsetY);
        }

        // NImpeller 包装持有 native 引用（Retain/Release 语义）：CreateComposeNew 在
        // native 侧形成自己的引用后，输入包装的 Dispose 只减自己那份，不会悬空。
        var blur = ImpellerImageFilter.CreateBlurNew(sigma, sigma, ImpellerTileMode.kImpellerTileModeClamp);
        var translate = CreateTranslate(shadow.OffsetX, shadow.OffsetY);
        // 实例方法语义：blur.CreateComposeNew(inner) = blur(inner(x))。平移在先、模糊在后
        // （对称高斯下与 Skia CreateDropShadow 的先模糊后平移视觉等价）。
        var composed = blur.CreateComposeNew(translate);
        blur.Dispose();
        translate.Dispose();
        return composed;
    }

    /// <summary>
    /// DropShadow 的染色分量：ColorFilter = Blend(shadowColor, SrcIn)。
    /// SrcIn 语义：out.rgb = color.rgb * in.a、out.a = color.a * in.a——正是
    /// 「按层 alpha 把阴影染成阴影色」。
    /// </summary>
    public static ImpellerColorFilter CreateDropShadowTint(IDropShadowEffect shadow, double currentOpacity)
    {
        ArgumentNullException.ThrowIfNull(shadow);
        var alpha = shadow.Color.A * shadow.Opacity * currentOpacity;
        var alphaByte = (byte)Math.Max(0, Math.Min(255, Math.Round(alpha)));
        return ImpellerColorFilter.CreateBlendNew(
            ImpellerColor.FromArgb(alphaByte, shadow.Color.R, shadow.Color.G, shadow.Color.B),
            ImpellerBlendMode.kImpellerBlendModeSourceIn);
    }

    /// <summary>
    /// BitmapBlendingMode → ImpellerBlendMode（按枚举名一一对应；两边名单对齐，
    /// Impeller 额外多出 Clear/Modulate/Destination，Avalonia 不暴露）。
    /// Unspecified → SourceOver（Avalonia 默认合成）。
    /// </summary>
    public static ImpellerBlendMode ToImpellerBlendMode(BitmapBlendingMode mode) => mode switch
    {
        BitmapBlendingMode.Unspecified => ImpellerBlendMode.kImpellerBlendModeSourceOver,
        BitmapBlendingMode.SourceOver => ImpellerBlendMode.kImpellerBlendModeSourceOver,
        BitmapBlendingMode.Source => ImpellerBlendMode.kImpellerBlendModeSource,
        BitmapBlendingMode.Destination => ImpellerBlendMode.kImpellerBlendModeDestination,
        BitmapBlendingMode.DestinationOver => ImpellerBlendMode.kImpellerBlendModeDestinationOver,
        BitmapBlendingMode.SourceIn => ImpellerBlendMode.kImpellerBlendModeSourceIn,
        BitmapBlendingMode.DestinationIn => ImpellerBlendMode.kImpellerBlendModeDestinationIn,
        BitmapBlendingMode.SourceOut => ImpellerBlendMode.kImpellerBlendModeSourceOut,
        BitmapBlendingMode.DestinationOut => ImpellerBlendMode.kImpellerBlendModeDestinationOut,
        BitmapBlendingMode.SourceAtop => ImpellerBlendMode.kImpellerBlendModeSourceATop,
        BitmapBlendingMode.DestinationAtop => ImpellerBlendMode.kImpellerBlendModeDestinationATop,
        BitmapBlendingMode.Xor => ImpellerBlendMode.kImpellerBlendModeXor,
        BitmapBlendingMode.Plus => ImpellerBlendMode.kImpellerBlendModePlus,
        BitmapBlendingMode.Screen => ImpellerBlendMode.kImpellerBlendModeScreen,
        BitmapBlendingMode.Overlay => ImpellerBlendMode.kImpellerBlendModeOverlay,
        BitmapBlendingMode.Darken => ImpellerBlendMode.kImpellerBlendModeDarken,
        BitmapBlendingMode.Lighten => ImpellerBlendMode.kImpellerBlendModeLighten,
        BitmapBlendingMode.ColorDodge => ImpellerBlendMode.kImpellerBlendModeColorDodge,
        BitmapBlendingMode.ColorBurn => ImpellerBlendMode.kImpellerBlendModeColorBurn,
        BitmapBlendingMode.HardLight => ImpellerBlendMode.kImpellerBlendModeHardLight,
        BitmapBlendingMode.SoftLight => ImpellerBlendMode.kImpellerBlendModeSoftLight,
        BitmapBlendingMode.Difference => ImpellerBlendMode.kImpellerBlendModeDifference,
        BitmapBlendingMode.Exclusion => ImpellerBlendMode.kImpellerBlendModeExclusion,
        BitmapBlendingMode.Multiply => ImpellerBlendMode.kImpellerBlendModeMultiply,
        BitmapBlendingMode.Hue => ImpellerBlendMode.kImpellerBlendModeHue,
        BitmapBlendingMode.Saturation => ImpellerBlendMode.kImpellerBlendModeSaturation,
        BitmapBlendingMode.Color => ImpellerBlendMode.kImpellerBlendModeColor,
        BitmapBlendingMode.Luminosity => ImpellerBlendMode.kImpellerBlendModeLuminosity,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };
}

/// <summary>
/// 采样/插值映射（Lane I2）。诚实降级：Impeller 只有 Nearest/Linear 两档；
/// Skia 的 Medium=mipmap、High=升采样 Mitchell 三次插值都无法表达，统一降为
/// Linear（视觉上 High 与 Linear 的差异远小于 Linear 与 Nearest）。
/// </summary>
internal static class SamplingMapper
{
    public static ImpellerTextureSampling ToTextureSampling(BitmapInterpolationMode mode) => mode switch
    {
        BitmapInterpolationMode.None => ImpellerTextureSampling.kImpellerTextureSamplingNearestNeighbor,
        BitmapInterpolationMode.Unspecified
        or BitmapInterpolationMode.LowQuality
        or BitmapInterpolationMode.MediumQuality
        or BitmapInterpolationMode.HighQuality => ImpellerTextureSampling.kImpellerTextureSamplingLinear,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    /// <summary>
    /// 位图刷（ImageBrush/TileBrush）平铺模式 → Impeller 水平/垂直两个独立 TileMode。
    /// WPF 语义：FlipX = 两向都重复、水平方向交替镜像（FlipY/FlipXY 同理）；
    /// None = 不平铺，边缘外透明（Skia 的 kDecal 对应）。
    /// </summary>
    public static (ImpellerTileMode Horizontal, ImpellerTileMode Vertical) ToTileModes(TileMode tileMode) => tileMode switch
    {
        TileMode.None => (ImpellerTileMode.kImpellerTileModeDecal, ImpellerTileMode.kImpellerTileModeDecal),
        TileMode.Tile => (ImpellerTileMode.kImpellerTileModeRepeat, ImpellerTileMode.kImpellerTileModeRepeat),
        TileMode.FlipX => (ImpellerTileMode.kImpellerTileModeMirror, ImpellerTileMode.kImpellerTileModeRepeat),
        TileMode.FlipY => (ImpellerTileMode.kImpellerTileModeRepeat, ImpellerTileMode.kImpellerTileModeMirror),
        TileMode.FlipXY => (ImpellerTileMode.kImpellerTileModeMirror, ImpellerTileMode.kImpellerTileModeMirror),
        _ => throw new ArgumentOutOfRangeException(nameof(tileMode), tileMode, null),
    };
}
