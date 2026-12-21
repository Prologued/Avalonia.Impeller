using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Impeller.Text;
using NImpeller;

namespace Avalonia.Impeller.Platform;

/// <summary>
///     <see cref="IDrawingContextImpl"/> 的文本分部（Lane I3）。
///     接口成员 <c>DrawGlyphRun</c> 由 I1 的核心分部声明并转发到
///     <see cref="GlyphRunHook"/>；本分部在 <c>OnAfterConstruct</c> 里挂接它。
///     impeller.h 的文本绘制入口实测为
///     <c>ImpellerDisplayListBuilderDrawParagraph</c>（DisplayListBuilder 上唯一
///     的段落/文本绘制调用；托管侧 <see cref="ImpellerDisplayListBuilder.DrawParagraph"/>，
///     无 paint 参数——颜色经 ParagraphStyle.SetForeground 烘进段落）。SDK 没有
///     按字形 id 的绘制入口；段落重建与颜色缓存见
///     <see cref="ImpellerGlyphRunImpl.GetOrCreateParagraph"/>。
///     12.1.1 的 IDrawingContextImpl 已无 DrawFormattedText（FormattedText 在
///     Base 层自行分解为 glyph run），本分部无需对应成员。
/// </summary>
public partial class ImpellerDrawingContextImpl
{
    /// <summary>
    ///     绘制目标解析（Images 与 Text 分部共用的链条）：
    ///     PushEffect 的嵌套视图优先，其次 I1 核心分部的 <c>_builder</c>。
    ///     文本绘制走这里，DropShadow/Blur 效果期间的字形串才会录进效果层。
    /// </summary>
    internal ImpellerDisplayListBuilder Builder => InternalBuilder ?? _builder;

    partial void OnAfterConstruct()
    {
        GlyphRunHook = DrawGlyphRunCore;
    }

    private void DrawGlyphRunCore(IBrush? foreground, IGlyphRunImpl glyphRun)
    {
        if (glyphRun is null)
            return;

        if (glyphRun is not ImpellerGlyphRunImpl run)
            throw new NotSupportedException(
                $"Impeller 后端只绘制自己的字形运行实现（收到 {glyphRun.GetType().FullName}）。");

        NoteColorFontBoundaryOnce(run);

        var color = ToImpellerColor(foreground);
        ImpellerColorSource? source = null;
        string? gradientKey = null;
        if (foreground is IGradientBrush gradient)
        {
            // 渐变文字（2026-11-19）：渐变经 ColorSource 烘进 ParagraphStyle 前景
            // （paint.SetColorSource——与 DrawingContext 填充同一套 Paint 装配）。
            // 解析坐标系对齐 Skia：其 DrawGlyphRun 用 glyphRun.Bounds 解析渐变
            // （decompiled 真值 CreatePaint(_fillPaint, foreground, glyphRun.Bounds)），
            // 而 Skia GlyphRunImpl.Bounds **含 BaselineOrigin**；本后端的行盒近似
            // 不含 → 平移到基线原点后再交给 PaintMapper（换算见 TextForegroundBounds）。
            //
            // [RenderParity 2026-11-21] 不透明度单次落点：整份
            // gradient.Opacity × _opacity 烘进停止点（MapGradientStops），前景色
            // 取全不透明白——此前 stops 与 paint 各带一份 gradient.Opacity，段落
            // 若按 paint alpha 调制着色源就是双重折减（ApplyCommon 同款修正）。
            source = PaintMapper.TryCreateColorSource(
                gradient, TextForegroundBounds(run), gradient.Opacity * _opacity);
            if (source is not null)
            {
                gradientKey = PaintMapper.GradientFingerprint(gradient);
                color = PaintMapper.ToImpellerColor(Avalonia.Media.Colors.White);
            }
            // source == null（无停止点等）：落到 ToImpellerColor 的代表色回退（诚实限制）。
        }
        else if (foreground is IImageBrush imageBrush)
        {
            // 位图刷文字（车道 A-4，2026-11-20）：与渐变前景同一条 SetForeground
            // 装配（Skia 支持 tile-brush 文字——已知差异，此处补齐）。需要 GPU
            // context（纹理上传）：Text 分部此前没有 context 缝隙，这里从 Images
            // 分部的 InternalContext 引（窗口路径构造 DrawingContext 时接线；
            // 纯 DL 记录路径为 null → 黑字回退 + 点名诊断，与渐变文字出现前的
            // 行为一致、绝不崩渲染循环）。
            if (InternalContext is { } textContext
                && (source = PaintMapper.TryCreateImageBrushColorSource(
                        imageBrush, TextForegroundBounds(run), textContext)) is not null)
            {
                gradientKey = PaintMapper.GradientFingerprint(imageBrush);
                color = PaintMapper.ToImpellerColor(Avalonia.Media.Colors.White, imageBrush.Opacity * _opacity);
            }
            else if (InternalContext is null)
            {
                NoteOnce("image-brush:text-no-context",
                    "ImageBrush text foreground needs a GPU context (no window on this drawing path) " +
                    "→ black fallback (Skia paints tile-brush text; known difference)");
            }
            else
            {
                NoteOnce("image-brush:text-unusable",
                    "ImageBrush text foreground could not be assembled (unresolvable/foreign source or native refused) " +
                    "→ black fallback");
            }
        }

        try
        {
            var (paragraph, dx, dy) = run.GetOrCreateParagraph(color, source, gradientKey);
            Builder.DrawParagraph(
                paragraph,
                new ImpellerPoint
                {
                    X = (float)(run.BaselineOrigin.X + dx),
                    Y = (float)(run.BaselineOrigin.Y + dy)
                });
        }
        finally
        {
            // 段落在 SetForeground 处按值拷贝 Paint 并保留着色源的 native 引用
            // （同 PushEffect/SaveLayer 对滤镜的注释）；本侧包装用完即放。
            source?.Dispose();
        }
    }

