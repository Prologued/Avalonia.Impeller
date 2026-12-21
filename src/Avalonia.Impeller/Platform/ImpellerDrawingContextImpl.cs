using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// IDrawingContextImpl 的核心分部（I1 车道；R1 车道 2026-11-18 效果契约收口）。
// **partial 布局（跨车道契约，三份分部的成员分布见下）**：
//   Platform/ImpellerDrawingContextImpl.cs        ← 本文件（I1）：类声明、
//     构造/Transform/Clear/矩形/椭圆/线/几何/裁剪/不透明度/图层/离屏层 +
//     R1 增补：IDrawingContextImplWithEffects 声明、BoxShadows、虚线降级、
//     PushOpacityMask、Push/Pop 帧栈（嵌套 builder 记账）。
//   Platform/ImpellerDrawingContextImpl.Images.cs ← I2：DrawBitmap×2、
//     PushEffect/PopEffect 实现（IDrawingContextImplWithEffects 面）。
//   Platform/ImpellerDrawingContextImpl.Text.cs   ← I3：DrawGlyphRun。
//
// 渲染模型：一条 ImpellerDisplayListBuilder；Push*→builder.Save()（+Clip/SaveLayer），
// Pop*→builder.Restore()（save 计数自校验）；Dispose 时 CreateDisplayListNew()
// 交给 onDisplayListBuilt 回调（离屏 RT 保存 / I4 的窗口路径在 Present 时用）。
//
// [R1] 活动视图与帧栈：PushEffect(DropShadow) 会把 InternalBuilder 切到嵌套
// builder（Images 分部）。核心分部的一切绘制/状态操作一律经 ActiveBuilder
// （= InternalBuilder ?? _builder）解析，效果期间的内容才会真的录进效果层
// （修复：此前只有 Text 分部走 InternalBuilder，矩形/几何全部绕过嵌套层）。
// 每个 Push 记住自己落在哪个 builder 上（PushFrame），Pop 在那个 builder 上
// Restore——Push/Pop 跨效果边界也保持配对。
//
// [R1] 与 Skia 12.1.1 的语义对齐（ilspycmd 对 Avalonia.Skia 逐条核对）：
//  - PushOpacity：默认「代数式」——只累计 _opacity 进画笔 alpha，不建层
//    （Skia 默认路径同款）；仅 RenderOptions.RequiresFullOpacityHandling==true
//    时 SaveLayer(白×alpha) 并把当前不透明度归 1（Skia 全处理路径）。
//    修复：原先 SaveLayer+画笔乘 alpha 双重折减。白色而非 Skia 字面的黑色：
//    Impeller SaveLayer 的 paint 颜色做预乘调制，黑 RGB 会把层涂黑；Skia 的
//    shader 绘制只取 paint alpha，白色在此等价且正确。
//  - PushLayer：单层 SaveLayer(bounds, null)（Skia 同款 null paint；原先
//    Save+SaveLayer 两级只弹一级，save 计数泄漏）。
//  - DrawRectangle(BoxShadows)：非内嵌阴影逐个 Blur∘Translate 近似
//    （见 DrawBoxShadowsCore 注释——Skia 用 SKImageFilter blur + Difference
//    裁剪 + 局部平移，Impeller 原语一一对应）；内嵌阴影用
//    DrawRoundedRectDifference 镜像 Skia 的 AreaCastingShadowInHole 路径。
//  - 虚线：Skia 把 Dashes×Thickness（奇数长度翻倍）交给路径效果；Impeller
//    无路径 dash 原语 → 影子模型展平折线按相位切段逐段 DrawLine
//    （DashWalker，ImpellerGeometryImpl.cs）。两段式 [on,off]+零相位直线仍走
//    原生 DrawDashedLine 快路径。
//  - PushRenderOptions：MergeWith 语义（Skia 同款），不再整体替换。
//
// 像素真值：impeller C API **无回读**——本类只保证 DL 记录不抛、DL 非空、
// save 计数配对；真机像素归 I4 的窗口 swapchain 冒烟。
// ============================================================================
public partial class ImpellerDrawingContextImpl : IDrawingContextImpl, IDrawingContextImplWithEffects
{
    private readonly ImpellerDisplayListBuilder _builder;
    private readonly Action<ImpellerDisplayList>? _onDisplayListBuilt;
    private readonly Rect _targetBounds;
    private readonly Stack<double> _opacityStack = new();
    private readonly Stack<RenderOptions> _renderOptionsStack = new();
    private readonly Stack<PushFrame> _pushFrames = new();
    private readonly Stack<MaskFrame> _maskFrames = new();
    private Matrix _transform = Matrix.Identity;
    private double _opacity = 1.0;
    private uint _baseSaveCount;
    private int _pushDepth; // Push*/Pop* 配对校验
    private bool _disposed;

    /// <summary>2026-12-20 Android Vulkan 取证：本进程累计的绘制入口调用数。
    /// 首帧诊断行携带它——用来区分"图层里根本没记录子视觉"与"记录了但没上屏"。
    /// 只增不减、进程级（诊断用，不参与渲染决策）。</summary>
    internal static long DebugDrawOps;

    /// <summary>本绘制上下文（一个 DL/图层）记录的绘制操作数（诊断用）。</summary>
    internal long DebugOpsThisContext;

    private void CountDraw()
    {
        DebugOpsThisContext++;
        System.Threading.Interlocked.Increment(ref DebugDrawOps);
    }

