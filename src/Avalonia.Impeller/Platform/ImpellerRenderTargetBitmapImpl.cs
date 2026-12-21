using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// 离屏渲染目标（I1 车道；R5 车道 2026-11-18 补上真回读）。
//
// 曾经的边界（保留在这里，因为它解释了为什么写法长这样）：impeller C API 没有
// ReadPixels、ImpellerContext 没有 MakeCurrent/share-group，所以"借 Impeller 自己
// 的回读"不存在。R5 的解法是绕过 Impeller、直接用 GL：
//
//   自建 EGL 上下文（ImpellerOffscreenRenderer，深探同款链路）
//   → 自建纹理 + FBO
//   → ImpellerContext.SurfaceCreateWrappedFBONew(那个 FBO)
//   → DrawDisplayList + Present
//   → glReadPixels(FBO) → 顶行优先 RGBA8888 预乘
//
// 之所以成立：Impeller 的 GLES 后端用**调用线程当前 GL 上下文**执行，
// wrapped-FBO 只是"画进我指定的 FBO"。窗口呈现走的就是这条（画进宿主 FBO），
// 这里只是把宿主换成我们自己的 FBO、把 swap 换成 glReadPixels。
//
// 诚实边界（仍然成立）：
//   * 没有离屏 DL 时 Save/Lock 抛（"还没画东西"，绝不返回空白图冒充成功）。
//   * 机器上没有可用 EGL（无 ANGLE / 无 libEGL）→ 抛点名原因的异常，不返回黑图。
//   * 本进程从未建过窗口也能用（不需要先有窗口）。
//   * GL 那一半在 headless CI 上无法验证——行序转换是纯 CPU 且被测试钉住
//     （ImpellerReadbackRows），真机像素证据见 README 的验证记录。
// ============================================================================

/// <summary>IRenderTargetBitmapImpl：离屏渲染目标（绘制记录成 DisplayList，
/// 像素导出经 <see cref="ImpellerOffscreenRenderer"/> 真渲染 + 真回读）。</summary>
public sealed class ImpellerRenderTargetBitmapImpl : IRenderTargetBitmapImpl
{
    private readonly PixelSize _size;
    private readonly Vector _dpi;
    private ImpellerDisplayList? _lastDisplayList;
    private int _version;

    private readonly ImpellerContext? _context;

    /// <summary>Live Lock() 的钉住句柄（RTB 释放时一并解除）。</summary>
    private readonly List<GCHandle> _pins = new();

    /// <summary>把 RTB 画回场景（DrawImage(rtb)）时用的 CPU 快照（按 Version 缓存）。</summary>
    private ImpellerBitmapImpl? _snapshot;
    private int _snapshotVersion = -1;

    // ---- D-2（2026-11-20，车道 D）：Save/Lock/CopyPixels 像素缓存 ----------------
    // 基线：Save 与 Lock 每次调用都"重渲染 + 回读"（评估 D-2：重复导出同一
    // 内容 = 每次再付一次 2.9ms/4MB 的回读）。快照路径（TryCreateSnapshotBitmap）
    // 早有 (DL, Version) 缓存——这里给像素导出同款纪律：同一 Version 的第二次
    // 起 Save/CopyPixels 零回读（∞→1 次回读）；Lock 每次回读一次的语义保留，
    // 但命中缓存时只付一次 memcpy（约 4MB/帧 ≈ 0.2ms 量级，对比回读 2.9ms）。
    private byte[]? _cachedPixels;
    private int _cachedPixelsVersion = -1;

    /// <summary>D-1 异步预取（双 PBO 轮换）的进行中票据；Version 前进即作废
    /// （内容已换，像素不再是这份 DL 的）。</summary>
    private ImpellerOffscreenRenderer.ImpellerReadbackTicket? _pendingTicket;
    private int _pendingTicketVersion = -1;

