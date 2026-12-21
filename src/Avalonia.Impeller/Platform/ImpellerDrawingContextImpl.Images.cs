using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Impeller.Media;
using NImpeller;

namespace Avalonia.Impeller.Platform;

// 注意（2026-11-17 对齐）：partial 类的**规范命名空间是 Avalonia.Impeller.Platform**，
// 可访问性 public——以 I1 核心分部（Platform/ImpellerDrawingContextImpl.cs，
// 声明 : IDrawingContextImpl 的那一个）为准。partial 分家**不报编译错误**：
// 写错命名空间就是另一个类，成员永远不被接口调用。三份分部现已统一在
// Avalonia.Impeller.Platform 命名空间（I3 的 Text.cs 亦已并入）。

/// <summary>
/// ImpellerDrawingContextImpl 的「图像与滤镜」分部（Lane I2）。
/// 核心分部（基元/几何/变换/裁剪/不透明度）归 Lane I1 —— 命名空间/类名/可访问性
/// 以 I1 核心分部为准，接线经下方 Internal* 缝隙属性。本文件**自包含可编译**：不引用 I1 尚未
/// 写出的成员，只通过 Internal* 缝隙属性取
/// 状态（未接线时抛 InvalidOperationException 而非悄悄画空）。
///
/// 成员归属（其他车道勿重复定义）：
/// - DrawBitmap 两个重载（IDrawingContextImpl 图像面）
/// - PushEffect/PopEffect（IDrawingContextImplWithEffects——Avalonia 12 里效果的
///   唯一入口；BlurEffect 走 SaveLayer+ImageFilter，DropShadow 走「嵌套录制 +
///   阴影层回放 + 原图回放」两层合成，与 Skia CreateDropShadow 视觉等价）
/// - InternalBuilder/InternalContext/InternalRenderOptions/InternalCurrentOpacity/
///   InternalBrushPainter 缝隙
/// - CreateImageColorSource（I1 的 PaintMapper 画 ImageBrush 时调用）
/// </summary>
public partial class ImpellerDrawingContextImpl
{
    // ====== Lane I1 接线缝隙（赋值即接线；各缝隙语义见下方成员注释）======
    // I1（或 I4）持有 ImpellerContext 的地方请把它塞进来；DrawBitmap 上传纹理要用。
    internal ImpellerContext? InternalContext { get; set; }

    // 可交换的 builder 视图：PushEffect(DropShadow) 会临时指向嵌套 builder、
    // PopEffect 置回 null（恢复常规解析）。
    // I1 在（重）建 builder 时赋值本属性，效果期间的绘制（含 I3 的文本）都会
    // 自动落进嵌套层；不赋值则本分部在绘制时抛「缝隙未接线」（诚实失败，见 notes）。
    internal ImpellerDisplayListBuilder? InternalBuilder { get; set; }

    // I1 的 PushRenderOptions/PopRenderOptions 维护的当前值（结构体，默认
    // Unspecified/Unspecified 即 SourceOver+Linear）。若 I1 核心分部已有等价属性，
    // 集成时可把本属性挪去共用——先以能独立编译为准。
    internal RenderOptions InternalRenderOptions { get; set; } = new();

    // [RenderParity 2026-11-21] I1 的 PushTextOptions/PopTextOptions 维护的当前值
    // （Skia 同型 MergeWith 状态机）。本后端段落绘制暂不消费（C API 无
    // TextRenderingMode/HintingMode/BaselinePixelAlignment 入口），先保证栈
    // 语义正确、供 Text 分部与测试读取。
    internal TextOptions InternalTextOptions { get; set; } = new();

    // I1 的 PushOpacity/PopOpacity 维护的当前累计不透明度（1.0 = 无）。
    internal double InternalCurrentOpacity { get; set; } = 1.0;

    // 位图刷缝隙：I1 的 PaintMapper 就绪后把「IBrush×Rect → ImpellerPaint」装进来，
    // DrawBitmap 的 opacityMask 重载就能支持渐变等非纯色遮罩。null 时只支持纯色。
    internal Func<IBrush, Rect, ImpellerPaint>? InternalBrushPainter { get; set; }

    private readonly Stack<PendingEffect> _pendingEffects = new();

