using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Impeller.Media;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Platform;

/// <summary>
/// Avalonia IBrush/IPen → NImpeller ImpellerPaint(+ImpellerColorSource) 的纯映射。
/// 无状态、无副作用；不持有 GPU 资源（渐变的 ColorSource 与 Paint 由调用方
/// Dispose——DrawingContext 每次绘制前申请、绘制后立即释放）。
/// <para>
/// 支持面（I1 核心 + R1 增补 + P1-6 位图刷）：SolidColorBrush / 线性·径向·锥形(sweep)
/// 渐变（含 SpreadMethod→TileMode、RelativePoint 按绘制目标 Rect 解析、brush.Transform
/// 作为渐变变换）；**ImageBrush**（P1-6，2026-11-18——位图经纹理上传包装成
/// <c>CreateImageColorSource</c>，见 <see cref="TryCreateImageColorSource"/>）；
/// stroke 的宽度/帽/角/miter。虚线：impeller C API 没有路径描边 dash 效果
/// （只有 DrawDashedLine 的单一 on/off），两段式 [on,off]×零相位的直线特例走
/// 原生快路径（长度按 Skia 语义乘笔宽）；其余形态由 DrawingContext 的
/// DashWalker 分段降级（不再抛 NSE——Fluent/DashStudio 大量虚线 Pen）。
/// </para>
/// <para>诚实边界（RenderParity 车道 2026-11-21 后）：brush 的 <c>TransformOrigin</c> 已按
/// Skia 同式映射（<c>T(-o)·M·T(o)</c>，o 按绘制目标 bounds 解析，见
/// <see cref="CalculateBrushTransform"/>——默认 (0,0) 时与旧的"直接 M"逐字节
/// 一致）。画刷不透明度乘进颜色 alpha。ImageBrush 的 Stretch（含
/// Uniform/UniformToFill）/AlignmentX·Y/SourceRect/DestinationRect 已全部
/// 矩阵化（<see cref="CalculateTileBrushMatrix"/>，Skia 参照其 TileBrush
/// tokenize 语义），TileMode 走原生两个方向的 Repeat/Mirror/Decal。
/// <see cref="RadialGradientBrush"/> 的各向异性半径（rx≠ry → radius=rx +
/// y 缩放局部矩阵）与 GradientOrigin 焦点（≠中心 → 两点锥形，
/// <see cref="ResolveRadialGeometry"/>）自本车道起与 Skia 对齐——旧实现
/// "max(rx,ry) 圆 + 无视焦点"是能力缺失而非 C API 边界（NImpeller 3.50.0.1
/// 实有 CreateConicalGradientNew）。仍未映射的刷子族（VisualBrush 等）
/// 返回 null paint（跳过绘制 + 一次性诊断），绝不 InvalidCast 崩渲染循环、
/// 也绝不换成错误颜色假装配。</para>
/// </summary>
public static class PaintMapper
{
    /// <summary>填充画刷 → 画笔；返回 null 表示“无可视填充”（brush 为 null、
    /// 透明或 0 不透明度，或刷子族未被本后端映射）——调用方据此跳过绘制调用。
    /// 无 GPU context 的重载：位图刷（ImageBrush）会按"未映射"诚实跳过。</summary>
    public static ImpellerPaint? TryCreateFill(IBrush? brush, double opacity, Rect bounds)
        => TryCreateFill(brush, opacity, bounds, context: null);

    /// <summary>带 GPU context 的填充映射（位图刷需要；P1-6）。</summary>
    public static ImpellerPaint? TryCreateFill(IBrush? brush, double opacity, Rect bounds,
        ImpellerContext? context)
    {
        if (brush is null || !IsVisible(brush, opacity))
            return null;

        var paint = ImpellerPaint.New();
        if (!ApplyCommon(paint, brush, opacity, bounds, context))
        {
            paint.Dispose();
            return null; // 未映射刷子族：诚实跳过（一次性诊断见 NoteUnsupportedBrush）。
        }
        return paint;
    }

    /// <summary>描边笔 → 画笔；null 表示“无可视描边”。虚线抛
    /// NotSupportedException——单笔路径画不了虚线；调用方（DrawingContext）
    /// 必须先查 <see cref="HasUnsupportedDash"/> 并走分段降级。</summary>
    public static ImpellerPaint? TryCreateStroke(IPen? pen, double opacity, Rect bounds)
        => TryCreateStroke(pen, opacity, bounds, context: null);

    /// <summary>带 GPU context 的描边映射（位图刷需要；P1-6）。</summary>
    public static ImpellerPaint? TryCreateStroke(IPen? pen, double opacity, Rect bounds,
        ImpellerContext? context)
    {
        if (pen is null || pen.Thickness <= 0 || !IsVisible(pen.Brush, opacity))
            return null;

        if (HasUnsupportedDash(pen))
            throw new NotSupportedException(
                "Impeller C API 没有路径描边虚线（仅 DrawDashedLine 的单一 on/off）。" +
                "调用方应先查 HasUnsupportedDash 并走 DrawingContext 的分段降级路径。");

        var paint = ImpellerPaint.New();
        paint.SetDrawStyle(ImpellerDrawStyle.kImpellerDrawStyleStroke);
        paint.SetStrokeWidth((float)pen.Thickness);
        paint.SetStrokeCap(MapCap(pen.LineCap));
        paint.SetStrokeJoin(MapJoin(pen.LineJoin));
        paint.SetStrokeMiter((float)pen.MiterLimit);
        if (!ApplyCommon(paint, pen.Brush!, opacity, bounds, context))
        {
            paint.Dispose();
            return null;
        }
        return paint;
    }

