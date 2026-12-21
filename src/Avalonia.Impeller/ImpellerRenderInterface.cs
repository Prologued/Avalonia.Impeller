using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Impeller.Platform;
using NImpeller;
using RenderTargetSceneInfo = Avalonia.Platform.IRenderTarget.RenderTargetSceneInfo;

namespace Avalonia.Impeller;

// ============================================================================
// IPlatformRenderInterface 实现（I1 车道核心；成员归属见各行 [I2]/[I3]/[I4] 注记）。
//
// 编译面注记：Avalonia 12.1 的 **ref** 程序集给不稳定契约接口埋了 internal
// 哨兵成员（CS0535 "(not implementable by user code)"），lib 程序集是干净的
// ——本工程经 csproj 的 ExcludeAssets="compile" + HintPath(lib) 方案编译
// （该方案与实测结论由 2026-11-17 批次共同核实）。
//
// 跨车道挂接（I2/I3 在自己的文件里赋值，勿改本文件）：
//   BitmapHooks  —— I2：位图装载/可写位图/缩放（LoadBitmap* / CreateWriteable* / Resize）
//   TextHooks    —— I3：字形串构造 + 字形几何（CreateGlyphRun / BuildGlyphRunGeometry）
// ============================================================================

/// <summary>I2 车道位图能力挂接（全部可选；未挂时对应成员抛 NotSupportedException）。</summary>
public sealed class ImpellerBitmapHooks
{
    public Func<Stream, IBitmapImpl>? StreamBitmapLoader { get; init; }

    public Func<string, IBitmapImpl>? FileBitmapLoader { get; init; }

    public Func<PixelFormat, AlphaFormat, IntPtr, PixelSize, Vector, int, IBitmapImpl>?
        MemoryBitmapLoader { get; init; }

    public Func<PixelSize, Vector, PixelFormat, AlphaFormat, IWriteableBitmapImpl>?
        WriteableBitmapFactory { get; init; }

    /// <summary>车道 A-1（2026-11-20）：LoadWriteableBitmap(Stream) 的装载钩子
    /// （PNG 解码 → 可写副本）。ToWidth/ToHeight 共用本钩子装载后走
    /// <see cref="WriteableBitmapResizer"/> 等比缩放。</summary>
    public Func<Stream, IWriteableBitmapImpl>? WriteableStreamBitmapLoader { get; init; }

    /// <summary>车道 A-1：LoadWriteableBitmap(string) 的装载钩子。</summary>
    public Func<string, IWriteableBitmapImpl>? WriteableFileBitmapLoader { get; init; }

    /// <summary>车道 A-1：可写位图等比缩放钩子（ToWidth/ToHeight 用）。</summary>
    public Func<IWriteableBitmapImpl, PixelSize, BitmapInterpolationMode, IWriteableBitmapImpl>?
        WriteableBitmapResizer { get; init; }

    public Func<IBitmapImpl, PixelSize, BitmapInterpolationMode, IBitmapImpl>? BitmapResizer { get; init; }
}

/// <summary>I3 车道文本能力挂接。</summary>
public sealed class ImpellerTextHooks
{
    public Func<GlyphTypeface, double, IReadOnlyList<GlyphInfo>, Point, IGlyphRunImpl>? GlyphRunFactory
    {
        get;
        init;
    }

    public Func<GlyphRun, IGeometryImpl>? GlyphRunGeometryBuilder { get; init; }
}

public sealed class ImpellerRenderInterface : IPlatformRenderInterface, IDisposable
{
    private readonly ImpellerContext? _injectedContext;
    private readonly bool _probedEagerly;
    private ImpellerContext? _probedContext;
    private readonly string[] _startupReport;