    private sealed class PendingEffect
    {
        public required EffectKind Kind { get; init; }
        public required ImpellerDisplayListBuilder OuterBuilder { get; init; }

        // PushEffect 换嵌套 builder 前的 InternalBuilder 原值（可能是 I1 接的线，
        // 也可能是 null）——PopEffect 原样放回，不吞别人的接线。
        public ImpellerDisplayListBuilder? PreviousInternalBuilder { get; init; }

        // DropShadow：内容录进嵌套 builder，Pop 时回放两次（阴影层 + 原图）。
        public ImpellerDisplayListBuilder? NestedBuilder { get; init; }
        public IDropShadowEffect? Shadow { get; init; }
        public Rect? Clip { get; init; }
    }

    private enum EffectKind
    {
        Blur,
        DropShadow,
    }

    /// <summary>
    /// IDrawingContextImpl：位图绘制（源矩形 → 目标矩形，透明度调制）。
    /// Skia 参考语义（decompiled 12.1.1）：paint=白×(opacity×当前不透明度)，
    /// 混合=RenderOptions.BitmapBlendingMode，采样=BitmapInterpolationMode。
    /// </summary>
    public void DrawBitmap(IBitmapImpl source, double opacity, Rect sourceRect, Rect destRect)
    {
        CountDraw();
        var builder = RequireBuilder();

        // [I4 集成收口 2026-11-18] 图层回贴：Avalonia 组合器把
        // IDrawingContextLayerImpl（I1 的 ImpellerOffscreenLayerImpl）当
        // IBitmapImpl 传回 DrawBitmap——层不是纹理位图而是 DL 记录，纹理化
        // 需要 GPU 回读（C API 没有）。impeller 原生支持嵌套 DL
        // （DrawDisplayList(dl, opacity)）：按 sourceRect→destRect 映射嵌套
        // 绘制即可。这是 Skia 后端同一条路径的 DL 等价实现，属最小接口适配
        // （2026-11-18 I4 集成收口的最小接口适配决策：层回贴走嵌套 DL，不做 GPU 回读）。
        if (source is ImpellerOffscreenLayerImpl { LastDisplayList: { } layerDl } layer)
        {
            if (destRect.Width <= 0 || destRect.Height <= 0 || sourceRect.Width <= 0 || sourceRect.Height <= 0)
            {
                return;
            }
            NoteOnce("layer-replay",
                $"replaying an offscreen layer's display list (recorded draw ops={layer.LastDrawOps})");
            var layerScaleX = (float)(destRect.Width / sourceRect.Width);
            var layerScaleY = (float)(destRect.Height / sourceRect.Height);
            builder.Save();
            builder.ClipRect(ToImpellerRect(destRect), ImpellerClipOperation.kImpellerClipOperationIntersect);
            builder.Translate((float)destRect.X, (float)destRect.Y);
            builder.Scale(layerScaleX, layerScaleY);
            builder.Translate((float)-sourceRect.X, (float)-sourceRect.Y);
            builder.DrawDisplayList(layerDl, (float)Math.Clamp(opacity * InternalCurrentOpacity, 0, 1));
            builder.Restore();
            return;
        }

        // [R5] 离屏位图回贴：RenderTargetBitmap 是 Avalonia 里最常见的"画到
        // 纹理再画出来"路径（缩略图/图层缓存/效果中转）。RTB 的像素现在在
        // R5 里可以真回读（ImpellerOffscreenRenderer：自建 EGL 上下文 + 自建
        // FBO + glReadPixels），所以这里把它的当前内容取成 CPU 快照位图，
        // 再走下面同一条纹理路径。按 Version 缓存——同一帧多次绘制只回读一次。
        if (source is ImpellerRenderTargetBitmapImpl rtBitmap)
        {
            if (!rtBitmap.TryCreateSnapshotBitmap(out var snapshot))
            {
                throw new NotSupportedException(
                    "DrawBitmap 的源是离屏位图，但它还没有绘制内容（先 CreateDrawingContext 画一帧）");
            }

            DrawBitmap(snapshot, opacity, sourceRect, destRect);
            return;
        }

        if (source is not ImpellerBitmapBase bitmap)
        {
            throw new NotSupportedException(
                $"DrawBitmap 只接受本后端创建的位图（ImpellerBitmapBase），收到 {source.GetType().Name}——跨后端位图共享不受支持（Skia 同样如此）");
        }

        if (destRect.Width <= 0 || destRect.Height <= 0 || sourceRect.Width <= 0 || sourceRect.Height <= 0)
        {
            return;
        }

        var clamped = ClampToBitmap(sourceRect, destRect, bitmap.PixelSize);
        if (clamped is null)
        {
            return; // 源矩形与位图区域完全不相交。
        }

        var texture = bitmap.GetTexture(RequireContext());
        using var paint = ImpellerPaint.New();
        var alpha = (int)Math.Clamp(Math.Round(255.0 * opacity * InternalCurrentOpacity), 0, 255);
        paint.SetColor(ImpellerColor.FromArgb(alpha, 255, 255, 255));
        paint.SetBlendMode(EffectMapper.ToImpellerBlendMode(InternalRenderOptions.BitmapBlendingMode));

        var sampling = SamplingMapper.ToTextureSampling(InternalRenderOptions.BitmapInterpolationMode);
        builder.DrawTextureRect(texture, ToImpellerRect(clamped.Value.Source), ToImpellerRect(clamped.Value.Dest), sampling, paint);
    }

