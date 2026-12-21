using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using NImpeller;
using RenderTargetSceneInfo = Avalonia.Platform.IRenderTarget.RenderTargetSceneInfo;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// 窗口渲染目标（呈现车道）——把记录式 DisplayList 绘制核心接到
// ImpellerWindowSurface（平台呈现）：
//
//   compositor → CreateDrawingContext(sceneInfo)
//      → BeginFrame（GL：打开 Avalonia 的 GL 会话并 wrap 当前 FBO，
//        尺寸/缩放取自当帧会话——resize 与 PerMonitorV2 DPI 逐帧跟随）
//      → ImpellerDrawingContextImpl(size, windowContext, onDisplayListBuilt)
//      → compositor 绘制 → context.Dispose() 产 DL
//      → onDisplayListBuilt：DrawDisplayList（必要时套 Y 翻转）
//        → frame.Dispose()（= Present：关会话→MSAA 解析→swap）
// ============================================================================

/// <summary>IRenderTarget for a whole window: one frame lease per drawing
/// context, presented when the drawing context is disposed. The presentation
/// engine behind it is chosen once by the selector (see
/// <see cref="ImpellerBackendDiagnostics.SelectedPresentationKind"/>): the GL
/// wrapped-FBO surface (<see cref="ImpellerWindowSurface"/>) or the Vulkan
/// swapchain surface (<see cref="ImpellerVulkanWindowSurface"/>) — both behind
/// <see cref="IImpellerWindowPresentation"/>, so the orchestration below is
/// shared byte-for-byte between the paths.</summary>
public sealed class ImpellerWindowRenderTarget : IRenderTarget
{
    private readonly IImpellerWindowPresentation _presentation;
    private IImpellerFrame? _frame;
    private int _presentedFrames;
    private bool _firstDrawingContextNoted;
    /// <summary>L385：首帧诊断行（"first frame drawn+presented"）是否已打印。
    /// 独立于 <see cref="_presentedFrames"/>：该计数在"绘制失败但 present 成功"
    /// 的帧上也会前进，拿计数当"首次"判据会让这条线永远不出现。</summary>
    private bool _firstCleanFrameNoted;
    /// <summary>0/1，Interlocked 置位：Dispose 幂等且跨线程只生效一次（L223）。</summary>
    private int _disposed;

    /// <summary>Diagnostic note prefix per presentation ("frame-gl" /
    /// "frame-vk" — the surface classes use the same two names).</summary>
    private string FrameNoteKind => _presentation.PresentationKind == "vulkan" ? "vk" : "gl";

    private ImpellerWindowRenderTarget(IImpellerWindowPresentation presentation) => _presentation = presentation;

    /// <summary>Creates the window render target from the platform graphics
    /// context (Windows: the window's ANGLE <c>IGlContext</c>; Linux/X11: the
    /// window's EGL/GLX <c>IGlContext</c>) and the surfaces the compositor
    /// passed in. Returns null when the platform presentation could not be
    /// built; the candidate's diagnostics go to
    /// <see cref="ImpellerBackendDiagnostics"/> and to the optional
    /// <paramref name="diagnostic"/> sink.
    /// <para>
    /// Dispatch (2026-11-19): when the selector decided
    /// <see cref="ImpellerBackendKind.Vulkan"/>, the Vulkan swapchain surface
    /// is tried; otherwise the GL path (the pre-Vulkan behavior, byte-for-byte).
    /// </para>
    /// <para>
    /// P0-3 correction (2026-11-18): the old comment here said "the compositor
    /// treats that as a dead target instead of a crash" — that was wrong for
    /// Avalonia 12.1.1. <c>ServerCompositionTarget.Render</c> only catches
    /// <c>RenderTargetNotReadyException</c>/<c>RenderTargetCorruptedException</c>,
    /// and a null return would be dereferenced two lines later. The caller
    /// (<c>ImpellerRenderInterface.RenderInterfaceContext.CreateRenderTarget</c>)
    /// therefore converts this null into an honest not-ready target and records
    /// "selected but window failed" — never an exception into the render loop,
    /// never a null the compositor would NRE on.
    /// </para></summary>
    public static ImpellerWindowRenderTarget? TryCreate(
        IPlatformGraphicsContext? graphicsContext,
        IEnumerable<IPlatformRenderSurface>? surfaces,
        Action<string>? diagnostic = null)
        => TryCreate(graphicsContext, surfaces, diagnostic, out _);