    /// <summary>无参构造（组合根的默认入口）：**不再自建 GPU context**。
    /// 2026-11-18 R2 前这里会立刻跑 Vulkan→GLES 探测、在激活时多出一个
    /// 后端不匹配的重型 context（Vulkan 管线预热 + 与窗口 GLES context
    /// 语义串味，评估 B-8）；窗口呈现的 context 由每个窗口的
    /// ImpellerWindowSurface 自建。<see cref="Context"/> 的解析顺序变为：
    /// 活着的窗口 context（ImpellerContextLifetime.Latest）→ 注入 context →
    /// null（离屏 DL 路径照常可用；位图纹理上传在窗口出现前不可用并诚实
    /// 报错——此前用 Vulkan context 造的纹理本就消费不了，属静默坏路径）。
    /// 需要立刻持有探测 context 的旧语义用 <c>new ImpellerRenderInterface(
    /// probeForContext: true)</c>。</summary>
    public ImpellerRenderInterface()
    {
        _injectedContext = null;
        _startupReport = new[]
        {
            "context: 窗口优先（ImpellerContextLifetime.Latest），不自建探测 context（R2 B-8 归一）。",
        };
    }

    /// <summary>注入已有 context（离屏/诊断路径复用）。</summary>
    public ImpellerRenderInterface(ImpellerContext context)
    {
        _injectedContext = context;
        _startupReport = new[] { "context: 外部注入。" };
    }

    internal ImpellerRenderInterface(bool probeForContext)
    {
        _probedEagerly = probeForContext;
        if (!probeForContext)
        {
            _startupReport = new[] { "context: 显式跳过探测（纯 CPU 几何路径）。" };
            return;
        }

        var (created, report) = ImpellerContextFactory.TryCreateDefault();
        _probedContext = created;
        _startupReport = report;
    }

    /// <summary>启动/探测报告（多行；进诊断日志用）。</summary>
    public IReadOnlyList<string> StartupReport => _startupReport;

    /// <summary>当前可用的 GPU context：优先活着的窗口 context（与呈现
    /// 同源、同后端），其次注入 context，再次（旧语义构造时）探测 context；
    /// 都没有则 null（几何/文本仍可用）。</summary>
    public ImpellerContext? Context =>
        ImpellerContextLifetime.Latest
        ?? _injectedContext
        ?? (_probedEagerly ? _probedContext : null);

    /// <summary>device-lost 上报接缝：C SDK 未给回调，窗口路径也拿不到
    /// EGL 的 lost 标记——先留接缝（测试可注入；未来接 EGL CONTEXT_LOST/
    /// ANGLE device-lost 时挂这里），默认恒 false（现状：丢失永不上报，
    /// 丢帧循环不自愈，见评估 B 项注记）。</summary>
    internal static Func<bool>? DeviceLostHook;

    /// <summary>I2 车道挂接（在其自己的文件里 new 时赋值）。</summary>
    public ImpellerBitmapHooks? BitmapHooks { get; set; }

    /// <summary>I3 车道挂接。</summary>
    public ImpellerTextHooks? TextHooks { get; set; }

    public void Dispose()
    {
        // 只释放自己拥有的探测 context；窗口 context 归 ImpellerWindowSurface，
        // 注入 context 归注入方。无参构造（默认）两者皆无。
        if (_probedEagerly)
            _probedContext?.Dispose();
    }

    // ---- 几何（I1：完整实现） --------------------------------------------------

    public IGeometryImpl CreateEllipseGeometry(Rect rect) => new ImpellerEllipseGeometryImpl(rect);

    public IGeometryImpl CreateLineGeometry(Point p1, Point p2) => new ImpellerLineGeometryImpl(p1, p2);

    public IGeometryImpl CreateRectangleGeometry(Rect rect) => new ImpellerRectangleGeometryImpl(rect);

    public IStreamGeometryImpl CreateStreamGeometry() => new ImpellerStreamGeometryImpl();

    /// <summary>12.2 新增接口成员：一次性几何构建器。构建器与
    /// ImpellerStreamGeometryImpl.Open() 共用同一影子模型写入器；源几何忽略
    /// （Impeller C API 无"从已有几何续写"路径）。</summary>
    public IStreamGeometryBuilder CreateStreamGeometryBuilder(IGeometryImpl? source) =>
        new ImpellerStreamGeometryImpl().CreateBuilder();

    public IGeometryImpl CreateGeometryGroup(FillRule fillRule, IReadOnlyList<IGeometryImpl> children) =>
        // 影子模型支持多轮廓：把子几何的轮廓合进一个模型，fillRule 用组规则。
        ImpellerGeometryGroupImpl.Create(fillRule, children);