    /// <summary>两段式 [on, off] 虚线参数（DrawLine 原生快路径用）。
    /// [R1] Skia 对齐：长度乘笔宽；相位非 0 不走快路径（DashDashedLine 无
    /// phase 参数）→ 由分段降级承担。不满足时返回 null。</summary>
    public static (float On, float Off)? TryGetSimpleDash(IPen? pen)
    {
        var style = pen?.DashStyle;
        if (style is null)
            return null;
        var dashes = style.Dashes;
        if (dashes is not { Count: 2 })
            return null;
        if (style.Offset != 0)
            return null;
        var on = dashes[0] * pen!.Thickness;
        var off = dashes[1] * pen.Thickness;
        if (on <= 0 || off <= 0)
            return null;
        return ((float)on, (float)off);
    }

    /// <summary>pen 的 dash 是否是“单笔路径画不了”的形态（一切非空 Dashes；
    /// 直线两段式特例由 TryGetSimpleDash 单独识别）。</summary>
    public static bool HasUnsupportedDash(IPen? pen) => pen?.DashStyle?.Dashes is { Count: > 0 };

    /// <summary>
    /// 公共装配：纯色 SetColor 快路径；渐变 SetColorSource；位图刷（P1-6）
    /// 包装成图像着色源。返回 false 表示刷子族未映射（调用方丢弃 paint 并跳过绘制）。
    /// <para>
    /// [RenderParity 2026-11-21] 渐变不透明度的**单次**落点：整份
    /// <c>brush.Opacity × opacity</c> 烘进停止点颜色 alpha，paint.color 取
    /// 全不透明白色。此前停止点带 gradient.Opacity **并且** paint 带同一份
    /// alpha（若 Impeller 按 Skia 语义用 paint alpha 调制着色源，就是双重
    /// 折减；若不调制，PushOpacity 的累计不透明度则整段丢失）——两种引擎
    /// 语义下各错一半。烘进停止点 + alpha=1 在两种语义下都恰好一次：
    /// 调制 → stops × 1.0；不调制 → stops 原样。Skia 参照
    /// （Avalonia.Skia ConfigureGradientBrush）：停止点原色，paint alpha 承载
    /// 全部不透明度——纯 Skia 语义下我们的 stops×1 与之逐位一致。
    /// </para>
    /// </summary>
    private static bool ApplyCommon(ImpellerPaint paint, IBrush brush, double opacity, Rect bounds,
        ImpellerContext? context)
    {
        if (brush is ISolidColorBrush solid)
        {
            paint.SetColor(ToImpellerColor(solid.Color, solid.Opacity * opacity));
            return true;
        }

        // P1-6：位图刷走图像着色源（此前落在 default 分支 → 整类静默不画）。
        // 放在渐变之前：IImageBrush 与 ITileBrush 都不与渐变重叠，顺序无关，
        // 但先判位图刷能让诊断点名更准。
        if (brush is IImageBrush imageBrush)
            return TryApplyImageBrush(paint, imageBrush, opacity, bounds, context);

        var source = TryCreateColorSource(brush, bounds, brush.Opacity * opacity);
        if (source is not null)
        {
            paint.SetColor(ToImpellerColor(Colors.White));
            paint.SetColorSource(source);
            return true;
        }

        NoteUnsupportedBrush(brush);
        return false;
    }