    /// <summary>Reason-channel overload (2026-11-19, Linux re-verification): the
    /// LAST diagnostic line the surface candidates emitted comes back in
    /// <paramref name="failureReason"/> — the render interface's
    /// window-target-failed reason used to read <c>ProbeLog[^1]</c>, which the
    /// failure branch's own invalidate note masked (the true cause is the
    /// surface diagnostic two entries earlier).</summary>
    public static ImpellerWindowRenderTarget? TryCreate(
        IPlatformGraphicsContext? graphicsContext,
        IEnumerable<IPlatformRenderSurface>? surfaces,
        Action<string>? diagnostic,
        out string failureReason)
    {
        var last = "";
        Action<string> sink = d =>
        {
            last = d;
            diagnostic?.Invoke(d);
        };
        var objects = surfaces?.OfType<object>() ?? Array.Empty<object>();
        IImpellerWindowPresentation? presentation =
            ImpellerBackendDiagnostics.SelectedPresentationKind == ImpellerBackendKind.Vulkan
                ? ImpellerVulkanWindowSurface.TryCreate(graphicsContext, objects, sink)
                : ImpellerWindowSurface.TryCreate(graphicsContext, objects, sink);
        failureReason = last;
        return presentation is { } p ? new ImpellerWindowRenderTarget(p) : null;
    }

    /// <summary>The per-window Impeller context this target presents through.
    /// The render-interface context captures it after a successful
    /// <c>CreateRenderTarget</c> so offscreen layers reuse the window's own
    /// context instead of a second, backend-mismatched probe context.</summary>
    internal ImpellerContext WindowContext => _presentation.Context;

    public RenderTargetProperties Properties => new()
    {
        // The wrapped framebuffer does not survive a present (GL backbuffer
        // semantics), and drawing goes straight into the swap image.
        RetainsPreviousFrameContents = false,
        IsSuitableForDirectRendering = true,
    };

    public PlatformRenderTargetState PlatformRenderTargetState =>
        System.Threading.Volatile.Read(ref _disposed) != 0
            ? PlatformRenderTargetState.Disposed
            : PlatformRenderTargetState.Ready;