    // ---- X-3 决策记录（2026-11-21）：预取接缝 = benchmark/test-only ----------
    // 生产不接线（理由见 TryPrefetchPixels 注释）；计数与一次性诊断让这个状态
    // **可观测**：有人在生产路径看到 PrefetchInvocations > 0 而又没有显式调用
    // 方，说明有人偷偷接了线——那条线的风险（离屏锁耦合进绘制路径、
    // redraw-without-save 的每版本 GPU 光栅+缓冲）都在决策记录里。

    /// <summary>本接缝被调用的累计次数（Interlocked；基准/测试驱动时增长，
    /// 生产路径恒 0 = 未接线的可观测证明）。</summary>
    internal static long PrefetchInvocations;

    /// <summary>一次性诊断是否已打（进程级）。</summary>
    private static bool _prefetchDecisionNoted;

    /// <summary>X-3 决策原文（诊断 Note 与测试共用同一份事实）。</summary>
    internal const string PrefetchWiringDecision =
        "prefetch seam is benchmark/test-only — production-unwired " +
        "(decision 2026-11-21, X-3): wiring it at the drawing-commit callback would (a) take the process-wide " +
        "offscreen lock on the drawing path (finishing RTB A's frame can block behind RTB B's in-flight readback) " +
        "and (b) make every redraw-without-save version pay a full GPU raster plus a w*h*4 buffer the consumer " +
        "never reads; the dominant single-shot draw-to-save pattern gains ~nothing. " +
        "Batch exporters wanting the 5-10x overlap must call the seam explicitly.";

    /// <summary>测试缝（**实例级**，不污染进程里其它 RTB）：替换"渲染+回读"
    /// 核心（headless 断言缓存行为用——不碰 GPU 也能数回读次数）。null =
    /// 生产路径（ImpellerOffscreenRenderer）。</summary>
    internal Func<ImpellerDisplayList, PixelSize, byte[], bool>? RenderForTests { get; set; }

    // D-2 车道改写时把这一段（原 54-59 行）连带删掉了——构造器缺失会让
    // 整个 Impeller 后端编译不过；按原签名恢复。
    internal ImpellerRenderTargetBitmapImpl(PixelSize size, Vector dpi, ImpellerContext? context = null)
    {
        _size = size;
        _dpi = dpi;
        _context = context;
    }

    public Vector Dpi => _dpi;

    public PixelSize PixelSize => _size;

    public int Version => _version;

    /// <summary>最近一次绘制会话产出的 DisplayList（像素导出与检验面）。</summary>
    internal ImpellerDisplayList? LastDisplayList => _lastDisplayList;

    public IDrawingContextImpl CreateDrawingContext()
    {
        Action<ImpellerDisplayList> onBuilt = dl =>
        {
            _lastDisplayList?.Dispose();
            _lastDisplayList = dl;
            _version++;
        };

        // [L29 2026-11-23 / lane-queue L13-F1] headless（无窗口 context、无注入
        // context——RenderTargetBitmap 的契约面本来就不要求窗口）时借**产品离屏
        // 渲染器**的 context 录制，并把它的 GL 上下文置为 current 包住整个录制
        // 会话（位图纹理上传发生在 DL 录制期：GetTexture→TextureCreateWithContentsNew
        // 是调用线程上的 GL 调用）。旧行为：_context 恒 null → DrawBitmap 在
        // RequireContext() 抛 "缝隙尚未接线"，headless 画位图全断。借出 context
        // 还有纹理同源收益：RTB 的像素导出（Save/Lock）永远经
        // ImpellerOffscreenRenderer 渲染——纹理与渲染同一个 context（纹理是
        // per-context 的，传错实例就是黑图）。
        // 有显式 context（窗口 B-8 / 测试自有链）时保持旧行为：调用方负责录制期
        // current（窗口路径渲染线程天然如此，测试链用 MakeCurrentScope 包住）。
        if (_context is null)
        {
            if (ImpellerOffscreenRenderer.TryBeginRecording(out var borrowed, out var scope, out var borrowReason))
            {
                ImpellerDrawingContextImpl.NoteOnce("rtb-offscreen-context",
                    "RenderTargetBitmap recording borrows the offscreen renderer context (headless: no window/" +
                    "injected context) — bitmap texture upload now uploads on the same context that renders the DL");
                return new ImpellerDrawingContextImpl(_size, borrowed, onBuilt, onScopeDisposed: scope.Dispose);
            }

            ImpellerDrawingContextImpl.NoteOnce("rtb-offscreen-context-unavailable",
                $"RenderTargetBitmap recording has no context and the offscreen renderer could not lend one " +
                $"({borrowReason}) — DrawBitmap will fail honestly at RequireContext; geometry/text recording unaffected");
        }

        return new ImpellerDrawingContextImpl(_size, _context, onBuilt);
    }