    /// <summary>
    /// 位图刷 → 图像着色源（P1-6，2026-11-18；车道 A 2026-11-20 矩阵化）。诚实边界：
    ///  - 需要 GPU context（纹理上传）；没有时一次性诊断并跳过（不静默画错）。
    ///  - 只接受本后端位图（<see cref="ImpellerBitmapBase"/>）；跨后端位图
    ///    （Skia 装载的）与无法取得源的情况分别诊断后跳过。
    ///  - Stretch（None/Fill/Uniform/UniformToFill）、AlignmentX/Y、SourceRect、
    ///    DestinationRect 全部经 <see cref="CalculateTileBrushMatrix"/> 映射
    ///    （Skia 参照：Avalonia.Skia 对 TileBrush 走 tokenize 成 src/dst 矩形对，
    ///    我们的着色源等价折叠为单条 local 矩阵——对齐/裁剪/等比缩放语义一致）。
    ///    原先的 "Fill 近似 + 一次性诊断" 已删除（车道 A-2）。
    /// </summary>
    internal static bool TryApplyImageBrush(ImpellerPaint paint, IImageBrush brush, double opacity,
        Rect bounds, ImpellerContext? context)
    {
        if (brush.Source is null)
        {
            // Skia 语义：无源位图的 ImageBrush 画透明。跳过绘制 = 同一视觉结果。
            ImpellerDrawingContextImpl.NoteOnce("image-brush:no-source",
                "ImageBrush with null Source → nothing drawn (Skia paints transparent)");
            return false;
        }

        if (context is null)
        {
            ImpellerDrawingContextImpl.NoteOnce("image-brush:no-context",
                "ImageBrush needs a GPU context for texture upload; none available on this drawing path → skipped");
            return false;
        }

        var bitmap = TryResolveImageBrushBitmap(brush.Source);
        if (bitmap is null)
        {
            ImpellerDrawingContextImpl.NoteOnce("image-brush:unresolvable",
                $"ImageBrush source ({brush.Source.GetType().Name}) does not expose a bitmap to this backend → skipped " +
                "(Avalonia's IImageBrushSource.Bitmap is internal; only Avalonia.Skia can read it directly)");
            return false;
        }

        if (bitmap is not ImpellerBitmapBase impellerBitmap)
        {
            ImpellerDrawingContextImpl.NoteOnce("image-brush:foreign-bitmap",
                $"ImageBrush wraps a {bitmap.GetType().Name} (not an Avalonia.Impeller bitmap) → skipped " +
                "(cross-backend bitmap sharing is unsupported; Skia rejects the reverse direction too)");
            return false;
        }

        var colorSource = CreateImageColorSourceForTileBrush(impellerBitmap, brush, bounds, context);
        if (colorSource is null)
        {
            ImpellerDrawingContextImpl.NoteOnce("image-brush:color-source-null",
                "CreateImageColorSource returned null (native refused) → ImageBrush skipped");
            return false;
        }

        paint.SetColor(ToImpellerColor(Colors.White, brush.Opacity * opacity));
        paint.SetColorSource(colorSource);
        return true;
    }

    /// <summary>
    /// TileBrush 局部矩阵（车道 A-2，2026-11-20）：把用户空间映射到源位图像素
    /// 空间，一次表达 Stretch + Alignment + SourceRect + DestinationRect 的全部
    /// 语义。Skia 参照（Avalonia.Skia 12.1.1 对 TileBrush 的 tokenize：源矩形/
    /// 目标矩形/等比缩放/对齐偏移逐项计算，然后逐 tile 采样；此处折叠为单条
    /// 着色源矩阵，Decal 平铺模式下 bounds 外无采样 → 与"越界透明"一致）：
    /// <code>
    ///   map = T(-(dst.X + offX), -(dst.Y + offY)) * S(1/vx, 1/vy) * T(src.X, src.Y)
    ///   v = 视觉缩放（dest 像素 / src 像素）：Fill 独立 xy；None=1；
    ///       Uniform=min；UniformToFill=max（超出的部分被 bounds 裁掉）
    ///   off = 对齐偏移（Left/Top=0，Center=半余量，Right/Bottom=全余量，
    ///         余量 = dst 尺寸 − 视觉尺寸，UniformToFill 下为负=两侧裁切）
    /// </code>
    /// 默认形态（Fill + Center + 两 Rect 均全幅）下与 P1-6 的旧公式
    /// <c>T(-bounds.X,-bounds.Y)·S(bw/boundsW, bh/boundsH)</c> 逐字节一致（回归位）。
    /// </summary>
    internal static Matrix CalculateTileBrushMatrix(
        Stretch stretch, AlignmentX alignmentX, AlignmentY alignmentY, Rect sourceRect, Rect destRect)
    {
        var sw = sourceRect.Width <= 0 ? 1 : sourceRect.Width;
        var sh = sourceRect.Height <= 0 ? 1 : sourceRect.Height;
        var dw = destRect.Width;
        var dh = destRect.Height;

        // 视觉缩放 v（dest 像素每 src 像素）；映射系数（src 像素每 dest 像素）= 1/v。
        double vx, vy;
        switch (stretch)
        {
            case Stretch.None:
                vx = vy = 1;
                break;
            case Stretch.Uniform:
                vx = vy = Math.Min(dw / sw, dh / sh);
                break;
            case Stretch.UniformToFill:
                vx = vy = Math.Max(dw / sw, dh / sh);
                break;
            default: // Fill（Avalonia 默认）
                vx = dw / sw;
                vy = dh / sh;
                break;
        }

        var visualW = sw * vx;
        var visualH = sh * vy;
        var offsetX = alignmentX switch
        {
            AlignmentX.Left => 0,
            AlignmentX.Right => dw - visualW,
            _ => (dw - visualW) / 2,
        };
        var offsetY = alignmentY switch
        {
            AlignmentY.Top => 0,
            AlignmentY.Bottom => dh - visualH,
            _ => (dh - visualH) / 2,
        };

        return Matrix.CreateTranslation(-(destRect.X + offsetX), -(destRect.Y + offsetY))
             * Matrix.CreateScale(1 / vx, 1 / vy)
             * Matrix.CreateTranslation(sourceRect.X, sourceRect.Y);
    }