    public IDrawingContextImpl CreateDrawingContext(
        RenderTargetSceneInfo sceneInfo, out RenderTargetDrawingContextProperties properties)
    {
        ObjectDisposedException.ThrowIf(System.Threading.Volatile.Read(ref _disposed) != 0, this);
        if (!_firstDrawingContextNoted)
        {
            _firstDrawingContextNoted = true;
            ImpellerBackendDiagnostics.Note("drawing-context",
                $"first window drawing context ({_presentation.PresentationKind}, {sceneInfo.Size.Width}x{sceneInfo.Size.Height})");
        }

        // One live frame lease at a time: if the compositor starts a new
        // drawing context without disposing the previous one (a defensive
        // path — the normal flow disposes), release the old lease first so
        // its platform session never outlives the frame it belonged to.
        if (_frame is { } stale)
        {
            _frame = null;
            ImpellerBackendDiagnostics.Note($"frame-{FrameNoteKind}",
                "previous frame lease still open — releasing it before acquiring a new one");
            try
            {
                stale.Dispose();
            }
            catch (Exception ex)
            {
                // 防御路径上的一次 present 失败不得从 CreateDrawingContext 裸穿
                // （本方法其余失败都收敛为 NotReady）：记诊断后继续拿新帧。
                ImpellerBackendDiagnostics.Note($"frame-{FrameNoteKind}",
                    $"stale frame lease dispose threw {ex.GetType().Name}: {ex.Message} → contained");
            }
        }

        // Perf measurement (2026-11-19), read-only: BeginFrame's timestamp is
        // the start of "one frame" — everything from here to the frame lease
        // being disposed is charged to that frame. ImpellerFrameStats.Enabled
        // is false unless the perf/smoke env var is set, in which case the
        // timestamp is simply unused.
        var frameStatsStart = ImpellerFrameStats.BeginFrame();
        long presentStartedAt = 0;

        // 失败路径守卫（L119 2026-12-17）：compositor 只捕获
        // RenderTargetNotReadyException/CorruptedException（本文件 P0-3 注释的
        // 反编译事实）——BeginFrame 里平台/native 的异常（上下文丢失、EGL 会话
        // 取不到、swapchain acquire 抛）此前会原样爬进渲染循环，每帧一条
        // "Exception when rendering"。null 帧已有 NotReady 契约，抛出的异常
        // 同样收敛为它：记一行诊断后转成 NotReady（compositor 的等待分支），
        // 而不是把异常倒进循环。
        IImpellerFrame frame;
        try
        {
            frame = _presentation.BeginFrame(in sceneInfo)
                ?? throw new RenderTargetNotReadyException(
                    $"Impeller frame unavailable ({_presentation.PresentationKind}) — see ImpellerBackendDiagnostics");
        }
        catch (RenderTargetNotReadyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note($"frame-{FrameNoteKind}",
                $"BeginFrame threw {ex.GetType().Name}: {ex.Message} → reported as NotReady " +
                "(render loop keeps waiting; a lost context surfaces this way)");
            throw new RenderTargetNotReadyException(
                $"Impeller frame acquisition threw {ex.GetType().Name}: {ex.Message} " +
                $"({_presentation.PresentationKind})");
        }

        _frame = frame;
        properties = new RenderTargetDrawingContextProperties { PreviousFrameIsRetained = false };

        // The DL built by this context is drawn and presented when the context
        // is disposed (that is when ImpellerDrawingContextImpl finishes the
        // display list). The window's ImpellerContext is passed through so the
        // context's seams (InternalContext → texture upload for the canvas
        // CPU-blit path) are live — the two-arg overload would leave them null.
        return new ImpellerDrawingContextImpl(frame.Size, _presentation.Context, dl =>
        {
            // 失败路径守卫（L152 2026-12-17）：present 回调里的任何异常此前都会
            // 从绘制上下文的 Dispose 原样穿进渲染循环（DrawFrame 的 native 失败、
            // frame.Dispose 里的 swap/present 失败都算），每帧一次 abort。现在
            // 逐段收敛：先记一行诊断，finally 里的三件清理各自兜住（一件失败
            // 不阻止其余两件、也不盖住最先的失败），最后统一转成 compositor
            // 明确捕获的 RenderTargetNotReadyException（等待分支：下一帧重试）。
            Exception? presentFailure = null;
            var framePresented = false;
            var frameSampled = false;
            try
            {
                presentStartedAt = ImpellerFrameStats.Enabled
                    ? ImpellerFrameStats.BeginFrame()
                    : 0;
                DrawFrame(frame, dl);
            }
            catch (Exception ex)
            {
                presentFailure = ex;
                ImpellerBackendDiagnostics.Note($"frame-{FrameNoteKind}",
                    $"present callback threw {ex.GetType().Name}: {ex.Message} → converged to NotReady " +
                    "(render loop keeps waiting; the frame lease is still released below)");
            }
            finally
            {
                // Present, then hand ownership back: this frame's lease is dead
                // the moment it is disposed, so _frame must stop pointing at it.
                // Leaving _frame set made the NEXT CreateDrawingContext take the
                // "stale lease" branch above and dispose an already-disposed EGL
                // session. Session.Dispose is a Monitor.Exit, so the second call
                // throws SynchronizationLockException out of the compositor's
                // Render() — which DefaultRenderLoop swallows and the window
                // never paints again (2026-11-18: frame 1 painted, frame 2+
                // aborted, window frozen while the trace log grew ~14 MB/s).
                var leaseDisposed = false;
                var presentationSucceeded = false;
                try
                {
                    frame.Dispose(); // presents (GL: closes the session → swap; Vulkan: Present → surface dispose)
                    leaseDisposed = true;
                    // L335：Vulkan 的 Present 失败不抛（返回 0 时只记账），所以
                    // "Dispose 返回了"不等于"present 成功"——成败由帧自己报告。
                    presentationSucceeded = frame.PresentSucceeded;
                }
                catch (Exception ex)
                {
                    presentFailure ??= ex;
                    ImpellerBackendDiagnostics.Note($"frame-{FrameNoteKind}",
                        $"frame lease dispose (present) threw {ex.GetType().Name}: {ex.Message} → contained");
                }
                if (ReferenceEquals(_frame, frame)) _frame = null;
                // 2026-11-23: the frame's DL too. DrawDisplayList rasterizes it
                // inside DrawFrame above, so nothing references dl after
                // present; the offscreen path already had this counterpart
                // (_lastDisplayList?.Dispose()) — the window path was missing
                // its dual (SafeHandle finalizer backstop ≠ deterministic).
                try
                {
                    dl.Dispose();
                }
                catch (Exception ex)
                {
                    presentFailure ??= ex;
                    ImpellerBackendDiagnostics.Note($"frame-{FrameNoteKind}",
                        $"display-list dispose threw {ex.GetType().Name}: {ex.Message} → contained");
                }
                // After present returns: the frame's full cost (record + draw
                // + swap) and its presentation-only share both become samples.
                // L335：只对成功帧采样——失败帧的耗时（尤其 present 半段）不进
                // p50/p95/bucket 分布，统计只描述真的画上去的帧。
                (framePresented, frameSampled) = ClassifyFrameOutcome(
                    leaseDisposed, presentationSucceeded, anyFailure: presentFailure is not null);
                try
                {
                    if (frameSampled)
                    {
                        ImpellerFrameStats.EndFrame(frameStatsStart, presentStartedAt);
                        // L385：首帧诊断行说的是"第一帧真的画上去并呈现了"，
                        // 所以只在这道 frameSampled（整帧无失败）门内打印；
                        // "首次"用独立标志而不是 _presentedFrames == 1——计数在
                        // "绘制失败但 present 成功"的帧上也会前进（Presented 只问
                        // 租约+present），拿计数当判据会让这条线永远不出现，
                        // 而后续干净帧明明都已上屏。失败帧不得宣称 drawn+presented。
                        if (!_firstCleanFrameNoted)
                        {
                            _firstCleanFrameNoted = true;
                            ImpellerBackendDiagnostics.Note("frame-drawn",
                                $"first frame drawn+presented ({_presentation.PresentationKind}, " +
                                $"{frame.Size.Width}x{frame.Size.Height}, scaling={frame.Scaling}, yFlip={frame.IsYFlipped}, " +
                                $"drawOps={ImpellerDrawingContextImpl.DebugDrawOps})");
                        }
                    }
                }
                catch { /* 统计是旁路：它失败绝不进渲染循环 */ }
            }

            // L223/L335：计数只在租约释放且 present 真的成功之后前进——此前在
            // DrawFrame 之后就加一；L335 又补上"Vulkan 失败返回不抛"这一半：
            // Dispose 返回不等于像素被接受。失败帧仍由 surface 记进 device-lost
            // 账本（NotePresentFailure），只是不再冒充"已呈现"。
            if (framePresented)
            {
                _presentedFrames++;
            }

            // Converged failure: the compositor's Render() catches exactly this
            // type (P0-3 decompiled fact) and takes its waiting branch.
            if (presentFailure is RenderTargetNotReadyException notReady)
                throw notReady;
            if (presentFailure is not null)
                throw new RenderTargetNotReadyException(
                    $"Impeller present failed ({_presentation.PresentationKind}): " +
                    $"{presentFailure.GetType().Name}: {presentFailure.Message}");
        });
    }