    public IGeometryImpl CreateCombinedGeometry(GeometryCombineMode combineMode, IGeometryImpl g1, IGeometryImpl g2)
    {
        // [I4 集成收口 2026-11-18] 布尔运算 impeller C API 没有（原设计诚实抛
        // NSE）——但 Fluent 主题模板自带 CombinedGeometry，实测 impeller 模式下
        // 应用启动即崩在组合器序列化（XamlLoad 之后第一帧）。集成裁决：不崩
        // 优先，退化为 g1（Exclude/Intersect/Xor 视觉不精确、Union 少一半
        // 形状——都比整个应用死掉好）。一次性诊断记录，别让 ProbeLog 涨。
        if (!_combinedGeometryFallbackNoted)
        {
            _combinedGeometryFallbackNoted = true;
            ImpellerBackendDiagnostics.Note("combined-geometry",
                $"boolean ops unsupported → fallback to g1 (mode={combineMode}); Fluent templates use CombinedGeometry");
        }
        return g1;
    }

    private static bool _combinedGeometryFallbackNoted;

    public IGeometryImpl BuildGlyphRunGeometry(GlyphRun glyphRun) =>
        TextHooks?.GlyphRunGeometryBuilder is { } build
            ? build(glyphRun)
            : throw new NotSupportedException("字形几何归 I3 车道（TextHooks.GlyphRunGeometryBuilder）。");

    // ---- 位图家族（I2 车道；未挂接诚实失败） -----------------------------------

    public IRenderTargetBitmapImpl CreateRenderTargetBitmap(PixelSize size, Vector dpi) =>
        // I1 离屏路径：DL 记录式（像素导出不可用，见 ImpellerRenderTargetBitmapImpl 注释）。
        // context 走属性解析（窗口优先）——RTB 的 DL 最终回放进某个窗口，
        // 其纹理必须出自窗口同源 context（B-8）。
        new ImpellerRenderTargetBitmapImpl(size, dpi, Context);

    public IWriteableBitmapImpl CreateWriteableBitmap(PixelSize size, Vector dpi, PixelFormat format,
        AlphaFormat alphaFormat) =>
        BitmapHooks?.WriteableBitmapFactory is { } f
            ? f(size, dpi, format, alphaFormat)
            : throw new NotSupportedException("可写位图归 I2 车道（BitmapHooks.WriteableBitmapFactory）。");

    public IBitmapImpl LoadBitmap(string fileName) =>
        BitmapHooks?.FileBitmapLoader is { } f
            ? f(fileName)
            : throw new NotSupportedException("位图装载归 I2 车道（BitmapHooks.FileBitmapLoader）。");

    public IBitmapImpl LoadBitmap(Stream stream) =>
        BitmapHooks?.StreamBitmapLoader is { } f
            ? f(stream)
            : throw new NotSupportedException("位图装载归 I2 车道（BitmapHooks.StreamBitmapLoader）。");

    // 车道 A-1（2026-11-20）：四个 LoadWriteableBitmap* 不再恒 NSE——
    // new WriteableBitmap(pngStream) 类用法此前直接炸。经 BitmapHooks 的
    // 可写装载钩子（PNG 解码 → 可写副本），ToWidth/ToHeight 与 LoadBitmapToWidth
    // 的 ResizeOr 同式保持宽高比（Skia 参照：等比缩放后取整尺寸）。

    public IWriteableBitmapImpl LoadWriteableBitmapToWidth(Stream stream, int width,
        BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality) =>
        BitmapHooks?.WriteableStreamBitmapLoader is { } load
            ? ResizeWriteableOr(load(stream), width, null, interpolationMode)
            : throw new NotSupportedException("可写位图装载归 I2 车道（BitmapHooks.WriteableStreamBitmapLoader）。");

    public IWriteableBitmapImpl LoadWriteableBitmapToHeight(Stream stream, int height,
        BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality) =>
        BitmapHooks?.WriteableStreamBitmapLoader is { } load
            ? ResizeWriteableOr(load(stream), null, height, interpolationMode)
            : throw new NotSupportedException("可写位图装载归 I2 车道（BitmapHooks.WriteableStreamBitmapLoader）。");

