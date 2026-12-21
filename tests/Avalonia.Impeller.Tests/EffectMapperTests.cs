using Avalonia.Impeller.Media;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// 效果/采样映射测试（Lane I2）。sigma 公式与 Avalonia.Skia 12.1.1 的
/// SkBlurRadiusToSigma 逐位对齐（decompiled 真值）；滤镜对象创建走 NImpeller
/// 原生库（无需 GPU 上下文——ImpellerImageFilter/ColorFilter 是独立原生对象），
/// 原生库加载失败时 Skip。
/// </summary>
public class EffectMapperTests
{
    [Theory]
    [InlineData(0.0, 0f)]
    [InlineData(-5.0, 0f)]
    [InlineData(1.0, 0.788675f)]
    [InlineData(10.0, 3.38675f)]
    public void BlurRadiusToSigma_MatchesSkiaFormula(double radius, float expected)
    {
        Assert.Equal(expected, EffectMapper.BlurRadiusToSigma(radius), 5);
    }

    [Fact]
    public void BlendModeMap_CoversAllAvaloniaModes_ByName()
    {
        // 名对名映射 + 关键锚点值（ImpellerBlendMode：SourceOver=3、Multiply=24、Luminosity=28）。
        Assert.Equal(ImpellerBlendMode.kImpellerBlendModeSourceOver, EffectMapper.ToImpellerBlendMode(BitmapBlendingMode.Unspecified));
        Assert.Equal(ImpellerBlendMode.kImpellerBlendModeSourceOver, EffectMapper.ToImpellerBlendMode(BitmapBlendingMode.SourceOver));
        Assert.Equal(ImpellerBlendMode.kImpellerBlendModeMultiply, EffectMapper.ToImpellerBlendMode(BitmapBlendingMode.Multiply));
        Assert.Equal(ImpellerBlendMode.kImpellerBlendModeScreen, EffectMapper.ToImpellerBlendMode(BitmapBlendingMode.Screen));
        Assert.Equal(ImpellerBlendMode.kImpellerBlendModeLuminosity, EffectMapper.ToImpellerBlendMode(BitmapBlendingMode.Luminosity));
        Assert.Equal(ImpellerBlendMode.kImpellerBlendModeXor, EffectMapper.ToImpellerBlendMode(BitmapBlendingMode.Xor));

        // 穷举：每个已定义模式都能映射且不抛。
        foreach (var mode in Enum.GetValues<BitmapBlendingMode>())
        {
            if (mode == BitmapBlendingMode.Unspecified)
            {
                continue;
            }

            _ = EffectMapper.ToImpellerBlendMode(mode);
        }
    }

    [Theory]
    [InlineData(BitmapInterpolationMode.None, ImpellerTextureSampling.kImpellerTextureSamplingNearestNeighbor)]
    [InlineData(BitmapInterpolationMode.Unspecified, ImpellerTextureSampling.kImpellerTextureSamplingLinear)]
    [InlineData(BitmapInterpolationMode.LowQuality, ImpellerTextureSampling.kImpellerTextureSamplingLinear)]
    [InlineData(BitmapInterpolationMode.MediumQuality, ImpellerTextureSampling.kImpellerTextureSamplingLinear)]
    [InlineData(BitmapInterpolationMode.HighQuality, ImpellerTextureSampling.kImpellerTextureSamplingLinear)]
    public void Sampling_TwoModeHonestDegradation(BitmapInterpolationMode mode, ImpellerTextureSampling expected)
    {
        Assert.Equal(expected, SamplingMapper.ToTextureSampling(mode));
    }

    [Theory]
    [InlineData(TileMode.None, ImpellerTileMode.kImpellerTileModeDecal, ImpellerTileMode.kImpellerTileModeDecal)]
    [InlineData(TileMode.Tile, ImpellerTileMode.kImpellerTileModeRepeat, ImpellerTileMode.kImpellerTileModeRepeat)]
    [InlineData(TileMode.FlipX, ImpellerTileMode.kImpellerTileModeMirror, ImpellerTileMode.kImpellerTileModeRepeat)]
    [InlineData(TileMode.FlipY, ImpellerTileMode.kImpellerTileModeRepeat, ImpellerTileMode.kImpellerTileModeMirror)]
    [InlineData(TileMode.FlipXY, ImpellerTileMode.kImpellerTileModeMirror, ImpellerTileMode.kImpellerTileModeMirror)]
    public void TileModes_AreAxisIndependent(TileMode mode, ImpellerTileMode horizontal, ImpellerTileMode vertical)
    {
        var (h, v) = SamplingMapper.ToTileModes(mode);
        Assert.Equal(horizontal, h);
        Assert.Equal(vertical, v);
    }

    [Fact]
    public void BlurFilter_ZeroRadiusIsIdentity_NonZeroCreatesNativeFilter()
    {
        Assert.Null(TryNative(() => EffectMapper.TryCreateBlur(new ImmutableBlurEffect(0))));
        var filter = TryNative(() => EffectMapper.TryCreateBlur(new ImmutableBlurEffect(5)));
        // 原生库不可用时 TryNative 已 Skip；走到这里 filter 必须真的建出来。
        Assert.NotNull(filter);
        using var _ = filter;
    }

    [Fact]
    public void CreateBlurFilter_R1BoxShadowHelper_MatchesIBlurEffectPath()
    {
        // [R1] BoxShadow.Blur 不是 IBlurEffect——CreateBlurFilter 是给 DrawRectangle
        // 阴影路径的同一公式入口。radius<=0 恒等（null），正值创建原生滤镜。
        Assert.Null(TryNative(() => EffectMapper.CreateBlurFilter(0)));
        Assert.Null(TryNative(() => EffectMapper.CreateBlurFilter(-3)));
        var filter = TryNative(() => EffectMapper.CreateBlurFilter(5));
        // 原生库可用时（TryNative 不可用会 Skip）工厂不得静默返回 null——
        // 此前 `if (filter is null) return;` 让"创建失败"也是绿灯。
        Assert.NotNull(filter);
        using var _ = filter;
    }

    [Fact]
    public void DropShadow_ComponentsCreate()
    {
        var shadow = new ImmutableDropShadowEffect(315, 5, 8, Color.FromRgb(10, 20, 30), 0.5);
        var geometry = TryNative(() => EffectMapper.TryCreateDropShadowGeometry(shadow));
        // 原生可用时两个组件都必须真的建出来（silent return 会掩盖回归）。
        Assert.NotNull(geometry);
        using var _ = geometry;
        var tint = TryNative(() => EffectMapper.CreateDropShadowTint(shadow, 1.0));
        Assert.NotNull(tint);
        using var __ = tint;
    }

    /// <summary>原生对象工厂的 Skip 门：NImpeller.Native 加载失败时安静跳过。</summary>
    private static T? TryNative<T>(Func<T?> factory)
        where T : class
    {
        try
        {
            return factory();
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException)
        {
            Assert.Skip($"NImpeller 原生库不可用：{ex.GetType().Name}");
            return null;
        }
    }
}