    /// <summary>Draws one finished display list into the frame's surface.
    /// When the platform session reports a bottom-up framebuffer
    /// (<c>IsYFlipped</c> — none of the wired platforms do today, but the
    /// session contract allows it), the DL is drawn through a vertical-flip
    /// wrapper DL so the framebuffer rows end up upright. Split out so the
    /// flip decision is a reviewable, pure-static seam.</summary>
    private static void DrawFrame(IImpellerFrame frame, ImpellerDisplayList dl)
    {
        var flip = ImpellerYFlip.WrapMatrixFor(frame.IsYFlipped, frame.Size);
        if (flip is null)
        {
            frame.Surface.DrawDisplayList(dl);
            return;
        }

        using var wrapper = ImpellerDisplayListBuilder.New(null)
            ?? throw new InvalidOperationException("ImpellerDisplayListBuilder.New returned null while wrapping a Y-flipped frame");
        wrapper.SetTransform(flip.Value);
        wrapper.DrawDisplayList(dl, 1f);
        using var wrapped = wrapper.CreateDisplayListNew();
        frame.Surface.DrawDisplayList(wrapped);
    }

    /// <summary>Pure outcome rule for one frame lease, split out so both
    /// decisions are pinned by tests without GL:
    /// <list type="bullet">
    /// <item><c>Presented</c> — the lease's Dispose completed AND the
    /// presentation itself succeeded. The second half matters on Vulkan:
    /// <c>ImpellerSurface.Present()</c> returning 0 is a failure that is
    /// recorded (device-lost ledger) but does not throw, so "Dispose
    /// returned" alone would count a failed frame as a returned lease
    /// (L335).</item>
    /// <item><c>SampleStats</c> — additionally no other failure happened in
    /// the frame callback (draw, display-list dispose): the frame-time
    /// distribution describes successful frames only (L335).</item>
    /// </list></summary>
    internal static (bool Presented, bool SampleStats) ClassifyFrameOutcome(
        bool leaseDisposed, bool presentationSucceeded, bool anyFailure)
        => (leaseDisposed && presentationSucceeded,
            leaseDisposed && presentationSucceeded && !anyFailure);