    /// <summary>挂接点（I3 车道在 Text 分部里赋值）：字形串绘制。</summary>
    internal Action<IBrush?, IGlyphRunImpl>? GlyphRunHook;

    private enum FrameKind
    {
        /// <summary>Pop 时在该帧的 builder 上 Restore 一级（Clip/Layer/效果裁剪/不透明度层）。</summary>
        Restore,

        /// <summary>代数式不透明度：Pop 时只恢复数值，不动 builder。</summary>
        OpacityAlgebraic,

        /// <summary>不透明度掩码：PopOpacityMask 自己收两层，帧只做记账。</summary>
        OpacityMask,

        /// <summary>[L29 2026-11-23] 几何裁剪（掩码仿真）：PopGeometryClip 自己收
        /// 两层（DstIn 掩码层 + 内容层），帧只做记账——结构同 OpacityMask。</summary>
        GeometryClip,
    }

    private sealed class PushFrame
    {
        public required ImpellerDisplayListBuilder Builder { get; init; }
        public required FrameKind Kind { get; init; }
    }

    private sealed class MaskFrame
    {
        public required IBrush Mask { get; init; }
        public required Rect Bounds { get; init; }
        public required Matrix PushTimeTransform { get; init; }
    }

    /// <summary>[L29 2026-11-23] PushGeometryClip 的掩码帧：帧**自有**一份仅含
    /// Filled 轮廓的 native 路径（不用几何的缓存副本——Push/Pop 之间几何可能
    /// ResetModel 释放缓存，自有副本的寿命与帧严格同步）+ Push 时刻变换
    /// （掩码必须画在裁剪生效时刻的坐标系里，与 PopOpacityMask 同一论证）。</summary>
    private sealed class GeometryClipFrame
    {
        public required ImpellerPath FillPath { get; init; }
        public required Matrix PushTimeTransform { get; init; }
    }

    private readonly Stack<GeometryClipFrame> _geometryClipFrames = new();

    /// <summary>两参重载（I4 的窗口路径在用）：无 GPU context 直传的记录场景。</summary>
    public ImpellerDrawingContextImpl(PixelSize targetSize, Action<ImpellerDisplayList>? onDisplayListBuilt)
        : this(targetSize, context: null, onDisplayListBuilt)
    {
    }

    /// <summary>
    /// [L29 2026-11-23 / lane-queue L13-F1] 可选的收尾钩子：在 Dispose 的**最后**
    /// （DL 已交出、builder 已释放之后）调用——RTB 的离屏录制借出作用域
    /// （ImpellerOffscreenRenderer.TryBeginRecording）用它还原 GL current 并退出
    /// 离屏锁；builder/native 释放发生在作用域内（GL 仍 current），顺序才正确。
    /// </summary>
    private readonly Action? _onScopeDisposed;

    public ImpellerDrawingContextImpl(
        PixelSize targetSize,
        ImpellerContext? context = null,
        Action<ImpellerDisplayList>? onDisplayListBuilt = null,
        Action? onScopeDisposed = null)
    {
        _targetBounds = new Rect(0, 0, targetSize.Width, targetSize.Height);
        _builder = ImpellerDisplayListBuilder.New(cull_rect: ImpellerMatrixMapper.ToImpellerRect(_targetBounds));
        _onDisplayListBuilt = onDisplayListBuilt;
        _onScopeDisposed = onScopeDisposed;

        // I2 分部的接线缝隙（属性声明在 Images 分部）
        InternalContext = context;
        InternalBuilder = _builder;
        InternalBrushPainter = (brush, rect) =>
        {
            // 掩码语义：完全透明的刷子=全遮（alpha=0 的白），其余走 PaintMapper；
            // 返回的 paint 归调用方（掩码路径）释放。
            var mapped = PaintMapper.TryCreateFill(brush, 1.0, rect, InternalContext);
            return mapped ?? TransparentMaskPaint();
        };

        _baseSaveCount = _builder.GetSaveCount();
        OnAfterConstruct();
    }

    private static ImpellerPaint TransparentMaskPaint()
    {
        var paint = ImpellerPaint.New();
        paint.SetColor(PaintMapper.ToImpellerColor(Colors.White, 0.0));
        return paint;
    }

    partial void OnAfterConstruct();

    /// <summary>[R1] 当前绘制落点：效果嵌套视图优先（Images 分部维护），否则核心 builder。</summary>
    internal ImpellerDisplayListBuilder ActiveBuilder => InternalBuilder ?? _builder;

    public Matrix Transform
    {
        get => _transform;
        set
        {
            _transform = value;
            ActiveBuilder.SetTransform(ImpellerMatrixMapper.ToImpeller(value));
        }
    }

    public void Clear(Color color)
    {
        using var paint = ImpellerPaint.New();
        paint.SetColor(PaintMapper.ToImpellerColor(color));
        paint.SetBlendMode(ImpellerBlendMode.kImpellerBlendModeSource);
        ActiveBuilder.DrawPaint(paint);
    }

    public void DrawLine(IPen? pen, Point p1, Point p2)
    {
        CountDraw();
        if (pen is null || pen.Thickness <= 0)
            return;

        var bounds = new Rect(
            new Point(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y)),
            new Point(Math.Max(p1.X, p2.X), Math.Max(p1.Y, p2.Y)));