    /// <summary>离屏位图的实际像素布局：读回的就是 RGBA8888 预乘。</summary>
    public PixelFormat? Format => PixelFormats.Rgba8888;

    public AlphaFormat? AlphaFormat => Avalonia.Platform.AlphaFormat.Premul;

    public void Save(Stream stream, BitmapEncoderOptions? options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (options is JpegBitmapEncoderOptions)
        {
            throw new NotSupportedException(
                "Avalonia.Impeller 只提供无损 PNG 编码（不引入 SkiaSharp/System.Drawing 依赖）；JPEG 选项被显式拒绝");
        }

        var pixels = ReadPixelsOrThrow("Save");
        var level = options is PngBitmapEncoderOptions png
            ? png.CompressionLevel
            : System.IO.Compression.CompressionLevel.Optimal;
        ImpellerPngEncoder.Encode(stream, pixels, _size.Width, _size.Height, level);
        // Robust（2026-11-21）：Save 不再 ClearPins——pins 只属于 Lock() 的帧
        // （ILockedFramebuffer.Dispose 或本类 Dispose 释放）。基线在 Save 的
        // finally 里无条件清 pin：调用方先 Lock 再 Save（帧未 Dispose）时，
        // Save 会把**别人的活锁**拔了——GCHandle 释放后数组随时被 GC 搬家，
        // 调用方仍持有的帧指针变成悬挂写。Save 自己从头到尾不产生 pin。
    }

    public ILockedFramebuffer Lock()
    {
        // D-2：Lock 永远钉**私有副本**——ILockedFramebuffer 暴露可写指针，调用方
        // 的写绝不能污染像素缓存（旧实现每次重新回读天然隔离；缓存后必须显式
        // 保持同一隔离性）。命中缓存时副本 = 一次 memcpy，远低于回读。
        var pixels = ReadPixelsPrivateCopy("Lock");
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        _pins.Add(handle);
        GCHandle pin = handle;
        return new ImpellerFramebuffer(
            pin.AddrOfPinnedObject(),
            _size,
            _size.Width * 4,
            _dpi,
            PixelFormats.Rgba8888,
            Avalonia.Platform.AlphaFormat.Premul,
            onDispose: () =>
            {
                // fix-2（2026-11-22）：先摘账再 Free——GCHandle.Free() 会把句柄
                // 结构本身清零（运行时防 double free 的语义），Free 之后再
                // Remove 拿到的是零值句柄，List.Remove 永远匹配不上，已释放的
                // 句柄留在 _pins 里成僵账（每次 Lock/Dispose 循环累积一条；
                // RTB.Dispose 的 ClearPins 再对它 Free 一次 = 双重释放/点名抛）。
                _pins.Remove(pin);
                if (pin.IsAllocated)
                {
                    pin.Free();
                }
            });
    }

    public void Dispose()
    {
        _lastDisplayList?.Dispose();
        _lastDisplayList = null;
        _snapshot?.Dispose();
        _snapshot = null;
        _snapshotVersion = -1;
        _pendingTicket?.Dispose();
        _pendingTicket = null;
        _pendingTicketVersion = -1;
        _cachedPixels = null;
        _cachedPixelsVersion = -1;
        ClearPins();
    }

