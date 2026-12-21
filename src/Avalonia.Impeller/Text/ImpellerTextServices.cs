using System;
using Avalonia;
using Avalonia.Impeller.Text;
using Avalonia.Platform;

namespace Avalonia.Impeller;

/// <summary>
///     Impeller 文本后端的装配入口（供 I4 的平台选择器 / App 接线与测试使用）。
///     Avalonia 12.1.1 的文本管线从 <see cref="AvaloniaLocator"/> 解析两个平台服务：
///     <see cref="IFontManagerImpl"/>（字体发现）与 <see cref="ITextShaperImpl"/>
///     （整形；<c>TextShaper.Current</c> 与 <c>GlyphTypeface.TextShaperTypeface</c>
///     都从这里取）。注册后 FormattedText/TextLayout 等纯托管排版栈即可完整工作。
/// </summary>
public static class ImpellerTextServices
{
    private static ImpellerFontManager? _fontManager;
    private static ImpellerTextShaper? _shaper;

    /// <summary>进程共享的字体管理器实例。</summary>
    public static ImpellerFontManager FontManager => _fontManager ??= ImpellerFontManager.Shared;

    /// <summary>进程共享的整形器实例。</summary>
    public static ImpellerTextShaper Shaper => _shaper ??= new ImpellerTextShaper();

    /// <summary>
    ///     把两个文本平台服务绑进 <see cref="AvaloniaLocator"/>（幂等——重复调用只重绑
    ///     同一组单例）。I4 的 UseImpeller() 应在平台初始化时调用一次。
    /// </summary>
    public static void Install()
    {
        var mutable = AvaloniaLocator.CurrentMutable;
        mutable.Bind<IFontManagerImpl>().ToConstant(FontManager);
        mutable.Bind<ITextShaperImpl>().ToConstant(Shaper);
    }

    /// <summary>
    ///     I1 的 <see cref="ImpellerTextHooks"/> 默认挂接（I4 装配时设
    ///     <c>renderInterface.TextHooks = ImpellerTextServices.CreateDefaultTextHooks()</c>）：
    ///     字形串工厂直转 <see cref="ImpellerGlyphRunImpl.Create"/>。
    ///     <c>GlyphRunGeometryBuilder</c> 刻意不挂——impeller.h 没有按字形 id 取轮廓的
    ///     C API，文本→几何在本后端是诚实不支持（调用时按 I1 约定抛
    ///     NotSupportedException）。
    /// </summary>
    public static ImpellerTextHooks CreateDefaultTextHooks() => new()
    {
        GlyphRunFactory = ImpellerGlyphRunImpl.Create
    };

    /// <summary>
    ///     无头宿主（测试/离屏）辅助：AppBuilder 未装配时 FontCollectionBase 需要
    ///     locator 里有 <c>IAssetLoader</c> 才能建 SystemFonts。幂等——已有绑定时不动。
    ///     正规 App 路径由 AppBuilder 注册，无需调用本方法。
    /// </summary>
    public static void EnsureHeadlessAssetLoader()
    {
        if (AvaloniaLocator.Current.GetService<Avalonia.Platform.IAssetLoader>() is not null)
            return;
        AvaloniaLocator.CurrentMutable.Bind<Avalonia.Platform.IAssetLoader>()
            .ToConstant(new Avalonia.Platform.StandardAssetLoader(typeof(ImpellerFontManager).Assembly));
    }

    /// <summary>
    ///     无头（无 AppBuilder）场景的一站式装配：Install + IAssetLoader +
    ///     <see cref="IPlatformRenderInterface"/>（I1 的 CPU 探测路径 + 文本 Hooks）。
    ///     FormattedText/TextLayout 的 Base 层排版会把 ShapedTextRun 落成
    ///     <c>GlyphRun</c>，其静态构造要 locator 里有渲染接口——没有这一步，
    ///     无头宿主第一次排版就 TypeInitializationException。幂等。
    /// </summary>
    public static void InstallHeadless()
    {
        Install();
        EnsureHeadlessAssetLoader();
        if (AvaloniaLocator.Current.GetService<Avalonia.Platform.IPlatformRenderInterface>() is not null)
            return;

        var renderInterface = new ImpellerRenderInterface(); // 探测失败→纯 CPU；文本路径无需 GPU
        renderInterface.TextHooks = CreateDefaultTextHooks();
        AvaloniaLocator.CurrentMutable.Bind<Avalonia.Platform.IPlatformRenderInterface>()
            .ToConstant(renderInterface);
    }
}