        // 两段式 [on,off] 虚线 + 零相位：impeller 只有 DrawDashedLine（单一
        // on/off）——原生快路径。长度按 Skia 语义乘笔宽（PaintMapper）。
        var dash = PaintMapper.TryGetSimpleDash(pen);
        if (dash is { } d)
        {
            using var dashed = CreateStrokePaintIgnoringDash(pen, bounds);
            if (dashed is not null)
                ActiveBuilder.DrawDashedLine(
                    ImpellerMatrixMapper.ToImpellerPoint(p1),
                    ImpellerMatrixMapper.ToImpellerPoint(p2),
                    d.On, d.Off, dashed);
            return;
        }

        if (PaintMapper.HasUnsupportedDash(pen))
        {
            // [R1] 任意虚线形态：按相位切段逐段画（不再抛 NSE）。
            DrawDashedPolylineStroke(pen, bounds, new List<List<Point>> { new() { p1, p2 } });
            return;
        }

        using var paint = PaintMapper.TryCreateStroke(pen, _opacity, bounds, InternalContext);
        if (paint is null)
            return;
        ActiveBuilder.DrawLine(
            ImpellerMatrixMapper.ToImpellerPoint(p1),
            ImpellerMatrixMapper.ToImpellerPoint(p2),
            paint);
    }

    public void DrawGeometry(IBrush? brush, IPen? pen, IGeometryImpl geometry)
    {
        CountDraw();
        if (geometry is not ImpellerGeometryImpl impellerGeometry)
            throw new NotSupportedException(
                $"几何实现必须是 ImpellerGeometryImpl（收到 {geometry.GetType().Name}）。");

        // [RenderParity 2026-11-21] Skia 的 FillPath/StrokePath 二分：填充走仅含
        // Filled 轮廓的路径（BeginFigure(isFilled:false) 的轮廓不被填充），描边走
        // 全轮廓路径（未填充轮廓照样描边）。此前两者共用一条路径，未填充轮廓
        // 会被错误填充。路径惰性构建：brush 为空/无对应轮廓时不触碰 native；
        // 无 Filled 轮廓时**不构造空 native 路径**（TakePathNew 空路径是未定义面），
        // 跳过填充绘制 = Skia 空 FillPath 同一视觉结果。
        var bounds = impellerGeometry.Bounds;

        using var fill = PaintMapper.TryCreateFill(brush, _opacity, bounds, InternalContext);
        if (fill is not null && impellerGeometry.HasFilledFigures)
        {
            fill.SetDrawStyle(ImpellerDrawStyle.kImpellerDrawStyleFill);
            ActiveBuilder.DrawPath(impellerGeometry.GetOrCreateImpellerFillPath(), fill);
        }

        // 描边与填充分两笔（与 Skia 后端同序：先填后描）；虚线 [R1] 走分段降级。
        if (pen is { Thickness: > 0 })
        {
            if (PaintMapper.HasUnsupportedDash(pen))
            {
                DrawDashedPolylineStroke(pen, bounds, impellerGeometry.Model.Flatten());
                return;
            }
            using var stroke = PaintMapper.TryCreateStroke(pen, _opacity, bounds, InternalContext);
            if (stroke is not null && impellerGeometry.HasAnyFigures)
                ActiveBuilder.DrawPath(impellerGeometry.GetOrCreateImpellerPath(), stroke);
        }
    }

    public void DrawRectangle(IBrush? brush, IPen? pen, RoundedRect rect, BoxShadows boxShadows = default)
    {
        CountDraw();
        // Skia 同款早退：空矩形不画（含阴影）。
        if (rect.Rect.Height <= 0 || rect.Rect.Width <= 0)
            return;

        var (irect, radii) = ImpellerMatrixMapper.ToImpellerRounded(rect);
        var hasRadius = radii.Top_left.X > 0 || radii.Top_left.Y > 0 || radii.Top_right.X > 0 ||
                        radii.Top_right.Y > 0 || radii.Bottom_left.X > 0 || radii.Bottom_left.Y > 0 ||
                        radii.Bottom_right.X > 0 || radii.Bottom_right.Y > 0;

        // Skia 同款护栏：超过 8192 的矩形丢阴影（层成本），本体照画。
        if (rect.Rect.Height > 8192 || rect.Rect.Width > 8192)
            boxShadows = default;

        // [R1] 阴影不再抛 NSE（评估 B-2：Fluent 主题 PopupRoot/ToolTip 打开即崩）。
        DrawBoxShadows(boxShadows, rect, irect, radii, inset: false);

        using var fill = PaintMapper.TryCreateFill(brush, _opacity, rect.Rect, InternalContext);
        if (fill is not null)
        {
            if (hasRadius)
                ActiveBuilder.DrawRoundedRect(irect, radii, fill);
            else
                ActiveBuilder.DrawRect(irect, fill);
        }

        DrawBoxShadows(boxShadows, rect, irect, radii, inset: true);

        if (pen is { Thickness: > 0 })
        {
            // Skia 同款：描边渐变按外扩半笔宽的包围盒解析相对坐标。
            var strokeBounds = rect.Rect.Inflate(pen.Thickness / 2);
            if (PaintMapper.HasUnsupportedDash(pen))
            {
                var model = hasRadius
                    ? ImpellerPathModelFactory.RoundedRect(rect)
                    : ImpellerPathModelFactory.Rectangle(rect.Rect);
                DrawDashedPolylineStroke(pen, strokeBounds, model.Flatten());
                return;
            }
            using var stroke = PaintMapper.TryCreateStroke(pen, _opacity, strokeBounds, InternalContext);
            if (stroke is not null)
            {
                if (hasRadius)
                    ActiveBuilder.DrawRoundedRect(irect, radii, stroke);
                else
                    ActiveBuilder.DrawRect(irect, stroke);
            }
        }
    }

    public void DrawEllipse(IBrush? brush, IPen? pen, Rect rect)
    {
        CountDraw();
        // Skia 对齐（decompiled 12.1.1 首行护栏）：空矩形不画。旧实现会把负
        // 宽高原样递给 DrawOval（native 行为未定义，Skia 是确定性无操作）。
        if (rect.Height <= 0 || rect.Width <= 0)
            return;

        var oval = ImpellerMatrixMapper.ToImpellerRect(rect);
        using var fill = PaintMapper.TryCreateFill(brush, _opacity, rect, InternalContext);
        if (fill is not null)
            ActiveBuilder.DrawOval(oval, fill);

        if (pen is { Thickness: > 0 })
        {
            var strokeBounds = rect.Inflate(pen.Thickness / 2);
            if (PaintMapper.HasUnsupportedDash(pen))
            {
                // [R1] 虚线椭圆描边：影子模型四段贝塞尔展平后切段。
                DrawDashedPolylineStroke(pen, strokeBounds, ImpellerPathModelFactory.Oval(rect).Flatten());
                return;
            }
            using var stroke = PaintMapper.TryCreateStroke(pen, _opacity, strokeBounds, InternalContext);
            if (stroke is not null)
                ActiveBuilder.DrawOval(oval, stroke);
        }
    }

    public void DrawGlyphRun(IBrush? foreground, IGlyphRunImpl glyphRun)
    {
        CountDraw();
        // Skia 对齐（decompiled 12.1.1：DrawGlyphRun 首行 `if (foreground == null) return;`）：
        // null 前景 = 不画。旧实现落进 Text 分部的 ToImpellerColor(null) → **黑字**，
        // 语义相反（"没刷子"绝不能画成实心黑）。
        if (foreground is null)
            return;

        if (GlyphRunHook is { } hook)
        {
            hook(foreground, glyphRun);
            return;
        }

        throw new NotSupportedException("字形串绘制归 I3 车道（Text 分部挂 GlyphRunHook）。");
    }

    public void DrawRegion(IBrush? brush, IPen? pen, IPlatformRenderInterfaceRegion region) =>
        throw new NotSupportedException("区域绘制需要 SupportsRegions（本后端声明 false）。");

    // ---- BoxShadows（[R1]，Skia DrawingContextImpl.DrawRectangle 镜像） ---------

    /// <summary>
    /// 逐个画 BoxShadow。非内嵌：Save → Clip(Difference，挖掉矩形本体) →
    /// 局部平移 offset → 画外扩(Spread)矩形，paint 带 Blur 图像滤镜——
    /// 与 Skia 的 BoxShadowFilter(SKImageFilter.CreateBlur)+同构序列一致；
    /// Impeller 无单体 DropShadow 图像滤镜，Blur∘(平移由 builder 承担) 等价。
    /// 内嵌：镜像 Skia 的 AreaCastingShadowInHole + DrawRoundedRectDifference。
    /// </summary>
    private void DrawBoxShadows(
        in BoxShadows boxShadows, in RoundedRect rect, ImpellerRect irect, ImpellerRoundingRadii radii, bool inset)
    {
        for (var i = 0; i < boxShadows.Count; i++)
        {
            var shadow = boxShadows[i];
            if (shadow == default || shadow.IsInset != inset)
                continue;

            var builder = ActiveBuilder;
            using var paint = ImpellerPaint.New();
            paint.SetColor(PaintMapper.ToImpellerColor(shadow.Color, _opacity));

            ImpellerImageFilter? blur = null;
            if (shadow.Blur > 0)
            {
                blur = EffectMapper.CreateBlurFilter(shadow.Blur);
                paint.SetImageFilter(blur);
            }

            try
            {
                var spread = shadow.Spread;
                if (!inset)
                {
                    builder.Save();
                    if (HasRadius(radii))
                    {
                        builder.ClipRoundedRect(irect, radii, ImpellerClipOperation.kImpellerClipOperationDifference);
                        var (outerRect, outerRadii) = ImpellerMatrixMapper.ToImpellerRounded(
                            rect.Rect.Inflate(spread), rect, spread);
                        builder.Translate((float)shadow.OffsetX, (float)shadow.OffsetY);
                        builder.DrawRoundedRect(outerRect, outerRadii, paint);
                    }
                    else
                    {
                        builder.ClipRect(irect, ImpellerClipOperation.kImpellerClipOperationDifference);
                        builder.Translate((float)shadow.OffsetX, (float)shadow.OffsetY);
                        builder.DrawRect(ImpellerMatrixMapper.ToImpellerRect(rect.Rect.Inflate(spread)), paint);
                    }
                    builder.Restore();
                }
                else
                {
                    // 内嵌：阴影投进洞里。outer = 洞矩形按模糊/相位/偏移外扩出的
                    // 「施影区」（AreaCastingShadowInHole，直角）；inner = 原圆角
                    // 矩形 Deflate(Spread)；Clip(Intersect) 后按 offset 平移，
                    // DrawRoundedRectDifference(outer, inner) 上阴影色。
                    var deflated = rect.Rect.Deflate(spread);
                    if (deflated.Width <= 0 || deflated.Height <= 0)
                        continue; // Spread 吃掉整个矩形：无可视内嵌阴影。
                    var hole = AreaCastingShadowInHole(rect.Rect, shadow.Blur, spread, shadow.OffsetX, shadow.OffsetY);
                    builder.Save();
                    builder.ClipRoundedRect(irect, radii, ImpellerClipOperation.kImpellerClipOperationIntersect);
                    var (innerRect, innerRadii) = ImpellerMatrixMapper.ToImpellerRounded(deflated, rect, -spread);
                    builder.Translate((float)shadow.OffsetX, (float)shadow.OffsetY);
                    builder.DrawRoundedRectDifference(
                        ImpellerMatrixMapper.ToImpellerRect(hole),
                        new ImpellerRoundingRadii(), // Skia：new SKRoundRect(rect) 无半径。
                        innerRect, innerRadii, paint);
                    builder.Restore();
                }
            }
            finally
            {
                blur?.Dispose(); // DL 记录按值拷贝并保留 native 引用（同 PushEffect 注释）。
            }
        }

        static bool HasRadius(in ImpellerRoundingRadii r) =>
            r.Top_left.X > 0 || r.Top_left.Y > 0 || r.Top_right.X > 0 || r.Top_right.Y > 0 ||
            r.Bottom_left.X > 0 || r.Bottom_left.Y > 0 || r.Bottom_right.X > 0 || r.Bottom_right.Y > 0;
    }

    /// <summary>Skia AreaCastingShadowInHole 逐行镜像：洞按模糊/负 spread 外扩，
    /// 再并入「按 −offset 平移后的自身」的并集。</summary>
    private static Rect AreaCastingShadowInHole(Rect hole, double blur, double spread, double offsetX, double offsetY)
    {
        var a = hole.Inflate(Math.Max(0, blur));
        if (spread < 0)
            a = a.Inflate(-spread);
        var b = new Rect(a.X - offsetX, a.Y - offsetY, a.Width, a.Height);
        return a.Union(b);
    }

    // ---- 虚线分段降级（[R1]） ---------------------------------------------------

    /// <summary>
    /// 任意 DashStyle 的描边降级：展平折线 → DashWalker 按相位切出 on-run →
    /// 逐段 DrawLine（画笔沿用原 pen 的 cap/join/刷子；Skia 路径效果同款
    /// 「每段以 pen 的线帽收边」语义）。一次性诊断记录（近似：段间拐角无 join）。
    /// </summary>
    private void DrawDashedPolylineStroke(IPen pen, Rect bounds, List<List<Point>> contours)
    {
        NoteOnce("dashed-stroke", "path dash unsupported in C API → segmented polyline fallback (Skia parity: lengths × thickness, odd arrays doubled)");
        using var paint = CreateStrokePaintIgnoringDash(pen, bounds);
        if (paint is null)
            return;
        var builder = ActiveBuilder;
        foreach (var (from, to) in DashWalker.Walk(contours, pen))
        {
            builder.DrawLine(
                ImpellerMatrixMapper.ToImpellerPoint(from),
                ImpellerMatrixMapper.ToImpellerPoint(to),
                paint);
        }
    }

    /// <summary>一次性诊断（评估 B-2 哲学：不崩、不静默，ProbeLog 只涨一行）。</summary>
    private static readonly HashSet<string> _notedOnce = new();

    internal static void NoteOnce(string topic, string detail)
    {
        lock (_notedOnce)
        {
            if (_notedOnce.Add(topic))
                ImpellerBackendDiagnostics.Note(topic, detail);
        }
    }

    // ---- 图层与裁剪 ------------------------------------------------------------

    public IDrawingContextLayerImpl CreateLayer(PixelSize size) =>
        new ImpellerOffscreenLayerImpl(size, Dpi);

    private Vector Dpi => new(96, 96); // 离屏 DL 空间的逻辑 DPI；I4 窗口路径按窗口 DPI 另建

    public void PushClip(Rect clip)
    {
        var builder = ActiveBuilder;
        builder.Save();
        _pushFrames.Push(new PushFrame { Builder = builder, Kind = FrameKind.Restore });
        _pushDepth++;
        builder.ClipRect(
            ImpellerMatrixMapper.ToImpellerRect(clip), ImpellerClipOperation.kImpellerClipOperationIntersect);
    }

    public void PushClip(RoundedRect clip)
    {
        var builder = ActiveBuilder;
        var (rect, radii) = ImpellerMatrixMapper.ToImpellerRounded(clip);
        builder.Save();
        _pushFrames.Push(new PushFrame { Builder = builder, Kind = FrameKind.Restore });
        _pushDepth++;
        builder.ClipRoundedRect(rect, radii, ImpellerClipOperation.kImpellerClipOperationIntersect);
    }

    public void PushClip(IPlatformRenderInterfaceRegion region) =>
        throw new NotSupportedException("区域裁剪需要 SupportsRegions（本后端声明 false）。");

    public void PopClip() => PopPushed(FrameKind.Restore);

    public void PushLayer(Rect bounds)
    {
        // [R1] Skia 语义：SaveLayer 本身就是一个 save 级（null paint，无调制）。
        var builder = ActiveBuilder;
        builder.SaveLayer(ImpellerMatrixMapper.ToImpellerRect(bounds), paint: null, backdrop: null);
        _pushFrames.Push(new PushFrame { Builder = builder, Kind = FrameKind.Restore });
        _pushDepth++;
    }

    public void PopLayer() => PopPushed(FrameKind.Restore);

    public void PushOpacity(double opacity, Rect? bounds)
    {
        var clamped = Math.Clamp(opacity, 0, 1);
        _opacityStack.Push(_opacity);

        // [R1] Skia 双路：默认代数式（不建层）；RequiresFullOpacityHandling==true
        // 才建层（白色×alpha 调制，见类注释——为什么不是 Skia 字面的黑色）。
        if (InternalRenderOptions.RequiresFullOpacityHandling == true)
        {
            var layerAlpha = Math.Clamp(_opacity * clamped, 0, 1);
            var builder = ActiveBuilder;
            using var paint = ImpellerPaint.New();
            paint.SetColor(PaintMapper.ToImpellerColor(Colors.White, layerAlpha));
            builder.SaveLayer(
                ImpellerMatrixMapper.ToImpellerRect(bounds ?? _targetBounds), paint, backdrop: null);
            _pushFrames.Push(new PushFrame { Builder = builder, Kind = FrameKind.Restore });
            _pushDepth++;
            _opacity = 1.0; // 层已折过不透明度，内部画笔不再乘。
        }
        else
        {
            _pushFrames.Push(new PushFrame { Builder = ActiveBuilder, Kind = FrameKind.OpacityAlgebraic });
            _pushDepth++;
            _opacity *= clamped;
        }

        InternalCurrentOpacity = _opacity; // I2 缝隙
    }

    public void PopOpacity()
    {
        if (_opacityStack.Count > 0)
            _opacity = _opacityStack.Pop();
        InternalCurrentOpacity = _opacity; // I2 缝隙
        PopPushed(FrameKind.OpacityAlgebraic, FrameKind.Restore);
    }

    /// <summary>
    /// [R1] 不透明度掩码（Skia PushOpacityMask/PopOpacityMask 镜像）：
    /// Push = SaveLayer(bounds)（内容层），记录掩码刷与**当时**变换；
    /// Pop = SaveLayer(DstIn) → 在 Push 时刻的变换下 DrawPaint(掩码) →
    /// Restore×2（DstIn 层随 Restore 丢弃临时变换，再弹内容层）。
    /// 掩码刷经 InternalBrushPainter（纯色/渐变均可）。
    /// </summary>
    public void PushOpacityMask(IBrush mask, Rect bounds)
    {
        ArgumentNullException.ThrowIfNull(mask);
        var builder = ActiveBuilder;
        builder.SaveLayer(ImpellerMatrixMapper.ToImpellerRect(bounds), paint: null, backdrop: null);
        _maskFrames.Push(new MaskFrame { Mask = mask, Bounds = bounds, PushTimeTransform = _transform });
        _pushFrames.Push(new PushFrame { Builder = builder, Kind = FrameKind.OpacityMask });
        _pushDepth++;
    }

    public void PopOpacityMask()
    {
        var pushed = PopPushed(FrameKind.OpacityMask);
        var frame = _maskFrames.Pop();
        var builder = pushed.Builder; // 与 Push 同一 builder（防效果边界切换）。

        using var dstIn = ImpellerPaint.New();
        dstIn.SetBlendMode(ImpellerBlendMode.kImpellerBlendModeDestinationIn);
        builder.SaveLayer(BigLayerBounds, dstIn, backdrop: null);
        builder.SetTransform(ImpellerMatrixMapper.ToImpeller(frame.PushTimeTransform)); // 掩码画在 Push 时刻的空间（随 Restore 丢弃）
        using var maskPaint = InternalBrushPainter!(frame.Mask, frame.Bounds);
        builder.DrawPaint(maskPaint);
        builder.Restore(); // DstIn 层（含临时变换）
        builder.Restore(); // Push 的内容层
    }

    /// <summary>
    /// [L29 2026-11-23 / lane-queue L13-F2] 几何裁剪 = **掩码仿真**，不再调
    /// builder.ClipPath：impeller 3.50 native 的 ClipPath 实测把任意路径退化成
    /// 其包围盒矩形（16 方向径向采样：cubic/quad 椭圆、纯 LineTo 折线、原生
    /// AddOval 全部裁成 bbox——证据见 docs/audits/2026-11-23-L29-impeller-fixes.md
    /// 与 tests/Avalonia.Impeller.Tests/L13/L29NativeClipCharacterizationTests），
    /// 对角向裁剪区最多偏大 √2−1≈41%。而 DrawPath
    /// 消费同一路径是真曲线。
    ///
    /// 修法：借 PopOpacityMask 已被像素级证实的双层结构——
    /// Push = SaveLayer(几何包围盒)（内容层），Pop = SaveLayer(DstIn) → 在 Push
    /// 时刻变换下 DrawPath(fill 路径, 白) → Restore×2。掩码层的白填充实测渲出
    /// 真椭圆（mask-double-layer 探针：16 方向半径全部 ≈1.0）。
    /// Skia 语义对齐：decompiled 12.1.1 的 PushGeometryClip 是
    /// ClipPath(FillPath, antialias: **true**)——AA 掩膜与 Skia 的 AA 裁剪同义。
    /// 已知近似（诚实边界，与 PushOpacityMask 同类）：作用域内非 SourceOver 的
    /// 位图混合（RenderOptions.BitmapBlendingMode）在层内对透明合成再 SourceOver
    /// 回贴，与"真裁剪下直对底图混合"有边缘语义差；层化本身多一张离屏层的成本。
    /// 矩形/圆角矩形裁剪（PushClip 两重载）不受影响——ClipRect/ClipRoundedRect
    /// native 原语本身正确（clip 对拍场景在案的 PASS）。
    /// </summary>
    public void PushGeometryClip(IGeometryImpl clip)
    {
        if (clip is not ImpellerGeometryImpl impeller)
            throw new NotSupportedException($"几何裁剪需要 ImpellerGeometryImpl（收到 {clip.GetType().Name}）。");
        var builder = ActiveBuilder;
        _pushDepth++;
        // [RenderParity 2026-11-21] Skia 的 PushGeometryClip 裁的是 FillPath
        // （decompiled 真值 ClipPath(FillPath)）——未填充轮廓不构成裁剪区。
        // 无 Filled 轮廓：Skia 空 FillPath = 裁掉一切；零矩形 ClipRect 达成同一
        // 确定性语义（ClipRect native 原语正确，无需掩码）。
        if (!impeller.HasFilledFigures)
        {
            builder.Save();
            _pushFrames.Push(new PushFrame { Builder = builder, Kind = FrameKind.Restore });
            builder.ClipRect(
                new ImpellerRect { X = 0f, Y = 0f, Width = 0f, Height = 0f },
                ImpellerClipOperation.kImpellerClipOperationIntersect);
            return;
        }

        NoteOnce("geometry-clip-mask",
            "native ClipPath degenerates to path bounds (impeller 3.50, L13-F2) → geometry clips emulated " +
            "via SaveLayer+DstIn path mask (Skia parity: AA clip; see docs/audits/2026-11-23-L29-impeller-fixes.md)");

        // 内容层：bounds 用几何的保守包围盒（含控制点 ⊇ fill 路径形状）——层裁掉
        // 的只会是被掩码裁掉的区域，语义 = 掩码 ∩ bounds = 掩码。
        builder.SaveLayer(
            ImpellerMatrixMapper.ToImpellerRect(impeller.Bounds), paint: null, backdrop: null);
        _geometryClipFrames.Push(new GeometryClipFrame
        {
            FillPath = impeller.Model.ToImpellerPath(fillOnly: true), // 帧自有副本（寿命见类注释）
            PushTimeTransform = _transform,
        });
        _pushFrames.Push(new PushFrame { Builder = builder, Kind = FrameKind.GeometryClip });
    }

    public void PopGeometryClip()
    {
        // 两种 Push 形态都合法：有 Filled 轮廓 = 掩码仿真帧（GeometryClip，
        // 本方法自己收两层）；无 Filled 轮廓 = 零矩形确定性裁剪帧（Restore，
        // PopPushed 收一级——与旧实现同一形状）。
        var pushed = PopPushed(FrameKind.GeometryClip, FrameKind.Restore);
        if (pushed.Kind != FrameKind.GeometryClip)
            return; // 零矩形确定性裁剪帧：PopPushed 已收 Restore，没有掩码帧要收。
        var frame = _geometryClipFrames.Pop();
        var builder = pushed.Builder; // 与 Push 同一 builder（防效果边界切换）。
        try
        {
            using var dstIn = ImpellerPaint.New();
            dstIn.SetBlendMode(ImpellerBlendMode.kImpellerBlendModeDestinationIn);
            builder.SaveLayer(BigLayerBounds, dstIn, backdrop: null);
            builder.SetTransform(ImpellerMatrixMapper.ToImpeller(frame.PushTimeTransform)); // 掩码画在 Push 时刻的空间（随 Restore 丢弃）
            using var maskPaint = ImpellerPaint.New();
            maskPaint.SetColor(PaintMapper.ToImpellerColor(Colors.White));
            builder.DrawPath(frame.FillPath, maskPaint);
            builder.Restore(); // DstIn 掩码层（含临时变换）
            builder.Restore(); // Push 的内容层
        }
        finally
        {
            frame.FillPath.Dispose(); // 帧自有路径随帧释放
        }
    }

    public void PushRenderOptions(RenderOptions renderOptions)
    {
        _renderOptionsStack.Push(InternalRenderOptions);
        // [R1] Skia 同款 MergeWith：只在未指定（Unspecified）的槽上采纳新值。
        InternalRenderOptions = InternalRenderOptions.MergeWith(renderOptions);
    }

    public void PopRenderOptions()
    {
        if (_renderOptionsStack.Count > 0)
            InternalRenderOptions = _renderOptionsStack.Pop();
    }

    public void PushTextOptions(TextOptions textOptions)
    {
        // [RenderParity 2026-11-21] Skia 对齐（decompiled 12.1.1：PushTextOptions
        // 与 PushRenderOptions 同型——压栈 + MergeWith 只填 Unspecified 槽）。
        // 旧实现是纯 no-op：嵌套的 PushTextOptions(Unspecified) 会**丢失**
        // 外层显式设置，Pop 后也无法还原。本后端的段落绘制暂不消费这些旋钮
        // （ImpellerParagraphStyle 无对应入口，诚实边界见 README），但状态机
        // 必须先对——Text 分部/未来车道经 InternalTextOptions 读取。
        _textOptionsStack.Push(InternalTextOptions);
        InternalTextOptions = InternalTextOptions.MergeWith(textOptions);
    }

    public void PopTextOptions()
    {
        if (_textOptionsStack.Count > 0)
            InternalTextOptions = _textOptionsStack.Pop();
    }

    private readonly Stack<TextOptions> _textOptionsStack = new();

    public object? GetFeature(Type t) => null;

    // ---- 生命周期 --------------------------------------------------------------

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // 未配对 PushEffect(DropShadow) 的防御：嵌套 builder 是本侧 native 引用，
        // 不收就泄漏（未回放的内容随它一起丢弃——未配对用法本来就是坏用法）。
        while (_pendingEffects.Count > 0)
            _pendingEffects.Pop().NestedBuilder?.Dispose();

        // 未配对的 Push 泄漏防御：弹回基线，保证 DL 结构合法。
        if (_pushDepth > 0)
            _builder.RestoreToCount(_baseSaveCount);

        // [L29 2026-11-23] 未配对的几何裁剪帧持有自有 native 路径——防御性释放
        //（掩码未应用的内容随层展开丢弃，与其它未配对 Push 的降级一致）。
        while (_geometryClipFrames.Count > 0)
            _geometryClipFrames.Pop().FillPath.Dispose();

        var dl = _builder.CreateDisplayListNew();
        // 失败路径守卫（L152 2026-12-17）：回调（窗口 present / 离屏读回）抛异常时
        // 此前会跳过下面两件清理——builder 是 native 引用、录制作用域持着 GL
        // current 与离屏锁，二者泄漏就是永久挂锁。收敛后的异常照旧上抛（compositor
        // 的 NotReady 等待分支），但清理必须在 finally 里先完成。
        // L189 诊断保真（2026-12-17）：清理段自身的失败**不得覆盖最先失败**。
        // 旧写法在 finally 里直调两段，任何一段抛都会顶掉回调的异常——而回调收敛后
        // 是 compositor 唯一认识的 RenderTargetNotReadyException，被例如锁异常顶掉
        // 就会重新爬进渲染循环。现在逐段兜住、后到失败只记诊断，最终上抛始终是
        // 最先那条（ExceptionDispatchInfo 保留其原始栈）。
        Exception? failure = null;
        try
        {
            _onDisplayListBuilt?.Invoke(dl);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            try
            {
                _builder.Dispose();
            }
            catch (Exception ex)
            {
                failure ??= ex;
                ImpellerBackendDiagnostics.Note("drawing-context",
                    $"builder dispose threw {ex.GetType().Name}: {ex.Message} → contained (first failure kept)");
            }

            try
            {
                _onScopeDisposed?.Invoke(); // [L29/L13-F1] 最后释放录制借出作用域（GL current/离屏锁）
            }
            catch (Exception ex)
            {
                failure ??= ex;
                ImpellerBackendDiagnostics.Note("drawing-context",
                    $"recording scope dispose threw {ex.GetType().Name}: {ex.Message} → contained (first failure kept)");
            }
        }

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private PushFrame PopPushed(params FrameKind[] expected)
    {
        if (_pushDepth <= 0 || _pushFrames.Count == 0)
            throw new InvalidOperationException("Pop 没有配对的 Push。");
        var frame = _pushFrames.Pop();
        if (Array.IndexOf(expected, frame.Kind) < 0)
            throw new InvalidOperationException(
                $"Pop 类型不匹配（期待 {string.Join("/", expected)}，实际 {frame.Kind}）。");
        _pushDepth--;
        if (frame.Kind == FrameKind.Restore)
            frame.Builder.Restore();
        return frame;
    }

    private ImpellerPaint? CreateStrokePaintIgnoringDash(IPen pen, Rect bounds)
    {
        var paint = ImpellerPaint.New();
        paint.SetDrawStyle(ImpellerDrawStyle.kImpellerDrawStyleStroke);
        paint.SetStrokeWidth((float)pen.Thickness);
        paint.SetStrokeCap(PaintMapper.MapCap(pen.LineCap));
        paint.SetStrokeJoin(PaintMapper.MapJoin(pen.LineJoin));
        paint.SetStrokeMiter((float)pen.MiterLimit);
        if (pen.Brush is ISolidColorBrush solid)
        {
            paint.SetColor(PaintMapper.ToImpellerColor(solid.Color, solid.Opacity * _opacity));
            return paint;
        }

        // 渐变描边的虚线特例：走通用 ColorSource 路径。不透明度单次落点
        // （RenderParity 2026-11-21）：整份乘子烘进停止点（MapGradientStops），
        // paint 取全不透明白（见 PaintMapper.ApplyCommon 同款论证）。
        var source = PaintMapper.TryCreateColorSource(pen.Brush!, bounds, pen.Brush.Opacity * _opacity);
        if (source is not null)
        {
            paint.SetColor(PaintMapper.ToImpellerColor(Colors.White));
            paint.SetColorSource(source);
            return paint;
        }

        // 位图刷 + 虚线描边（车道 A-3，2026-11-20）：与上方渐变虚线特例同构——
        // 分段降级每段是 DrawLine，着色源按 bounds 解析的纹理映射与几何无关，
        // 所以一份按包围盒装配的图像着色源对每一段都正确（Skia 的 dash
        // SKPathEffect + tile shader 采样也是同一条 shader 矩阵贯穿全路径）。
        // 需要 GPU context：没有时 TryApplyImageBrush 内部会发一次性诊断
        // （image-brush:no-context）并返回 false——诚实跳过，不静默消失。
        if (pen.Brush is IImageBrush imageBrush)
        {
            if (PaintMapper.TryApplyImageBrush(paint, imageBrush, _opacity, bounds, InternalContext))
                return paint;
            paint.Dispose();
            return null;
        }

        // 其余未映射刷族：丢弃 paint、调用方按 null 跳过（与填充路径同款诚实降级）。
        paint.Dispose();
        return null;
    }
}