    /// <summary>
    /// 供绘制端把这张离屏位图**画回场景**（<c>context.DrawImage(rtb, …)</c>）：
    /// 读回当前内容并包成本后端的 <see cref="ImpellerBitmapImpl"/>（与纹理上传
    /// 路径同款），按 <see cref="Version"/> 缓存——同一帧多次绘制只回读一次。
    /// 没有绘制内容时返回 false（调用方抛点名异常）；回读不可用时
    /// <see cref="ReadPixelsOrThrow"/> 抛（绝不画空图）。
    /// </summary>
    internal bool TryCreateSnapshotBitmap(out ImpellerBitmapImpl bitmap)
    {
        bitmap = null!;
        if (_lastDisplayList is null)
            return false;

        if (_snapshot is { } cached && _snapshotVersion == _version)
        {
            bitmap = cached;
            return true;
        }

        var pixels = ReadPixelsOrThrow("DrawBitmap");
        var created = new ImpellerBitmapImpl(_size, _dpi, pixels);
        _snapshot?.Dispose();
        _snapshot = created;
        _snapshotVersion = _version;
        bitmap = created;
        return true;
    }

    private void ClearPins()
    {
        foreach (var pin in _pins)
        {
            if (pin.IsAllocated)
            {
                pin.Free();
            }
        }

        _pins.Clear();
    }

    /// <summary>
    /// D-1/D-2 异步预取：把当前内容的回读 DMA 入队（PBO 双缓冲轮换），不阻塞。
    /// 之后第一次 <c>Save/Lock</c> 只需等 fence + map（GPU 光栅已与 CPU 重叠）。
    /// 无 PBO 能力时诚实降级——Begin 内同步完成，Save/Lock 直接命中缓存。
    /// 返回 false = 离屏渲染器不可用（或无绘制内容）；调用方照常走 Save/Lock
    /// 的点名异常路径，本方法绝不抛。
    /// <para>
    ///     <b>接线状态：benchmark/test-only（决策记录 2026-11-21，X-3 裁决）。</b>
    ///     生产代码**不调用**本方法——唯一自然的接线点是绘制提交回调
    ///     （CreateDrawingContext 的 dl 回调），但那里接线有两个消不掉的风险：
    ///     ① <c>TryBeginReadback</c> 取进程级离屏锁并持有整个 render+present
    ///     段，绘制收尾会阻塞在**别的** RTB 的在飞回读后面（绘制路径上从未
    ///     有过的延迟耦合）；② redraw-without-save 的合法用法会让每个版本
    ///     分配一张 w*h*4 缓冲并付全额 GPU 光栅（基线只付 DL 录制的
    ///     0.002ms）。而主导模式（单发 draw→save）重叠窗口≈0，无收益。
    ///     批量导出循环想要 5-10× 重叠收益的调用方应**显式**调本接缝
    ///     （internal；基准与宿主可驱动），每次调用计入
    ///     <see cref="PrefetchInvocations"/> 并首触打一条
    ///     <see cref="PrefetchWiringDecision"/> 诊断。
    /// </para>
    /// </summary>
    internal bool TryPrefetchPixels()
    {
        // X-3 决策的可观测面：计数永远增长（哪怕是生产里不该出现的调用），
        // 决策记录只打一次（ProbeLog 对完全重复的行另有折叠，这里不依赖它）。
        System.Threading.Interlocked.Increment(ref PrefetchInvocations);
        if (!_prefetchDecisionNoted)
        {
            _prefetchDecisionNoted = true;
            ImpellerBackendDiagnostics.Note("rtb-prefetch", PrefetchWiringDecision);
        }

        if (_lastDisplayList is not { } dl)
            return false;

        if (_cachedPixels is { } && _cachedPixelsVersion == _version)
            return true; // 缓存已就位，无需预取

        if (_pendingTicket is { } pending && _pendingTicketVersion == _version)
            return true; // 已有该版本在途的预取

        _pendingTicket?.Dispose(); // 旧版本的票据作废（内容已换）
        _pendingTicket = null;

        // long 计算 + 上限预判：契约是"绝不抛"（超限走 Save/Lock 的点名异常路径）。
        if ((long)_size.Width * _size.Height > ImpellerOffscreenRenderer.MaxPixels)
            return false;
        var buffer = new byte[(long)_size.Width * _size.Height * 4];
        if (!ImpellerOffscreenRenderer.TryBeginReadback(dl, _size, buffer, out var ticket, out _))
            return false;

        _pendingTicket = ticket;
        _pendingTicketVersion = _version;
        return true;
    }