    public IWriteableBitmapImpl LoadWriteableBitmap(string fileName) =>
        BitmapHooks?.WriteableFileBitmapLoader is { } f
            ? f(fileName)
            : throw new NotSupportedException("可写位图装载归 I2 车道（BitmapHooks.WriteableFileBitmapLoader）。");

    public IWriteableBitmapImpl LoadWriteableBitmap(Stream stream) =>
        BitmapHooks?.WriteableStreamBitmapLoader is { } f
            ? f(stream)
            : throw new NotSupportedException("可写位图装载归 I2 车道（BitmapHooks.WriteableStreamBitmapLoader）。");

    public IBitmapImpl LoadBitmapToWidth(Stream stream, int width,
        BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality) =>
        BitmapHooks?.StreamBitmapLoader is { } load
            ? ResizeOr(load(stream), width, null, interpolationMode)
            : throw new NotSupportedException("位图装载归 I2 车道（BitmapHooks）。");

    public IBitmapImpl LoadBitmapToHeight(Stream stream, int height,
        BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality) =>
        BitmapHooks?.StreamBitmapLoader is { } load
            ? ResizeOr(load(stream), null, height, interpolationMode)
            : throw new NotSupportedException("位图装载归 I2 车道（BitmapHooks）。");

    public IBitmapImpl ResizeBitmap(IBitmapImpl bitmapImpl, PixelSize destinationSize,
        BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality) =>
        BitmapHooks?.BitmapResizer is { } r
            ? r(bitmapImpl, destinationSize, interpolationMode)
            : throw new NotSupportedException("位图缩放归 I2 车道（BitmapHooks.BitmapResizer）。");

    public IBitmapImpl LoadBitmap(PixelFormat format, AlphaFormat alphaFormat, IntPtr data, PixelSize size,
        Vector dpi, int stride) =>
        BitmapHooks?.MemoryBitmapLoader is { } f
            ? f(format, alphaFormat, data, size, dpi, stride)
            : throw new NotSupportedException("内存位图装载归 I2 车道（BitmapHooks.MemoryBitmapLoader）。");

    private IBitmapImpl ResizeOr(IBitmapImpl source, int? width, int? height,
        BitmapInterpolationMode interpolation)
    {
        if (BitmapHooks?.BitmapResizer is { } r)
        {
            double sx = width is { } w ? (double)w / Math.Max(1, source.PixelSize.Width) : 1;
            double sy = height is { } h ? (double)h / Math.Max(1, source.PixelSize.Height) : sx;
            var scale = width is null ? sy : sx;
            return r(source, new PixelSize(
                Math.Max(1, (int)(source.PixelSize.Width * scale)),
                Math.Max(1, (int)(source.PixelSize.Height * scale))), interpolation);
        }

        return source; // 无缩放器时按原尺寸返回（比崩溃诚实，宽度语义丢失已由 NSE 路径覆盖）
    }

    /// <summary>车道 A-1：可写位图的 ToWidth/ToHeight 等比目标尺寸（与
    /// <see cref="ResizeOr"/> 同式——指宽按宽算比例，指高按高算，另一维跟随）。</summary>
    private IWriteableBitmapImpl ResizeWriteableOr(IWriteableBitmapImpl source, int? width, int? height,
        BitmapInterpolationMode interpolation)
    {
        if (BitmapHooks?.WriteableBitmapResizer is { } r)
        {
            double sx = width is { } w ? (double)w / Math.Max(1, source.PixelSize.Width) : 1;
            double sy = height is { } h ? (double)h / Math.Max(1, source.PixelSize.Height) : sx;
            var scale = width is null ? sy : sx;
            return r(source, new PixelSize(
                Math.Max(1, (int)(source.PixelSize.Width * scale)),
                Math.Max(1, (int)(source.PixelSize.Height * scale))), interpolation);
        }

        return source; // 无缩放器：原尺寸可写副本（比崩溃诚实，与 ResizeOr 同款降级）
    }

    // ---- 文本（I3 车道） --------------------------------------------------------