    /// <summary>核心装配：TileBrush 矩阵 → 图像着色源（A-2 填充与 A-4 文本前景共用）。</summary>
    private static ImpellerColorSource? CreateImageColorSourceForTileBrush(
        ImpellerBitmapBase bitmap, IImageBrush brush, Rect bounds, ImpellerContext context)
    {
        var bitmapSize = new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        // SourceRect 相对单位相对**源位图尺寸**；DestinationRect 相对单位相对**绘制目标**。
        var sourceRect = brush.SourceRect.ToPixels(bitmapSize);
        var destRect = brush.DestinationRect.ToPixels(bounds);
        var local = CalculateTileBrushMatrix(
            brush.Stretch, brush.AlignmentX, brush.AlignmentY, sourceRect, destRect);

        var sampling = SamplingMapper.ToTextureSampling(BitmapInterpolationMode.HighQuality);
        return ImpellerDrawingContextImpl.CreateImageColorSource(
            bitmap, context, brush.TileMode, sampling, ImpellerMatrixMapper.ToImpeller(local));
    }

    /// <summary>
    /// A-4（2026-11-20）文本前景入口：位图刷 → 着色源一步到位（解析 + TileBrush
    /// 矩阵 + CreateImageColorSource）。返回 null = 不可用（无源/无 context/不可
    /// 解析/跨后端/native 拒绝——细分诊断归填充路径 TryApplyImageBrush，文本路径
    /// 对 null 只发一条综合诊断，见 Text 分部）。
    /// </summary>
    internal static ImpellerColorSource? TryCreateImageBrushColorSource(
        IImageBrush brush, Rect bounds, ImpellerContext? context)
    {
        if (brush.Source is null || context is null)
            return null;
        if (TryResolveImageBrushBitmap(brush.Source) is not ImpellerBitmapBase bitmap)
            return null;
        return CreateImageColorSourceForTileBrush(bitmap, brush, bounds, context);
    }