    /// <summary>像素获取（D-2 缓存核心）。命中同一 Version 的缓存直接返回；
    /// 否则先兑现预取票据（有则 Complete，零 GPU 等待成本大半被预取吸收），
    /// 再没有就渲染+回读一次并写缓存。</summary>
    private byte[] ReadPixelsOrThrow(string member)
    {
        if (_cachedPixels is { } cached && _cachedPixelsVersion == _version)
            return cached;

        if (_lastDisplayList is not { } dl)
        {
            throw new NotSupportedException(
                $"Avalonia.Impeller：离屏位图还没有绘制内容（{member}）——先 CreateDrawingContext() 画一帧。" +
                "本后端不返回空白图冒充成功。");
        }

        byte[] pixels;
        if (_pendingTicket is { } ticket && _pendingTicketVersion == _version)
        {
            if (!ImpellerOffscreenRenderer.CompleteReadback(ticket, out var completeReason))
            {
                // Robust（2026-11-21）：失败的票据当场丢弃——票据一旦失败
                //（fence 超硬帽/WAIT_FAILED/映射失败）其 Destination 永远不会
                // 被填充；留着它，下一次 Save 会命中"已完成的票据幂等成功"而
                // 把全零缓冲当像素上抛（黑图冒充渲染结果，正是本车道要消灭的
                // 静默故障）。丢弃后重试走下面的同步重渲染路径。
                ticket.Dispose();
                _pendingTicket = null;
                _pendingTicketVersion = -1;
                throw new NotSupportedException(
                    $"Avalonia.Impeller：离屏位图的 {member} 不可用——{completeReason}。" +
                    "离屏回读需要可用的 EGL（Windows: ANGLE av_libglesv2；Linux: libEGL）" +
                    "与 impeller 原生库；两者缺一时本后端宁可抛异常也不返回黑图。" +
                    "绘图记录本身照常可用（CreateDrawingContext → DisplayList）。");
            }

            _pendingTicket = null;
            pixels = ticket.Destination;
        }
        else
        {
            if (_pendingTicket is { } staleTicket)
            {
                // 版本已前进：预取的像素属于旧内容，放弃（不污染缓存）。
                staleTicket.Dispose();
                _pendingTicket = null;
            }

            // I34（2026-12-15）：读回开关 =0（诊断模式）时真像素拿不到——
            // 点名拒绝，而不是把全零缓冲缓存起来冒充渲染结果（本文件"绝不
            // 黑图冒充成功"纪律）。=1/缺省时本闸恒过，零行为变化。预取票据
            // 路径（上方 if）不在闸内——它交付的是真回读像素。
            if (!ImpellerOffscreenReadbackSwitch.ReadbackEnabled)
                throw new NotSupportedException(
                    ImpellerOffscreenReadbackSwitch.ConsumerDisabledMessage(member));

            // Robust（2026-11-21）：分配前先判离屏上限——基线直接
            // checked(w*h*4)：超上限的 RTB 抛的是 OverflowException（尺寸乘法
            // 溢出）或 OutOfMemoryException，而不是离屏路径那条点名上限的
            // NotSupportedException。TryPrefetchPixels 早有此判，这里补齐
            // Save/Lock 主路径。
            if ((long)_size.Width * _size.Height > ImpellerOffscreenRenderer.MaxPixels)
            {
                throw new NotSupportedException(
                    $"Avalonia.Impeller：离屏位图 {_size.Width}x{_size.Height} 超过回读上限 " +
                    $"{ImpellerOffscreenRenderer.MaxPixels} 像素（{member}）。" +
                    "上限是防御性的（单张离屏位图不该吃掉几百 MB）；如需更大导出，" +
                    "请分块渲染。");
            }

            pixels = new byte[checked(_size.Width * _size.Height * 4)];
            var render = RenderForTests;
            if (render is not null)
            {
                if (!render(dl, _size, pixels))
                {
                    throw new NotSupportedException(
                        $"Avalonia.Impeller：离屏位图的 {member} 不可用——测试注入的渲染器报告失败。");
                }
            }
            else if (!ImpellerOffscreenRenderer.TryRender(dl, _size, pixels, out var reason))
            {
                throw new NotSupportedException(
                    $"Avalonia.Impeller：离屏位图的 {member} 不可用——{reason}。" +
                    "离屏回读需要可用的 EGL（Windows: ANGLE av_libglesv2；Linux: libEGL）" +
                    "与 impeller 原生库；两者缺一时本后端宁可抛异常也不返回黑图。" +
                    "绘图记录本身照常可用（CreateDrawingContext → DisplayList）。");
            }
        }

        _cachedPixels = pixels;
        _cachedPixelsVersion = _version;
        return pixels;
    }