    /// <summary>
    /// IDrawingContextImpl：带不透明度遮罩的位图绘制。Skia 参考实现是
    /// PushOpacityMask → 整图绘制 → PopOpacityMask；那两个成员属于 I1 核心分部，
    /// 本分部用等价的「内容层 + DstIn 遮罩层」两次 SaveLayer 就地实现（Skia 的
    /// PopOpacityMask 正是 SaveLayer{DstIn}+DrawPaint(mask)）。
    /// 非纯色遮罩需要 InternalBrushPainter 缝隙（见类注释）；未接线时诚实抛
    /// NotSupportedException 而不是把遮罩丢掉。
    /// </summary>
    public void DrawBitmap(IBitmapImpl source, IBrush opacityMask, Rect opacityMaskRect, Rect destRect)
    {
        ArgumentNullException.ThrowIfNull(opacityMask);
        var builder = RequireBuilder();

        ImpellerPaint? maskPaint;
        if (InternalBrushPainter is { } painter)
        {
            maskPaint = painter(opacityMask, opacityMaskRect);
        }
        else if (opacityMask is ISolidColorBrush solid)
        {
            maskPaint = ImpellerPaint.New();
            var c = solid.Color;
            maskPaint.SetColor(ImpellerColor.FromArgb(c.A, c.R, c.G, c.B));
        }
        else
        {
            throw new NotSupportedException(
                $"opacityMask 目前只支持纯色刷（收到 {opacityMask.GetType().Name}）；渐变等遮罩需要 I1 的 PaintMapper 接入 InternalBrushPainter 缝隙（见 lane-i2-notes.md）");
        }

        // 1) 内容层。
        builder.SaveLayer(ToImpellerRect(destRect), paint: null, backdrop: null);
        var size = source.PixelSize;
        DrawBitmap(source, 1.0, new Rect(0, 0, size.Width, size.Height), destRect);

        // 2) DstIn 遮罩层：层合成时按遮罩 alpha 保留内容 alpha。
        using var dstIn = ImpellerPaint.New();
        dstIn.SetBlendMode(ImpellerBlendMode.kImpellerBlendModeDestinationIn);
        builder.SaveLayer(BigLayerBounds, dstIn, backdrop: null);
        builder.DrawPaint(maskPaint);
        builder.Restore();
        builder.Restore();
        // 记录进 DL 后 paint 内容已被拷贝（同 painter 的另一消费点 PopOpacityMask
        // 用的就是 using）；无论哪个分支造出来的 maskPaint 都归这里释放——
        // 2026-11-23 修复：painter 分支画完不 Dispose，每帧 masked-bitmap 积一个
        // native paint 句柄直到 GC（SafeHandle 终结器兜底 ≠ 确定性释放）。
        maskPaint.Dispose();
    }