    public IGlyphRunImpl CreateGlyphRun(GlyphTypeface glyphTypeface, double fontRenderingEmSize,
        IReadOnlyList<GlyphInfo> glyphInfos, Point baselineOrigin) =>
        TextHooks?.GlyphRunFactory is { } f
            ? f(glyphTypeface, fontRenderingEmSize, glyphInfos, baselineOrigin)
            : throw new NotSupportedException("字形串归 I3 车道（TextHooks.GlyphRunFactory）。");

    // ---- 上下文与能力 ----------------------------------------------------------

    public IPlatformRenderInterfaceContext CreateBackendContext(IPlatformGraphicsContext? graphicsApiContext)
    {
        // [I4 已接线] 窗口的平台图形上下文（win=ANGLE IGlContext）传下去，
        // CreateRenderTarget 建窗口呈现时要用它建 GLES context / 交换链。
        // 诊断：冒烟要区分"backend context 没建"和"建了但 target 没建"。
        ImpellerBackendDiagnostics.Note("backend-context",
            $"created (graphicsApiContext={graphicsApiContext?.GetType().Name ?? "null"})");
        return new RenderInterfaceContext(this, graphicsApiContext);
    }

    public bool SupportsIndividualRoundRects => true;

    public AlphaFormat DefaultAlphaFormat => AlphaFormat.Premul;

    public PixelFormat DefaultPixelFormat => PixelFormat.Rgba8888;

    /// <summary>
    /// 本后端能**装载/转换**的宿主像素格式。P1-11（2026-11-18）：此前只报
    /// Rgba8888，而 <see cref="Media.PixelConverters"/> 实际支持 7 种
    /// （Rgba8888/Bgra8888/Rgb32/Rgb565/Bgr24/Rgb24/Bgr32）——于是
    /// <c>WriteableBitmap(Bgra8888)</c>、Skia 风格解码器的 Bgra 输出等真实请求
    /// 在能力询问处就被判"不支持"。现在这里直接委托给同一张真值表：两处永不漂移。
    /// <para>
    /// 注意语义边界：这是 **LoadBitmap / CreateWriteableBitmap 的入参格式**支持，
    /// 不是 GPU 纹理格式（NImpeller 3.50.0.1 只有 kImpellerPixelFormatRGBA8888；
    /// 转换在 <see cref="Media.PixelConverters"/> 里做）。
    /// </para>
    /// </summary>
    public bool IsSupportedBitmapPixelFormat(PixelFormat format) =>
        Media.PixelConverters.IsSupported(format);

    public bool SupportsRegions => false;

    public IPlatformRenderInterfaceRegion CreateRegion() =>
        throw new NotSupportedException("区域不支持（SupportsRegions=false）。");

    private sealed class RenderInterfaceContext : IPlatformRenderInterfaceContext
    {
        private readonly ImpellerRenderInterface _owner;
        private readonly IPlatformGraphicsContext? _graphicsContext;
        private ImpellerContext? _windowContext;

        public RenderInterfaceContext(ImpellerRenderInterface owner,
            IPlatformGraphicsContext? graphicsContext)
        {
            _owner = owner;
            _graphicsContext = graphicsContext;
        }