    /// <summary>Lock 的私有副本（写隔离，见 Lock 注释）。未命中缓存时新回读的
    /// 缓冲本身就归缓存所有——副本再 Clone 一次；命中时同样 Clone。</summary>
    private byte[] ReadPixelsPrivateCopy(string member)
        => (byte[])ReadPixelsOrThrow(member).Clone();

    /// <summary>
    /// 回读硬边界的统一异常文本（Lane R3 原文，保留给仍走 DL 记录的
    /// <see cref="ImpellerOffscreenLayerImpl"/> 与诊断路径）。RTB 自身在
    /// <see cref="ImpellerOffscreenRenderer"/> 可用时不再抛这条。
    /// </summary>
    internal static string ReadbackBoundaryMessage(string member) =>
        "Avalonia.Impeller：离屏位图的 " + member + " 不可用——没有可用的离屏渲染上下文。" +
        "离屏回读需要 EGL（Windows: ANGLE av_libglesv2；Linux: libEGL）与 impeller 原生库；" +
        "绘图记录本身照常可用（CreateDrawingContext → DisplayList，回放进任一窗口）。";
}

/// <summary>IDrawingContextLayerImpl：DL 记录式中间层（合成器离屏层）。
/// 像素导出走与 <see cref="ImpellerRenderTargetBitmapImpl"/> 相同的离屏渲染 +
/// 回读路径——层是合成器最主要的离屏消费者（不透明度层/效果层），如果这里只能
/// 抛异常，"离屏回读"就只是半个功能。</summary>
public sealed class ImpellerOffscreenLayerImpl : IDrawingContextLayerImpl
{
    private readonly PixelSize _size;
    private readonly Vector _dpi;
    private ImpellerDisplayList? _lastDisplayList;

    private readonly ImpellerContext? _context;
    private readonly List<GCHandle> _pins = new();

    internal ImpellerOffscreenLayerImpl(PixelSize size, Vector dpi, ImpellerContext? context = null)
    {
        _size = size;
        _dpi = dpi;
        _context = context;
    }

    public Vector Dpi => _dpi;

    public PixelSize PixelSize => _size;

    public int Version => _lastDisplayList is null ? 0 : 1;

    public bool CanBlit => false;

    public bool IsCorrupted => false;

    internal ImpellerDisplayList? LastDisplayList => _lastDisplayList;

    /// <summary>最后一版图层 DL 记录到的绘制操作数（诊断用）。</summary>
    internal long LastDrawOps { get; private set; }

    public void Blit(IDrawingContextImpl context) =>
        throw new NotSupportedException("无优化 blit（无共享 GPU surface）。");

    public IDrawingContextImpl CreateDrawingContext()
    {
        ImpellerDrawingContextImpl? ctx = null;
        ctx = new ImpellerDrawingContextImpl(_size, _context, dl =>
        {
            LastDrawOps = ctx?.DebugOpsThisContext ?? 0;
            _lastDisplayList?.Dispose();
            _lastDisplayList = dl;
        });
        return ctx;
    }

    public PixelFormat? Format => PixelFormats.Rgba8888;

    public AlphaFormat? AlphaFormat => Avalonia.Platform.AlphaFormat.Premul;