    /// <summary>
    /// IDrawingContextImplWithEffects：效果入口。Blur → SaveLayer(paint.ImageFilter)；
    /// DropShadow → 嵌套 builder 录内容（PopEffect 回放成「阴影层 + 原图」）。
    /// Radius/BlurRadius 为 0 的效果仍建层（与 Skia PushEffect 对 null filter 也
    /// SaveLayer 的行为一致——层数/裁剪语义不变）。
    /// </summary>
    public void PushEffect(Rect? clipRect, IEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        var builder = RequireBuilder();

        if (clipRect.HasValue)
        {
            builder.Save();
            builder.ClipRect(ToImpellerRect(clipRect.Value), ImpellerClipOperation.kImpellerClipOperationIntersect);
        }

        if (effect is IBlurEffect blur)
        {
            var paint = ImpellerPaint.New();
            ImpellerImageFilter? filter = EffectMapper.TryCreateBlur(blur); // null = Radius<=0（恒等），Skia 同型。
            if (filter is not null)
            {
                paint.SetImageFilter(filter);
            }

            // SaveLayer 后立即释放（对齐 Skia PushEffect 在 finally 里 Dispose 的写法）：
            // Impeller DL 记录层命令时按值拷贝 Paint 并保留滤镜自身的 native 引用，
            // 释放我们这一份 ref 不会悬空。
            builder.SaveLayer(BigLayerBounds, paint, backdrop: null);
            paint.Dispose();
            filter?.Dispose();
            _pendingEffects.Push(new PendingEffect { Kind = EffectKind.Blur, OuterBuilder = builder });
            return;
        }

        if (effect is IDropShadowEffect shadow)
        {
            // 内容录进嵌套 DL：Pop 时以「阴影滤镜层」回放一次、原图再回放一次。
            // 嵌套 builder 继承当前变换（否则效果内容坐标系会漂移）；裁剪无法复制，
            // 但外层回放时 builder 自身的裁剪栈照常生效，语义与 Skia SaveLayer 一致。
            builder.GetTransform(out var transform);
            var nested = ImpellerDisplayListBuilder.New(cull_rect: null);
            nested.SetTransform(transform);
            _pendingEffects.Push(new PendingEffect
            {
                Kind = EffectKind.DropShadow,
                OuterBuilder = builder,
                PreviousInternalBuilder = InternalBuilder,
                NestedBuilder = nested,
                Shadow = shadow,
                Clip = clipRect,
            });
            InternalBuilder = nested;
            return;
        }

        throw new NotSupportedException(
            $"Avalonia.Impeller 尚不支持效果类型 {effect.GetType().Name}（Impeller C API 无对应滤镜；未实现 IDrawingContextImplWithEffects 的后端可走 Avalonia 自带的效果回退管线）");
    }

    /// <summary>IDrawingContextImplWithEffects：收层。</summary>
    public void PopEffect()
    {
        if (_pendingEffects.Count == 0)
        {
            throw new InvalidOperationException("PopEffect 没有配对的 PushEffect");
        }

        var pending = _pendingEffects.Pop();
        var builder = pending.OuterBuilder;
        if (pending.Kind == EffectKind.Blur)
        {
            builder.Restore();
        }
        else
        {
            var nested = pending.NestedBuilder!;
            var shadow = pending.Shadow!;
            InternalBuilder = pending.PreviousInternalBuilder; // 原样放回（不吞 I1 的接线）。
            // [R1] 嵌套期间用户可能 SetTransform（落到了嵌套 builder 上）；Skia 语义
            // 下 PopEffect 后画布变换 = 最后一次绝对设置值。把外层 builder 同步到
            // 核心分部缓存的 _transform，保证后续 PushTransform 读到的一致。
            builder.SetTransform(ImpellerMatrixMapper.ToImpeller(_transform));
            using var displayList = nested.CreateDisplayListNew();

            // 阴影层：Blur∘Translate 图像滤镜 + SrcIn 染色（见 EffectMapper）。
            // 当前不透明度折进染色 alpha（对齐 Skia 非 useOpacitySaveLayer 路径）。
            var shadowPaint = ImpellerPaint.New();
            using var geometry = EffectMapper.TryCreateDropShadowGeometry(shadow);
            using var tint = EffectMapper.CreateDropShadowTint(shadow, InternalCurrentOpacity);
            shadowPaint.SetImageFilter(geometry);
            shadowPaint.SetColorFilter(tint);
            builder.SaveLayer(BigLayerBounds, shadowPaint, backdrop: null);
            builder.DrawDisplayList(displayList, 1f);
            builder.Restore();
            shadowPaint.Dispose();

            // 原图在阴影之上。
            builder.DrawDisplayList(displayList, 1f);
            nested.Dispose();
        }

        if (pending.Clip.HasValue)
        {
            builder.Restore();
        }
    }