    /// <summary>位图刷/渐变文字前景的解析坐标系：Skia 用 glyphRun.Bounds
    /// （含 BaselineOrigin）；本后端的行盒近似不含 → 平移到基线原点。
    /// 与渐变分支同一换算，抽出共用（车道 A-4）。</summary>
    private static Rect TextForegroundBounds(ImpellerGlyphRunImpl run)
        => run.Bounds.Translate(new Vector(run.BaselineOrigin.X, run.BaselineOrigin.Y));

    /// <summary>
    ///     [RenderParity 2026-11-21] 彩色字（emoji/COLR）路径的**显式声明**
    ///     （任务第 4 项：做不到就明说，不装作支持）。绘制走的
    ///     <c>ImpellerDisplayListBuilder.DrawParagraph</c> 没有彩色字形开关，
    ///     字形着色由 Impeller 段落引擎自行决定（COLRv0/v1 走引擎的彩色
    ///     raster，或按平台字体回退成单色）——本后端既检测不到也伪造不了。
    ///     这里能做且只做一件事：解析字形串所用字体里**真的存在**彩色表
    ///     （COLR/CBDT/sbix/SVG）时，往 ProbeLog 记一条一次性边界声明，
    ///     让"emoji 颜色不对"的排查第一眼能看到这是声明过的引擎委托，
    ///     而不是默默吞掉的回归。表目录读取用 ImpellerFontTableReader
    ///     （只读共用工具，无额外文件改动）。每个 typeface 只扫一次
    ///     （引用记账，进程级字体缓存下无泄漏放大）；命中后全局短路。
    /// </summary>
    private static volatile bool _colorFontBoundaryNoted;

    private static readonly object ColorFontScanLock = new();

    private static readonly System.Collections.Generic.HashSet<ImpellerPlatformTypeface> ScannedColorFontTypefaces =
        new();

    private static unsafe void NoteColorFontBoundaryOnce(ImpellerGlyphRunImpl run)
    {
        if (_colorFontBoundaryNoted)
            return;

        try
        {
            if (run.GlyphTypeface.PlatformTypeface is not ImpellerPlatformTypeface platform)
                return;

            lock (ColorFontScanLock)
            {
                if (_colorFontBoundaryNoted || !ScannedColorFontTypefaces.Add(platform))
                    return;

                var data = platform.FontData;
                var tags = stackalloc uint[4]
                {
                    0x434F4C52u, // 'COLR'
                    0x43424454u, // 'CBDT'
                    0x73626978u, // 'sbix'
                    0x53564720u, // 'SVG '
                };
                string? found = null;
                for (var i = 0; i < 4 && found is null; i++)
                {
                    if (ImpellerFontTableReader.TryFindTable(data, tags[i], out _))
                    {
                        found = tags[i] switch
                        {
                            0x434F4C52u => "COLR",
                            0x43424454u => "CBDT",
                            0x73626978u => "sbix",
                            _ => "SVG ",
                        };
                    }
                }

                if (found is not null)
                {
                    NoteOnce("color-font-boundary",
                        $"typeface '{platform.FamilyName}' carries a {found} color-glyph table; emoji/colored-glyph " +
                        "fidelity is delegated to the Impeller paragraph engine (no C-SDK switch, no CPU-side fallback) " +
                        "— declared boundary, not a silent regression. Skia renders COLR/CBDT natively; compare on the real machine");
                    _colorFontBoundaryNoted = true;
                }
            }
        }
        catch (Exception)
        {
            // 表目录读取失败不进渲染循环（声明尽力而为，绝不让文本绘制抛）。
            _colorFontBoundaryNoted = true;
        }
    }

    /// <summary>
    ///     画刷→Impeller 颜色：SolidColorBrush 走 I1 的 <see cref="PaintMapper"/>
    ///     （含 brush.Opacity 与当前累计不透明度——[R1] PushOpacity 改为 Skia 同款
    ///     代数式后，层不再兜底文本不透明度，必须在这里乘）。
    ///     渐变前景的**回退路径**：着色源造不出（无停止点等）时退化为停止点代表色
    ///     （按 Offset 加权平均，[R1] 起不再是无脑黑）。渐变与位图刷（车道 A-4）
    ///     的正路都在 <see cref="DrawGlyphRunCore"/> 里经 ColorSource 烘进段落前景；
    ///     位图刷**无 GPU context**（纯 DL 记录路径，窗口未建）时落进这里 →
    ///     黑字回退 + 一次性诊断（image-brush:text-no-context）。
    /// </summary>
    /// <summary>双参重载：描边/清零场景直接用颜色 + 不透明度（与
    /// <see cref="PaintMapper.ToImpellerColor(Avalonia.Media.Color, double)"/> 同义，
    /// 保留本类已有的短名调用点）。</summary>
    private static ImpellerColor ToImpellerColor(Avalonia.Media.Color color, double opacity) =>
        PaintMapper.ToImpellerColor(color, opacity);

    private ImpellerColor ToImpellerColor(IBrush? brush)
    {
        if (brush is ISolidColorBrush solid)
            return PaintMapper.ToImpellerColor(solid.Color, solid.Opacity * _opacity);

        if (brush is IGradientBrush gradient)
            return PaintMapper.ToImpellerColor(PaintMapper.RepresentativeColor(gradient), gradient.Opacity * _opacity);

        return PaintMapper.ToImpellerColor(Avalonia.Media.Colors.Black, _opacity);
    }
}