    public void Save(Stream stream, BitmapEncoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (options is JpegBitmapEncoderOptions)
        {
            throw new NotSupportedException(
                "Avalonia.Impeller 只提供无损 PNG 编码（不引入 SkiaSharp/System.Drawing 依赖）；JPEG 选项被显式拒绝");
        }

        var pixels = ReadPixelsOrThrow("Save");
        var level = options is PngBitmapEncoderOptions png
            ? png.CompressionLevel
            : System.IO.Compression.CompressionLevel.Optimal;
        ImpellerPngEncoder.Encode(stream, pixels, _size.Width, _size.Height, level);
        // Robust（2026-11-21）：同 RTB.Save——Layer 的 Save 同样不碰 Lock 的 pin。
    }

    public ILockedFramebuffer Lock()
    {
        var pixels = ReadPixelsOrThrow("Lock");
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        _pins.Add(handle);
        GCHandle pin = handle;
        return new ImpellerFramebuffer(
            pin.AddrOfPinnedObject(),
            _size,
            _size.Width * 4,
            _dpi,
            PixelFormats.Rgba8888,
            Avalonia.Platform.AlphaFormat.Premul,
            onDispose: () =>
            {
                // fix-2（2026-11-22）：先摘账再 Free——GCHandle.Free() 会把句柄
                // 结构本身清零（运行时防 double free 的语义），Free 之后再
                // Remove 拿到的是零值句柄，List.Remove 永远匹配不上，已释放的
                // 句柄留在 _pins 里成僵账（每次 Lock/Dispose 循环累积一条；
                // RTB.Dispose 的 ClearPins 再对它 Free 一次 = 双重释放/点名抛）。
                _pins.Remove(pin);
                if (pin.IsAllocated)
                {
                    pin.Free();
                }
            });
    }

    public void Dispose()
    {
        _lastDisplayList?.Dispose();
        _lastDisplayList = null;
        ClearPins();
    }

    private void ClearPins()
    {
        foreach (var pin in _pins)
        {
            if (pin.IsAllocated)
            {
                pin.Free();
            }
        }

        _pins.Clear();
    }

    private byte[] ReadPixelsOrThrow(string member)
    {
        if (_lastDisplayList is not { } dl)
        {
            throw new NotSupportedException(
                $"Avalonia.Impeller：离屏层还没有绘制内容（{member}）——先 CreateDrawingContext() 画一帧。" +
                "本后端不返回空白图冒充成功。");
        }

        // I34（2026-12-15）：读回开关 =0（诊断模式）时真像素拿不到——点名拒绝，
        // 绝不把全零缓冲当像素上抛（与 RTB 同一条闸；=1/缺省恒过零行为变化）。
        if (!ImpellerOffscreenReadbackSwitch.ReadbackEnabled)
            throw new NotSupportedException(
                ImpellerOffscreenReadbackSwitch.ConsumerDisabledMessage(member));

        // Robust（2026-11-21）：同 RTB.ReadPixelsOrThrow——分配前先判离屏上限，
        // 超限抛点名的 NotSupportedException 而不是 Overflow/OOM。
        if ((long)_size.Width * _size.Height > ImpellerOffscreenRenderer.MaxPixels)
        {
            throw new NotSupportedException(
                $"Avalonia.Impeller：离屏层 {_size.Width}x{_size.Height} 超过回读上限 " +
                $"{ImpellerOffscreenRenderer.MaxPixels} 像素（{member}）。");
        }

        var buffer = new byte[checked(_size.Width * _size.Height * 4)];
        if (!ImpellerOffscreenRenderer.TryRender(dl, _size, buffer, out var reason))
        {
            throw new NotSupportedException(
                $"Avalonia.Impeller：离屏层的 {member} 不可用——{reason}。" +
                "离屏回读需要可用的 EGL（Windows: ANGLE av_libglesv2；Linux: libEGL）" +
                "与 impeller 原生库；两者缺一时本后端宁可抛异常也不返回黑图。");
        }

        return buffer;
    }
}