        /// <summary>
        /// [L11 2026-11-23] surfaces 就绪询问的诚实实现（此前吃接口 DIM 的恒
        /// true）。谓词本体在 <see cref="ImpellerRenderTargetReadiness"/>（纯函数，
        /// 逐字镜像 TryCreate 的 surfaces 类型要求）；false 分支补齐 P0-3 的两条
        /// 可观测出口，保持与旧 NotReady-替身路径等价的诚实面：
        /// ① <c>RecordWindowFailure</c>（一次性）——状态栏仍是「selected but
        /// window failed: …」而不是裸 "Impeller" 配空窗；
        /// ② <c>ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow</c>
        /// ——坏机器**下次启动**如实回落 Skia（有活窗口时不清缓存，弹窗缺表面
        /// 不拖累主窗工作集的判断）。
        /// 行为收益：表面**迟到**的瞬态不可用从此可恢复（组合器每帧重询本谓词，
        /// 替身路径会把死目标永久钉在 _renderTarget 上）；坏路径不再每次都真跑
        /// TryCreate。工作路径（surfaces 齐）回答 true，与旧行为逐字节一致。
        /// </summary>
        public bool IsReadyToCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
        {
            if (ImpellerRenderTargetReadiness.IsReady(surfaces, out var reason))
                return true;

            ImpellerBackendDiagnostics.Note("render-target-not-ready", reason);
            ImpellerBackendDiagnostics.RecordWindowFailure(
                $"window surfaces not ready for the selected presentation: {reason}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return false;
        }

        public IRenderTarget CreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
        {
            // [呈现已接线] 窗口呈现（win/Linux-X11 同一条：包窗口 GL 的 FBO；2026-11-19
            // 起按选择器的呈现种类分发 Vulkan swapchain / GL wrapped-FBO）。
            ImpellerBackendDiagnostics.Note("create-render-target",
                string.Join(",", (surfaces ?? Enumerable.Empty<IPlatformRenderSurface>())
                    .Select(s => s.GetType().Name).Distinct()));
            var target = ImpellerWindowRenderTarget.TryCreate(_graphicsContext, surfaces, null, out var failureReason);
            if (target is not null)
            {
                // B-8 归一：这个 compositor 的后续离屏层用**本窗口**的 context
                // （纹理与呈现同源），而不是接口级探测 context（后端都可能不同）。
                _windowContext = target.WindowContext;
                return target;
            }

            // P0-3（2026-11-18）：**不再向渲染循环抛异常**。
            //
            // 此前这里对不支持平台抛 ImpellerPlatformUnsupportedException、其余
            // 抛 NotSupportedException。Avalonia 12.1.1 的 ServerCompositionTarget
            // 只捕获 RenderTargetNotReadyException/RenderTargetCorruptedException，
            // 其它异常一路爬到 ServerCompositor.RenderCore（每帧记一条 "Exception
            // when rendering"）——渲染循环被异常淹没，用户只看到空窗口。
            //
            // 审计给的另一条路（返回 null）在本宿主里不可行：compositor 紧接着
            // 解引用 `_renderTarget.PlatformRenderTargetState`（反编译实证，
            // ServerCompositionTarget.Render 的 `_renderTarget == null` 分支之后），
            // null 会变成每帧 NullReferenceException。所以返回一个诚实的
            // "不可用目标"：状态恒 NotReadyTryLater（compositor 的受支持等待路径，
            // 不绘制、不抛），绘制上下文开口即抛它**明确捕获**的
            // RenderTargetNotReadyException（防御路径，正常不会走到）。
            //
            // 可观测出口：Describe() 变成
            // "Impeller (selected but window failed: …)"；探针缓存被
            // 窗口表面的失败路径作废，下次启动如实回落 Skia。
            // 2026-11-19 修正（Linux 真机复验发现）：失败原因**不再取
            // ProbeLog[^1]**——失败分支先 Note 真因、随后 Invalidate 又 Note 一条
            // "probe-cache: invalidated"，取尾行把真因盖住了。改为专用 reason 通道
            // （TryCreate 的 out 参数带回最后一条 surface 诊断），ProbeLog 尾行只作
            // 通道缺失时的兜底。
            var platform = ImpellerPlatformMatrix.Describe();
            var detail = !string.IsNullOrEmpty(failureReason)
                ? failureReason
                : ImpellerBackendDiagnostics.ProbeLog.Count > 0
                    ? ImpellerBackendDiagnostics.ProbeLog[^1]
                    : "no diagnostics";
            var reason = platform.IsSupported
                ? $"window render target creation failed ({platform.Title}): {detail}"
                : $"{platform.Title}: {platform.Reason}";
            ImpellerBackendDiagnostics.RecordWindowFailure(reason);
            ImpellerDrawingContextImpl.NoteOnce("window-target-failed",
                $"selected Impeller but window presentation unavailable → no target (blank window, next launch re-probes): {reason}");
            return new ImpellerUnavailableRenderTarget(reason);
        }

        public IDrawingContextLayerImpl CreateOffscreenRenderTarget(PixelSize pixelSize, Vector scaling,
            bool enableTextAntialiasing) =>
            // B-8 归一：离屏层用**本 compositor 窗口**的 context（纹理与
            // 呈现同源）；尚未建窗口 target 时退回接口级解析（注入 context
            // 或旧语义探测 context；默认无参构造下为 null → 纯 DL 层）。
            new ImpellerOffscreenLayerImpl(pixelSize, scaling, _windowContext ?? _owner.Context);

        public bool IsLost => DeviceLostHook?.Invoke() ?? false;

        public IReadOnlyDictionary<Type, object> PublicFeatures { get; } =
            new Dictionary<Type, object>();

        public object? TryGetFeature(Type featureType) => null;

        public PixelSize? MaxOffscreenRenderTargetPixelSize => null;

        public void Dispose()
        {
            // 窗口 context 归 ImpellerWindowSurface 释放；这里没有自有资源。
        }
    }
}

/// <summary>
/// 窗口呈现不可用时的诚实替身（P0-3，2026-11-18）。存在的唯一理由：渲染循环
/// 不能收到异常，也不能收到 null（Avalonia 12.1.1 的 ServerCompositionTarget
/// 会在下一次解引用时 NRE）。状态恒 <see cref="PlatformRenderTargetState.NotReadyTryLater"/>，
/// 于是 compositor 走进它自己的"等待可用目标"分支：不绘制、不抛、不重建。
/// <para>
/// 为什么不是"每帧重建以图恢复"：窗口表面的失败（无 IGlPlatformSurface /
/// 组合模式未覆盖）在本进程内不会自己变好，而每次重建都要付一次 EGL/Impeller
/// 上下文创建的代价；<see cref="ImpellerWindowSurface.TryCreate"/> 的失败路径
/// 已经把探针缓存作废，**下次启动**会如实回落 Skia。这与库的既有失败契约一致，
/// 差别只是不再把异常倒进渲染循环。
/// </para>
/// </summary>
internal sealed class ImpellerUnavailableRenderTarget : IRenderTarget
{
    public ImpellerUnavailableRenderTarget(string reason) => Reason = reason;