    /// <summary>Frames whose lease was returned with a successful
    /// presentation (Vulkan: Present returned non-zero; GL: the session's
    /// swap returned without throwing) — the smoke hook's honest counter
    /// ("did anything reach the screen path at all"). A failed present is
    /// not counted (L335); the surface already recorded it in the device-lost
    /// ledger. A frame whose drawing failed but whose present still succeeded
    /// is counted here (a presentation did happen) but is never sampled into
    /// the frame-time distribution and never witnessed as "drawn+presented"
    /// (L385) — the first-frame note is the stricter drawn-and-presented
    /// witness.</summary>
    public int PresentedFrames => _presentedFrames;

    public void Dispose()
    {
        // 幂等且跨线程只生效一次（L223）。
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        var frame = _frame;
        _frame = null;
        try
        {
            frame?.Dispose();
        }
        finally
        {
            // presentation 的释放绝不能因一次 present 失败被跳过：它会连带
            // 泄漏 Impeller context、swapchain 与 fence_waiter 线程。
            _presentation.Dispose();
        }
    }
}

/// <summary>Vertical-flip helper for bottom-up framebuffers. Pure and internal
/// so the matrix (and the no-flip null) are pinned by tests without any GL.</summary>
internal static class ImpellerYFlip
{
    /// <summary>The row-fllection matrix for a framebuffer of
    /// <paramref name="size"/> pixels (row-vector convention, translation in
    /// M41/M42 — same convention the render core's native probes pinned), or
    /// null when no flip is needed.</summary>
    internal static ImpellerMatrix? WrapMatrixFor(bool isYFlipped, PixelSize size)
    {
        if (!isYFlipped)
            return null;
        // y' = height - y  →  scaleY = -1, translateY = height.
        return new ImpellerMatrix
        {
            Matrix = new System.Numerics.Matrix4x4(
                1f, 0f, 0f, 0f,
                0f, -1f, 0f, 0f,
                0f, 0f, 1f, 0f,
                0f, size.Height, 0f, 1f),
        };
    }
}

/// <summary>
/// D-6（2026-11-20，车道 D）：device-lost 聚合器——把各窗口呈现引擎的"设备已
/// 判失"报告聚合成一个进程级布尔，并接上
/// <see cref="ImpellerRenderInterface.DeviceLostHook"/>（internal 同程序集，从
/// 本车道自己的文件接线，不改 ImpellerRenderInterface.cs），让
/// <c>IPlatformRenderInterfaceContext.IsLost</c> 从恒 false 变成诚实值
/// （评估 D-6：丢失永不上报、丢帧循环不自愈）。
///
/// 判失来源（首批）：Vulkan 路连续
/// <c>ImpellerVulkanWindowSurface.DeviceLostThreshold</c> 帧失败（rebuild 失败 /
/// acquire null / present 失败）。GL 路的 EGL CONTEXT_LOST 接缝在本车道文件
/// 集之外（ImpellerWindowSurface），见报告 §D-6 的后续票。
///
/// 线程模型：集合操作全部在 Gate 内；IsLost 契约要求线程安全（Avalonia 文档
/// 原文）。窗口表面 Dispose 时 Withdraw——死窗口的丢失不再拖累新窗口。
/// </summary>
internal static class ImpellerDeviceLost
{
    private static readonly object Gate = new();
    private static readonly HashSet<object> Lost = new();

    /// <summary>一个呈现引擎报告设备已失。同时确保 DeviceLostHook 已接线
    /// （已有测试注入的 hook 不覆盖——测试是 hook 的合法主人）。</summary>
    public static void ReportPresentationLost(object presentation)
    {
        lock (Gate)
        {
            Lost.Add(presentation);
        }

        EnsureHooked();
    }

    /// <summary>呈现引擎退场（窗口关闭）——从聚合里摘除。</summary>
    public static void Withdraw(object presentation)
    {
        lock (Gate)
        {
            Lost.Remove(presentation);
        }
    }

    /// <summary>是否有任何活着的呈现引擎报告过 device lost。</summary>
    public static bool AnyLost
    {
        get { lock (Gate) { return Lost.Count > 0; } }
    }

    /// <summary>测试：hook 是否已由本聚合器接线。</summary>
    internal static bool IsHookWired => ImpellerRenderInterface.DeviceLostHook is not null;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Lost.Clear();
        }
    }

    /// <summary>接线（幂等，重复调用无害）。用"为空才占"而不是一次性 latch：
    /// R2 的既有用例会注入自己的 hook 并在 finally 里还原 null——latch 会让
    /// 那次还原之后我们永远接不回来。</summary>
    private static void EnsureHooked()
    {
        if (ImpellerRenderInterface.DeviceLostHook is null)
            ImpellerRenderInterface.DeviceLostHook = static () => AnyLost;
    }
}