    /// <summary>
    /// 位图刷（ImageBrush）：把位图包装成 Impeller 着色源。I1 的 PaintMapper 在
    /// 遇到 IImageBrushSource 时调用本方法（纹理随位图版本自动重传）。
    /// </summary>
    internal static ImpellerColorSource CreateImageColorSource(
        ImpellerBitmapBase bitmap,
        ImpellerContext context,
        TileMode tileMode,
        ImpellerTextureSampling sampling,
        ImpellerMatrix? transform = null)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(context);
        var (horizontal, vertical) = SamplingMapper.ToTileModes(tileMode);
        return bitmap.GetTexture(context).ColorSourceCreateImageNew(horizontal, vertical, sampling, transform);
    }

    /// <summary>SaveLayer 的保守层界（Skia 无界 SaveLayer 用 kNearlyInfinite 的对应物）。</summary>
    private static readonly ImpellerRect BigLayerBounds = new()
    {
        X = -1_000_000f,
        Y = -1_000_000f,
        Width = 2_000_000f,
        Height = 2_000_000f,
    };

    private ImpellerDisplayListBuilder RequireBuilder() =>
        // 解析顺序：PushEffect 的嵌套视图优先，其次 I1 核心分部的 _builder。
        // 核心分部未提供桥接时的推荐接线：I1 在构造器里给自己赋
        // InternalBuilder = _builder（并随（重）建同步更新），一切分部即可共用。
        InternalBuilder ?? throw new InvalidOperationException(
            "ImpellerDrawingContextImpl 的 InternalBuilder 缝隙尚未接线（I1 核心分部请在构造/重建 builder 时赋值；见 lane-i2-notes.md §1）");

    private ImpellerContext RequireContext() =>
        InternalContext ?? throw new InvalidOperationException(
            "ImpellerDrawingContextImpl 的 InternalContext 缝隙尚未接线（持有 ImpellerContext 的一方负责赋值；见 lane-i2-notes.md）");

    /// <summary>
    /// 把源矩形夹到位图范围内，并按比例修正目标矩形（越界源区域视为透明像素在
    /// Impeller 里没有对应物——Clamp 纹理采样语义不等于 Skia 的越界透明，故采用
    /// 与 GLRenderer 相同的「裁剪+等比映射」做法）。
    /// </summary>
    private static (Rect Source, Rect Dest)? ClampToBitmap(Rect sourceRect, Rect destRect, PixelSize size)
    {
        var sx = Math.Max(0.0, sourceRect.X);
        var sy = Math.Max(0.0, sourceRect.Y);
        var ex = Math.Min((double)size.Width, sourceRect.Right);
        var ey = Math.Min((double)size.Height, sourceRect.Bottom);
        if (ex <= sx || ey <= sy)
        {
            return null;
        }

        if (sx == sourceRect.X && sy == sourceRect.Y && ex == sourceRect.Right && ey == sourceRect.Bottom)
        {
            return (sourceRect, destRect);
        }

        var scaleX = destRect.Width / sourceRect.Width;
        var scaleY = destRect.Height / sourceRect.Height;
        var dx = destRect.X + (sx - sourceRect.X) * scaleX;
        var dy = destRect.Y + (sy - sourceRect.Y) * scaleY;
        return (new Rect(sx, sy, ex - sx, ey - sy), new Rect(dx, dy, (ex - sx) * scaleX, (ey - sy) * scaleY));
    }

    private static ImpellerRect ToImpellerRect(Rect rect) => new()
    {
        X = (float)rect.X,
        Y = (float)rect.Y,
        Width = (float)rect.Width,
        Height = (float)rect.Height,
    };
}