    /// <summary>为什么没有目标（与 Describe() 里那一段同源）。</summary>
    public string Reason { get; }

    public RenderTargetProperties Properties => new()
    {
        RetainsPreviousFrameContents = false,
        IsSuitableForDirectRendering = false,
    };

    /// <summary>恒 NotReady：compositor 侧既不会绘制，也不会当作损坏而重建。</summary>
    public PlatformRenderTargetState PlatformRenderTargetState => PlatformRenderTargetState.NotReadyTryLater;

    /// <summary>防御路径：正常流程在 NotReady 处就返回了，不会调到这里；真被
    /// 调用时必须抛 compositor **明确捕获**的 RenderTargetNotReadyException
    /// （它把状态置回"等待目标"并返回，绝不上抛）。</summary>
    public IDrawingContextImpl CreateDrawingContext(
        RenderTargetSceneInfo sceneInfo, out RenderTargetDrawingContextProperties properties)
        => throw new RenderTargetNotReadyException($"Impeller window target unavailable: {Reason}");

    public void Dispose()
    {
    }
}

/// <summary>几何组：子几何轮廓合并（无布尔运算，纯组语义——Skia 的 group 同为非布尔）。</summary>
internal sealed class ImpellerGeometryGroupImpl : ImpellerGeometryImpl
{
    private ImpellerGeometryGroupImpl(ImpellerPathModel model)
        : base(model)
    {
    }

    internal static ImpellerGeometryGroupImpl Create(FillRule fillRule, IReadOnlyList<IGeometryImpl> children)
    {
        var model = new ImpellerPathModel { FillRule = fillRule };
        foreach (var child in children)
        {
            if (child is not ImpellerGeometryImpl impeller)
                throw new NotSupportedException($"几何组的子项必须是 Impeller 几何（收到 {child.GetType().Name}）。");
            foreach (var f in impeller.Model.Figures)
            {
                // 深拷贝轮廓：子几何后续重建不影响组
                var copy = new ImpellerPathModel.Figure(f.Start, f.Filled, f.Closed);
                copy.Segments.AddRange(f.Segments);
                model.Figures.Add(copy);
            }
        }

        return new ImpellerGeometryGroupImpl(model);
    }
}