    /// <summary>
    /// 从 <see cref="IImageBrushSource"/> 取内部位图。Avalonia 12.1.1 的
    /// <c>IImageBrushSource.Bitmap</c> 是 **internal** 成员且被 Bitmap 类
    /// **显式实现**（IL 里是私有的 <c>Avalonia.Media.IImageBrushSource.get_Bitmap</c>），
    /// 所以在具体类型上 GetProperty("Bitmap") 找不到——必须从**接口类型**
    /// 取 PropertyInfo 再对实例调用（接口分派会落到显式实现）。
    /// <para>
    /// 任何失败都返回 null 并让调用方按"不可解析"诊断——绝不抛进渲染循环。
    /// PropertyInfo 按接口/实现类型缓存（查找不便宜，类型只有寥寥几个）。
    /// </para>
    /// </summary>
    private static IBitmapImpl? TryResolveImageBrushBitmap(IImageBrushSource source)
    {
        try
        {
            var bitmapProperty = BitmapPropertyCache.GetOrAdd(
                source.GetType(),
                static _ => typeof(IImageBrushSource).GetProperty(
                    "Bitmap",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic));
            var reference = bitmapProperty?.GetValue(source);
            if (reference is null)
                return null;

            // IRef<IBitmapImpl>.Item（同样 internal；具体 Ref<T> 类是公有 getter）。
            var itemProperty = ItemPropertyCache.GetOrAdd(
                reference.GetType(),
                static type => type.GetProperty(
                    "Item",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic));
            return itemProperty?.GetValue(reference) as IBitmapImpl;
        }
        catch (Exception)
        {
            return null; // 反射失败按"不可解析"处理（诊断由调用方发）。
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo?>
        BitmapPropertyCache = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo?>
        ItemPropertyCache = new();

    /// <summary>测试接缝：让 headless 用例能断言位图解析真的通（P1-6）。</summary>
    internal static IBitmapImpl? ResolveImageBrushBitmapForTests(IImageBrushSource source) =>
        TryResolveImageBrushBitmap(source);

    private static void NoteUnsupportedBrush(IBrush brush) =>
        ImpellerDrawingContextImpl.NoteOnce(
            "unmapped-brush:" + brush.GetType().Name,
            $"brush kind not mapped in Impeller backend → fill/stroke skipped honestly ({brush.GetType().FullName}; ImageBrush/TileBrush shader mapping pending)");

    private static bool IsVisible(IBrush? brush, double opacity)
    {
        if (brush is null || brush.Opacity * opacity <= 0)
            return false;
        if (brush is ISolidColorBrush solid && solid.Color.A == 0)
            return false;
        return true;
    }

    /// <summary>Avalonia Color（0..255 非预乘）→ ImpellerColor（浮点非预乘，sRGB）。</summary>
    public static ImpellerColor ToImpellerColor(Color c, double opacity = 1.0)
    {
        var a = Math.Clamp(c.A / 255.0 * opacity, 0.0, 1.0);
        return new ImpellerColor
        {
            Red = c.R / 255f,
            Green = c.G / 255f,
            Blue = c.B / 255f,
            Alpha = (float)a,
            Color_space = ImpellerColorSpace.kImpellerColorSpaceSRGB,
        };
    }

    /// <summary>
    /// 渐变停止点的代表色：按 Offset 区间加权平均（单点/等距时即算术平均）。
    /// 用途：文本前景等「只吃纯色」的路径拿一个诚实的近似，而不是无脑黑
    /// （[R1] 前黑字会在浅色渐变上静默画错）。
    /// </summary>
    public static Color RepresentativeColor(IGradientBrush gradient)
    {
        if (gradient.GradientStops is not { Count: > 0 } stops)
            return Colors.Black;

        var ordered = stops.OrderBy(s => s.Offset).ToList();
        if (ordered.Count == 1)
            return ordered[0].Color;

        double r = 0, g = 0, b = 0, a = 0, weight = 0;
        for (var i = 1; i < ordered.Count; i++)
        {
            var span = Math.Max(0, ordered[i].Offset - ordered[i - 1].Offset);
            var c1 = ordered[i].Color;
            var c0 = ordered[i - 1].Color;
            r += (c1.R + c0.R) / 2.0 * span;
            g += (c1.G + c0.G) / 2.0 * span;
            b += (c1.B + c0.B) / 2.0 * span;
            a += (c1.A + c0.A) / 2.0 * span;
            weight += span;
        }

        if (weight <= 0)
        {
            // 全部停止点同 Offset：取首末平均。
            var c1 = ordered[0].Color;
            var c0 = ordered[^1].Color;
            return Color.FromArgb(
                (byte)((c1.A + c0.A) / 2), (byte)((c1.R + c0.R) / 2),
                (byte)((c1.G + c0.G) / 2), (byte)((c1.B + c0.B) / 2));
        }

        return Color.FromArgb((byte)Math.Round(a / weight), (byte)Math.Round(r / weight),
            (byte)Math.Round(g / weight), (byte)Math.Round(b / weight));
    }

    /// <summary>
    ///     渐变刷与位图刷的**内容指纹**（2026-11-19 渐变文字批次；车道 A 2026-11-20
    ///     扩位图刷 + TransformOrigin）：把影响 <see cref="TryCreateColorSource"/> /
    ///     <see cref="TryCreateImageBrushColorSource"/> 输出的全部输入拼成一条稳定
    ///     字符串，作为文本段落缓存的重建判据（<see cref="Text.ImpellerGlyphRunImpl"/>）。
    ///     同内容的不同实例 → 相同指纹（不白重建）；任何影响几何/颜色的改动 →
    ///     不同指纹（绝不留陈旧段落）。纯色与未映射刷返回 null（固态走颜色判据即可）。
    ///     <para>
    ///     刻意**不**纳入的输入：无——RenderParity 车道（2026-11-21）起
    ///     RadialGradientBrush.GradientOrigin **参与映射**（焦点两点锥形，见
    ///     <see cref="ResolveRadialGeometry"/>），因此**必须**进指纹；此前
    ///     "C API 无焦点参数，改它不改绘制结果"的豁免随能力落地而作废，
    ///     不纳它会漏真变化（改焦点不重建段落 = 陈旧渐变文字）。
    ///     指纹必须与映射的输入逐项对齐：多了
    ///     会在"无视觉变化"时白重建，少了会漏真变化。brush.TransformOrigin 自
    ///     车道 A-5 起参与映射（T(-o)·M·T(o)），同样必须进指纹；位图刷的
    ///     bounds 不进键（由 run 派生，与渐变同理由），位图身份用解析出的
    ///     ImpellerBitmapBase 引用（RuntimeHelpers.GetHashCode，per-instance 稳定）
    ///     + Version（帧解锁换版 → 纹理重传 → 必须重建段落）。
    ///     格式全程 InvariantCulture（"R" 往返串）：缓存键不能随线程区域设置漂移。
    ///     </para>
    /// </summary>
    public static string? GradientFingerprint(IBrush? brush)
    {
        // 位图刷（车道 A-4）：独立于渐变族的指纹形状（前缀 "I|"）。
        if (brush is IImageBrush imageBrush)
            return ImageBrushFingerprint(imageBrush);

        switch (brush)
        {
            case ILinearGradientBrush:
            case IRadialGradientBrush:
            case IConicGradientBrush:
                break;
            default:
                return null; // 非渐变/位图族：无指纹（固态/未映射刷走各自既有路径）。
        }

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder(96);
        void Num(double v) => sb.Append(v.ToString("R", inv)).Append(',');
        void Pt(in RelativePoint p)
        {
            sb.Append((int)p.Unit).Append(':');
            Num(p.Point.X);
            Num(p.Point.Y);
        }

        switch (brush)
        {
            case ILinearGradientBrush linear:
                sb.Append("L|");
                Pt(linear.StartPoint);
                sb.Append('|');
                Pt(linear.EndPoint);
                sb.Append('|');
                break;
            case IRadialGradientBrush radial:
                sb.Append("R|");
                Pt(radial.Center);
                sb.Append('|');
                sb.Append((int)radial.RadiusX.Unit).Append(':');
                Num(radial.RadiusX.Scalar);
                sb.Append((int)radial.RadiusY.Unit).Append(':');
                Num(radial.RadiusY.Scalar);
                sb.Append('|');
                // 焦点（RenderParity 2026-11-21）：参与映射（两点锥形）→ 必须进指纹。
                Pt(radial.GradientOrigin);
                sb.Append('|');
                break;
            case IConicGradientBrush conic:
                sb.Append("C|");
                Pt(conic.Center);
                sb.Append('|');
                Num(conic.Angle);
                sb.Append('|');
                break;
        }

        if (brush is IGradientBrush gradient)
        {
            sb.Append((int)gradient.SpreadMethod).Append('|');
            // 停止点按原顺序拼（MapGradientStops 才按 Offset 排序；纯重排产生
            // 相同渐变 → 多一次无害重建，绝不漏真变化）。
            if (gradient.GradientStops is { Count: > 0 } stops)
                foreach (var s in stops)
                    sb.Append(s.Offset.ToString("R", inv)).Append(':')
                        .Append(s.Color.ToString()).Append(';');
        }

        sb.Append("o=").Append(brush.Opacity.ToString("R", inv));
        if (brush.Transform?.Value is { IsIdentity: false } m)
            sb.Append("|t=").Append(m.M11.ToString("R", inv)).Append(',')
                .Append(m.M12.ToString("R", inv)).Append(',')
                .Append(m.M21.ToString("R", inv)).Append(',')
                .Append(m.M22.ToString("R", inv)).Append(',')
                .Append(m.M31.ToString("R", inv)).Append(',')
                .Append(m.M32.ToString("R", inv));
        // TransformOrigin（车道 A-5）：参与映射（T(-o)·M·T(o)）→ 必须进指纹。
        // 相对单位下数值是归一坐标（不依赖 bounds），与 Pt(in RelativePoint) 同形。
        sb.Append("|to=");
        Pt(brush.TransformOrigin);
        return sb.ToString();
    }

    /// <summary>位图刷指纹（车道 A-4）：位图身份（引用 + Version + 尺寸）+
    /// 全部布局输入（Stretch/Alignment/SourceRect/DestinationRect/TileMode/
    /// Opacity）。与 <see cref="CreateImageColorSourceForTileBrush"/> 的输入
    /// 逐项对齐；SourceRect/DestinationRect 的 Rect 结构按 Unit+四元组拼。</summary>
    private static string ImageBrushFingerprint(IImageBrush brush)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder(128);
        sb.Append("I|");

        // 位图身份：TryResolveImageBrushBitmap 与绘制路径共用（反射有缓存，
        // per-call 便宜）。解析失败也要有稳定指纹段（"unresolved"），否则
        // "装配失败→黑字回退"的段落会被误判为可复用。
        if (brush.Source is not null
            && TryResolveImageBrushBitmap(brush.Source) is ImpellerBitmapBase bitmap)
        {
            sb.Append(System.Runtime.CompilerServices.RuntimeHelpers
                    .GetHashCode(bitmap).ToString("x8", inv))
                .Append(':').Append(bitmap.Version.ToString(inv))
                .Append(':').Append(bitmap.PixelSize.Width)
                .Append('x').Append(bitmap.PixelSize.Height);
        }
        else
        {
            sb.Append("unresolved");
        }

        sb.Append('|').Append((int)brush.Stretch)
            .Append(',').Append((int)brush.AlignmentX)
            .Append(',').Append((int)brush.AlignmentY)
            .Append(',').Append((int)brush.TileMode);

        sb.Append("|src=");
        AppendRelativeRect(sb, brush.SourceRect, inv);
        sb.Append("|dst=");
        AppendRelativeRect(sb, brush.DestinationRect, inv);

        sb.Append("|o=").Append(brush.Opacity.ToString("R", inv));
        return sb.ToString();
    }

    private static void AppendRelativeRect(
        System.Text.StringBuilder sb, in RelativeRect r, System.Globalization.CultureInfo inv)
    {
        sb.Append((int)r.Unit).Append(':')
            .Append(r.Rect.X.ToString("R", inv)).Append(',')
            .Append(r.Rect.Y.ToString("R", inv)).Append(',')
            .Append(r.Rect.Width.ToString("R", inv)).Append(',')
            .Append(r.Rect.Height.ToString("R", inv));
    }

    /// <summary>渐变刷 → ColorSource；纯色返回 null（走 SetColor 快路径）。
    /// 停止点按 Offset 升序排列（Avalonia 一般已排序，防御性再排一次）。
    /// 未认识的刷子返回 null（调用方 ApplyCommon 负责诚实跳过）。
    /// 此重载不携带不透明度（= 1.0）：仅供测试/诊断直接取几何。</summary>
    public static ImpellerColorSource? TryCreateColorSource(IBrush brush, Rect bounds)
        => TryCreateColorSource(brush, bounds, opacityMultiplier: 1.0);

    /// <summary>带不透明度乘子的渐变装配（生产路径）：整份乘子烘进停止点
    /// alpha（见 <see cref="ApplyCommon"/> 的单次落点论证）。</summary>
    public static ImpellerColorSource? TryCreateColorSource(IBrush brush, Rect bounds, double opacityMultiplier)
    {
        switch (brush)
        {
            case ILinearGradientBrush linear:
            {
                var (colors, stops) = MapGradientStops(linear, opacityMultiplier);
                if (colors.Length == 0)
                    return null;
                return ImpellerColorSource.CreateLinearGradientNew(
                    ImpellerMatrixMapper.ToImpellerPoint(linear.StartPoint.ToPixels(bounds)),
                    ImpellerMatrixMapper.ToImpellerPoint(linear.EndPoint.ToPixels(bounds)),
                    colors, stops,
                    MapTileMode(linear.SpreadMethod),
                    MapGradientTransform(linear, bounds));
            }

            case IRadialGradientBrush radial:
            {
                var (colors, stops) = MapGradientStops(radial, opacityMultiplier);
                if (colors.Length == 0)
                    return null;
                var g = ResolveRadialGeometry(radial, bounds);
                if (!g.FocalDiffers)
                {
                    return ImpellerColorSource.CreateRadialGradientNew(
                        ImpellerMatrixMapper.ToImpellerPoint(g.Center),
                        (float)g.Radius,
                        colors, stops,
                        MapTileMode(radial.SpreadMethod),
                        ToOptionalImpellerMatrix(g.LocalMatrix));
                }

                // 焦点径向（RenderParity 2026-11-21）：两点锥形（focal,0)→(center,radius)。
                // 旧实现无视 GradientOrigin（当时以为 C API 无焦点入口——实际
                // NImpeller 3.50.0.1 有 CreateConicalGradientNew）。Skia 参照
                // （Avalonia.Skia ConfigureGradientBrush 的 CreateTwoPointConicalGradient
                // 分支）：末停止点 Offset==1 时 Skia 额外做「端点对调 + 停止点反转
                // (1−o) + Compose(纯色)」——那是 Skia 两点锥形在退化端点下的
                // 补丁行为；Impeller 的锥形即 Flutter 自家 Gradient.radial(focal:)
                // 的构造（起点圆=焦点圆），原生按 Pad 语义处理焦点内外，直接映射。
                // 已知差异记录在案（真机像素清单），不在 headless 侧模仿。
                return ImpellerColorSource.CreateConicalGradientNew(
                    ImpellerMatrixMapper.ToImpellerPoint(g.Focal),
                    0f,
                    ImpellerMatrixMapper.ToImpellerPoint(g.Center),
                    (float)g.Radius,
                    colors, stops,
                    MapTileMode(radial.SpreadMethod),
                    ToOptionalImpellerMatrix(g.LocalMatrix));
            }

            // [R1] 锥形（sweep）渐变：对齐 Avalonia.Skia 的映射（其 ConfigureGradientBrush
            // 用 SKShader.CreateSweepGradient + RotationDegrees(Angle−90, center)）。
            // Avalonia 语义：Angle=0 在 12 点钟、顺时针；Skia/Impeller sweep 0 在 +x
            // （3 点钟）顺时针 → θ = Angle − 90。CreateSweepGradientNew 的 start/end
            // 为弧度（NImpeller 镜像 Flutter dart:ui Gradient.sweep 契约）；整圈
            // [start, start+2π] + Clamp（Skia 的 sweep 重载无 tile mode，默认 Clamp）。
            case IConicGradientBrush conic:
            {
                var (colors, stops) = MapGradientStops(conic, opacityMultiplier);
                if (colors.Length == 0)
                    return null;
                var center = conic.Center.ToPixels(bounds);
                var start = (float)((conic.Angle - 90.0) * Math.PI / 180.0);
                return ImpellerColorSource.CreateSweepGradientNew(
                    ImpellerMatrixMapper.ToImpellerPoint(center),
                    start, (float)(start + 2 * Math.PI),
                    colors, stops,
                    ImpellerTileMode.kImpellerTileModeClamp,
                    MapGradientTransform(conic, bounds));
            }

            case ISolidColorBrush:
                return null;

            default:
                return null;
        }
    }

    /// <summary>径向渐变的解析几何（纯函数，RenderParity 测试的断言接缝）。
    /// Skia 参照（Avalonia.Skia ConfigureGradientBrush 径向分支，decompiled
    /// 12.1.1 真值）：<c>radius = RadiusX</c>（不是 max(rx,ry)！），
    /// rx≠ry 时局部矩阵 <c>T(-c)·S(1, ry/rx)·T(c)</c>（y 向把圆拉成椭圆），
    /// 焦点（GradientOrigin）≠中心时走两点锥形且焦点先逆变换到「圆空间」
    /// （y: (fy−cy)·rx/ry + cy）；刷子变换共轭后**后乘**在椭圆缩放之后
    /// （Skia: <c>val13 * val15</c>，先椭圆缩放后刷子变换）。
    /// 旧实现取 max(rx,ry) 且无视焦点——各向异性椭圆与焦点径向全都画错
    /// 形状（半径翻倍/焦点丢失）。</summary>
    internal static RadialGradientGeometry ResolveRadialGeometry(IRadialGradientBrush radial, Rect bounds)
    {
        var center = radial.Center.ToPixels(bounds);
        var focal = radial.GradientOrigin.ToPixels(bounds);
        var rx = radial.RadiusX.ToValue(bounds.Width);
        var ry = radial.RadiusY.ToValue(bounds.Height);

        Matrix? local = null;
        if (rx > 0 && ry > 0 && rx != ry)
        {
            local = Matrix.CreateTranslation(-center.X, -center.Y)
                 * Matrix.CreateScale(1, ry / rx)
                 * Matrix.CreateTranslation(center.X, center.Y);
            // 焦点换算到缩放后的「圆空间」（Skia 同式；仅各向异性时需要）。
            focal = new Point(focal.X, (focal.Y - center.Y) * rx / ry + center.Y);
        }

        if (CalculateBrushTransform(radial, bounds) is { } brushTransform)
            local = local is { } l ? l * brushTransform : brushTransform;

        return new RadialGradientGeometry(
            center, rx, focal, FocalDiffers: focal != center, local);
    }

    /// <summary>径向渐变解析结果（<see cref="ResolveRadialGeometry"/>）。</summary>
    internal readonly record struct RadialGradientGeometry(
        Point Center,
        double Radius,
        Point Focal,
        bool FocalDiffers,
        Matrix? LocalMatrix);

    private static ImpellerMatrix? ToOptionalImpellerMatrix(Matrix? m) =>
        m is null ? null : ImpellerMatrixMapper.ToImpeller(m.Value);

    /// <summary>停止点 → (颜色, 位置)。opacityMultiplier 整份烘进颜色 alpha
    /// （单次落点，见 ApplyCommon）；按 Offset 升序防御性排序。
    /// internal：RenderParity 测试直接断言 alpha 折算。</summary>
    internal static (ImpellerColor[] Colors, float[] Stops) MapGradientStops(
        IGradientBrush gradient, double opacityMultiplier)
    {
        if (gradient.GradientStops is not { Count: > 0 })
            return (Array.Empty<ImpellerColor>(), Array.Empty<float>());

        var ordered = gradient.GradientStops.OrderBy(s => s.Offset).ToList();
        var colors = new ImpellerColor[ordered.Count];
        var stops = new float[ordered.Count];
        for (var i = 0; i < ordered.Count; i++)
        {
            colors[i] = ToImpellerColor(ordered[i].Color, opacityMultiplier);
            stops[i] = (float)ordered[i].Offset;
        }

        return (colors, stops);
    }

    private static ImpellerMatrix? MapGradientTransform(IBrush brush, Rect bounds)
    {
        var m = CalculateBrushTransform(brush, bounds);
        return m is null ? null : ImpellerMatrixMapper.ToImpeller(m.Value);
    }

    /// <summary>
    /// 刷子变换 + <c>TransformOrigin</c>（车道 A-5，2026-11-20）：
    /// <c>T(-o)·M·T(o)</c>，o = TransformOrigin 按**绘制目标 bounds** 解析
    /// （相对单位归一到 bounds，绝对单位直接像素）。Skia 参照（Avalonia.Skia
    /// 12.1.1 反编译：CreatePaint 对带 transform 的刷子统一平移到原点、应用
    /// 变换、平移回——见其 ConfigureGradientBrush 同式）。TransformOrigin 默认
    /// (0,0)（左上）时三连乘退化为纯 M——与旧实现逐字节一致（回归安全）。
    /// 无 Transform（或 identity）时返回 null（origin 单独存在不产生任何效果）。
    /// </summary>
    internal static Matrix? CalculateBrushTransform(IBrush brush, Rect bounds)
    {
        var t = brush.Transform;
        if (t is null || t.Value.IsIdentity)
            return null;
        var origin = brush.TransformOrigin.ToPixels(bounds);
        return Matrix.CreateTranslation(-origin.X, -origin.Y)
             * t.Value
             * Matrix.CreateTranslation(origin.X, origin.Y);
    }

    public static ImpellerTileMode MapTileMode(GradientSpreadMethod spread) => spread switch
    {
        GradientSpreadMethod.Pad => ImpellerTileMode.kImpellerTileModeClamp,
        GradientSpreadMethod.Reflect => ImpellerTileMode.kImpellerTileModeMirror,
        GradientSpreadMethod.Repeat => ImpellerTileMode.kImpellerTileModeRepeat,
        _ => ImpellerTileMode.kImpellerTileModeClamp,
    };

    public static ImpellerStrokeCap MapCap(PenLineCap cap) => cap switch
    {
        PenLineCap.Flat => ImpellerStrokeCap.kImpellerStrokeCapButt,
        PenLineCap.Round => ImpellerStrokeCap.kImpellerStrokeCapRound,
        PenLineCap.Square => ImpellerStrokeCap.kImpellerStrokeCapSquare,
        _ => ImpellerStrokeCap.kImpellerStrokeCapButt,
    };

    public static ImpellerStrokeJoin MapJoin(PenLineJoin join) => join switch
    {
        PenLineJoin.Miter => ImpellerStrokeJoin.kImpellerStrokeJoinMiter,
        PenLineJoin.Round => ImpellerStrokeJoin.kImpellerStrokeJoinRound,
        PenLineJoin.Bevel => ImpellerStrokeJoin.kImpellerStrokeJoinBevel,
        _ => ImpellerStrokeJoin.kImpellerStrokeJoinMiter,
    };
}
