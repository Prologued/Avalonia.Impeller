using System.Runtime.InteropServices;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Surfaces;
using Avalonia.Platform;
using NImpeller;
using RenderTargetSceneInfo = Avalonia.Platform.IRenderTarget.RenderTargetSceneInfo;

namespace Avalonia.Impeller.Platform;

/// <summary>One frame lease independent of how the framebuffer was obtained
/// (GL wrapped FBO or Vulkan swapchain). <see cref="ImpellerWindowRenderTarget"/>
/// orchestrates against this so the two presentation paths share one
/// orchestration; implementations present on <see cref="Dispose"/> (GL: the
/// platform session resolves MSAA and swaps; Vulkan: Present then surface
/// dispose).</summary>
public interface IImpellerFrame : IDisposable
{
    /// <summary>The native surface to draw the frame's display list into.
    /// Non-null for the frame's lifetime.</summary>
    ImpellerSurface Surface { get; }

    /// <summary>Framebuffer size in physical pixels.</summary>
    PixelSize Size { get; }

    /// <summary>DPI scaling of the frame.</summary>
    double Scaling { get; }

    /// <summary>True when the platform's framebuffer is bottom-up (none of
    /// the wired presentations report it today; the wrapper-DL flip still
    /// applies through <see cref="ImpellerYFlip"/>).</summary>
    bool IsYFlipped { get; }

    /// <summary>Whether the presentation performed by <see cref="IDisposable.Dispose"/>
    /// actually succeeded. Read AFTER Dispose: false before it, and it stays
    /// false when Dispose threw or the underlying present reported a failure.
    /// The window render target uses it so a failed present is never counted as
    /// a returned lease (L335). GL implementations can only report "the platform
    /// session's swap returned without throwing" — a swap that fails silently
    /// inside EGL is not observable here.
    /// <para>
    /// Vulkan return convention (L385, pinned from the two existing call
    /// sites): <c>ImpellerSurface.Present()</c> returns <c>int</c> where
    /// <b>0 means failure and any non-zero value means success</b>. Both
    /// places that read the value treat it that way:
    /// <see cref="Avalonia.Impeller.ImpellerRenderBackendSelector"/>
    /// (<c>var presented = surface.Present() != 0;</c>) and the Vulkan probe in
    /// <c>Platform/ImpellerVulkanProbe.cs</c>
    /// (<c>var presented = surface.Present() != 0;</c>; its comment says the C
    /// SDK returns bool-as-int: non-zero = success). The same reading is why
    /// <see cref="ImpellerVulkanWindowSurface"/>'s failure note logs
    /// "Present returned {result} (0=false)". An implementation must therefore
    /// set this property only for a non-zero return: a zero return is a failed
    /// present even though Dispose completed without throwing.
    /// </para></summary>
    bool PresentSucceeded { get; }
}

/// <summary>Per-window presentation engine: owns the backend context and
/// hands out frame leases. Implemented twice —
/// <see cref="ImpellerWindowSurface"/> (GL wrapped FBO) and
/// <see cref="ImpellerVulkanWindowSurface"/> (Vulkan swapchain) — and
/// consumed by <see cref="ImpellerWindowRenderTarget"/>, which the render
/// interface instantiates after consulting
/// <see cref="ImpellerBackendDiagnostics.SelectedPresentationKind"/>.</summary>
public interface IImpellerWindowPresentation : IDisposable
{
    /// <summary>The native Impeller context shared by every frame of this
    /// window (per-context GPU bookkeeping — texture caches — keys on it).</summary>
    ImpellerContext Context { get; }

    /// <summary>Diagnostic name of the presentation path ("gl" / "vulkan").</summary>
    string PresentationKind { get; }

    /// <summary>Opens one frame at the scene's size. Returns null when the
    /// presentation could not produce a frame this time (caller reports
    /// NotReady; never a stub surface).</summary>
    IImpellerFrame? BeginFrame(in RenderTargetSceneInfo sceneInfo);
}

/// <summary>One frame's presentation lease. Dispose in reverse: drop the
/// native <see cref="ImpellerSurface"/> first, then the platform session
/// (which for the GL path resolves MSAA and swaps buffers).</summary>
public sealed class ImpellerFrame : IImpellerFrame
{
    private readonly IDisposable _platformSession;
    private ImpellerSurface? _surface;
    /// <summary>0/1，Interlocked 置位：两个 owner（绘制回调与陈旧租约释放）
    /// 可能收尾同一帧，surface+平台会话必须恰好释放一次（L223）。</summary>
    private int _disposed;
    /// <summary>L335：present（平台会话 swap）是否无异常完成。只在 Dispose
    /// 里、会话 Dispose 返回之后置真；二次 Dispose 是 no-op，取值保持。</summary>
    private bool _presentSucceeded;

    internal ImpellerFrame(ImpellerSurface surface, PixelSize size, double scaling, bool isYFlipped, IDisposable platformSession)
    {
        _surface = surface;
        _platformSession = platformSession;
        Size = size;
        Scaling = scaling;
        IsYFlipped = isYFlipped;
    }

    /// <summary>The native surface to draw the frame's display list into.
    /// Non-null for the frame's lifetime.</summary>
    public ImpellerSurface Surface => _surface ?? throw new ObjectDisposedException(nameof(ImpellerFrame));

    /// <summary>Framebuffer size in physical pixels (from the live platform
    /// session — reflects window resizes frame by frame).</summary>
    public PixelSize Size { get; }

    /// <summary>DPI scaling of the frame (matches the Avalonia session).</summary>
    public double Scaling { get; }

    /// <summary>True when the platform's framebuffer is bottom-up (GL-on-Win32
    /// via ANGLE reports false here — Avalonia's session already normalizes;
    /// Impeller output for a wrapped FBO follows the FBO's own orientation).
    /// Consumed by <see cref="ImpellerWindowRenderTarget"/>: when true, the
    /// frame's display list is drawn through a vertical-flip wrapper so a
    /// bottom-up framebuffer shows an upright image.</summary>
    public bool IsYFlipped { get; }

    /// <inheritdoc/>
    public bool PresentSucceeded => _presentSucceeded;

    public void Dispose()
    {
        // Idempotent BY CONTRACT: two owners call this (the drawing-context
        // callback presents, and ImpellerWindowRenderTarget releases a lease it
        // believes is stale). Avalonia's EglPlatformSurfaceRenderTargetBase.
        // Session.Dispose is a Monitor.Exit — a second Dispose throws
        // SynchronizationLockException from an unsynchronized block, which the
        // compositor turns into a permanent render-loop abort (observed
        // 2026-11-18: every frame after the first threw; the window froze on
        // frame 1 while the trace log grew ~14 MB/s).
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _surface?.Dispose();
        _surface = null;
        _platformSession.Dispose();
        // L335：会话的 Dispose 返回 = MSAA 解析 + swap 走完（抛异常时上面
        // 直接上抛，这一行不执行，PresentSucceeded 保持 false）。
        _presentSucceeded = true;
    }
}

/// <summary>Lifecycle bookkeeping for the per-window <see cref="NImpeller.ImpellerContext"/>
/// instances created by <see cref="ImpellerWindowSurface"/>. Two consumers:
/// <list type="bullet">
/// <item>the render interface resolves the live window context for offscreen
/// work instead of holding a second, backend-mismatched probe context
/// (the "one context per window, no orphan probe context" rule);</item>
/// <item>the bitmap lane's per-context texture caches subscribe to
/// <see cref="ContextDisposing"/> to evict entries whose GL handles died with
/// the window (see handoff-impeller-r3.md — the seam is deliberate: identity
/// in, invalidation event out, no bitmap types involved here).</item>
/// </list>Thread-safe; called from the render thread only in practice.</summary>
public static class ImpellerContextLifetime
{
    private static readonly object Gate = new();
    private static readonly List<ImpellerContext> Live = new();

    /// <summary>Raised on the disposing thread right BEFORE a window's
    /// ImpellerContext goes away (or is deliberately leaked — see the
    /// thread-affinity note on <see cref="ImpellerWindowSurface.Dispose"/>).
    /// Subscribers must evict everything keyed on that instance.</summary>
    public static event Action<ImpellerContext>? ContextDisposing;

    /// <summary>Registers a freshly created window context (becomes
    /// <see cref="Latest"/> until it is disposed).</summary>
    internal static void Register(ImpellerContext context)
    {
        lock (Gate) { Live.Add(context); }
    }

    /// <summary>Removes a context and raises <see cref="ContextDisposing"/>.
    /// Internal twin of the event for tests of the tracker mechanics.</summary>
    internal static void NotifyDisposing(ImpellerContext context)
    {
        lock (Gate) { Live.RemoveAll(c => ReferenceEquals(c, context)); }
        ContextDisposing?.Invoke(context);
    }

    /// <summary>The most recently created still-live window context, or null
    /// before the first window / after the last one closed.</summary>
    public static ImpellerContext? Latest
    {
        get { lock (Gate) { return Live.Count > 0 ? Live[^1] : null; } }
    }

    /// <summary>How many window contexts are alive (diagnostics; multi-window
    /// smoke asserts one per open window).</summary>
    public static int LiveCount
    {
        get { lock (Gate) { return Live.Count; } }
    }
}

/// <summary>Owns the native Impeller context for one window and produces
/// per-frame <see cref="ImpellerFrame"/> leases. This is the platform
/// presentation half of the backend; the render core calls it from its
/// <c>IPlatformRenderInterfaceContext.CreateRenderTarget</c>:
///
/// <list type="number">
/// <item>Per window: <see cref="TryCreate"/> with the platform graphics
/// context and the surfaces enumerable the compositor handed over. Both
/// wired platforms — Windows (ANGLE) and Linux/X11 (EGL, the default
/// X11RenderingMode; GLX contexts implement the same interfaces) — wrap the
/// window's GL framebuffer (FBO) via <c>ImpellerSurfaceCreateWrappedFBONew</c>.
/// macOS is intentionally not wired (the public API hands out an MTLTexture,
/// not a CAMetalDrawable).</item>
/// <item>Per frame: <see cref="BeginFrame"/> opens Avalonia's GL session
/// (current context + bound window framebuffer at the session's CURRENT
/// size — window resizes are picked up per frame, no cached swapchain),
/// queries whichever FBO is bound, and wraps it. Dispose the returned frame
/// after drawing to present.</item>
/// </list>
///
/// The Linux Vulkan swapchain path that used to live here was REMOVED
/// (2026-11-18, R2 lane): NImpeller 3.50.0.1's <c>ImpellerVulkanSwapchain</c>
/// exposes only <c>AcquireNextSurfaceNew</c> — no size query, no resize, and
/// Impeller owns its own VkInstance so Avalonia's surface cannot be reused.
/// A frame path that cannot learn its own pixel size would cull everything
/// (the old stub returned PixelSize(0,0) — "looks implemented, renders
/// nothing"). Presenting through the SAME wrapped-FBO path as Windows is both
/// real and resize-correct; upstream's own Android Vulkan swapchain is broken
/// the same way (flutter#163070), which settles the direction.
///
/// Threading: Impeller's GLES context must be created, used, and collected on
/// ONE thread (impeller.h warning). Treat every member of this class as
/// render-thread-only; <see cref="Dispose"/> checks the thread and leaks the
/// native context (loudly, in diagnostics) rather than freeing it from the
/// wrong thread.</summary>
public sealed class ImpellerWindowSurface : IImpellerWindowPresentation
{
    private const int GlFramebufferBinding = 0x8CA6; // GL_FRAMEBUFFER_BINDING

    // Test seams for the OS dispatch (headless Windows CI cannot flip
    // OperatingSystem.IsLinux; the dispatch itself is what needs pinning).
    // They feed the platform MATRIX (ImpellerPlatformMatrix) rather than a
    // hand-written if-chain, so the selector, this class and the README all
    // read the same answer.
    internal static Func<bool> IsWindowsOverride = OperatingSystem.IsWindows;
    internal static Func<bool> IsLinuxOverride = OperatingSystem.IsLinux;

    /// <summary>Full-facts test seam: when set, replaces the matrix input
    /// wholesale (Wayland vs X11, macOS, Android, browser branches).</summary>
    internal static Func<ImpellerPlatformFacts>? FactsOverrideForTests;

    /// <summary>The matrix answer for the platform this call is running on,
    /// with the OS-override seams applied (tests only; production overrides
    /// read the real predicates).</summary>
    internal static ImpellerPlatformInfo CurrentPlatform()
    {
        if (FactsOverrideForTests is { } facts)
            return ImpellerPlatformMatrix.Describe(facts());

        var real = ImpellerPlatformMatrix.CurrentFacts();
        var overridden = real with
        {
            IsWindows = IsWindowsOverride(),
            IsLinux = IsLinuxOverride(),
        };
        // If the seams claim Windows/Linux while the real OS is macOS/Android,
        // drop the conflicting flags — the seam exists to test the GL dispatch,
        // not to impersonate another OS.
        if (overridden.IsWindows || overridden.IsLinux)
        {
            overridden = overridden with { IsMacOS = false, IsAndroid = false, IsBrowser = false };
        }

        return ImpellerPlatformMatrix.Describe(overridden);
    }

    private readonly IGlContext? _gl;
    private readonly IGlPlatformSurfaceRenderTarget? _glRenderTarget;
    private readonly int _creatorThreadId;
    /// <summary>0/1，Interlocked 置位：Dispose 幂等且跨线程只生效一次。</summary>
    private int _disposed;

    private ImpellerWindowSurface(ImpellerContext context, IGlContext gl, IGlPlatformSurfaceRenderTarget glRenderTarget)
    {
        Context = context;
        _gl = gl;
        _glRenderTarget = glRenderTarget;
        _creatorThreadId = Environment.CurrentManagedThreadId;
        ImpellerContextLifetime.Register(context);
    }

    /// <summary>The native Impeller context shared by every frame of this
    /// window (created once — context creation is heavyweight). Distinct per
    /// window: two windows never share a context, so per-context GPU
    /// bookkeeping (texture caches) is keyed correctly.</summary>
    public ImpellerContext Context { get; }

    /// <summary>Always <c>"gl"</c> — both wired platforms present through the
    /// wrapped-FBO GL path (kept as a property for diagnostics/smoke lines).</summary>
    public string PresentationKind => "gl";

    /// <summary>Creates the window surface for the platform the process is
    /// running on. Returns null (with diagnostics written) when the platform
    /// is not wired or the surfaces enumerable has nothing usable — the caller
    /// decides what a null means for the frame (usually: report and stay
    /// blank rather than crash).</summary>
    /// <param name="graphicsContext">The window's platform graphics context
    /// (<see cref="IGlContext"/> — ANGLE on Windows, EGL/GLX on X11).</param>
    /// <param name="surfaces">The platform surfaces enumerable passed to
    /// <c>IPlatformRenderInterfaceContext.CreateRenderTarget</c> — expected to
    /// contain an <see cref="IGlPlatformSurface"/>.</param>
    /// <param name="diagnostic">Optional sink for step-by-step outcomes.</param>
    public static ImpellerWindowSurface? TryCreate(
        IPlatformGraphicsContext? graphicsContext,
        IEnumerable<object>? surfaces,
        Action<string>? diagnostic = null)
    {
        surfaces ??= Array.Empty<object>();
        try
        {
            var platform = CurrentPlatform();
            if (platform.IsSupported)
                return TryCreateGl(graphicsContext, surfaces, diagnostic);

            // Unsupported platform: the reason carries the platform name and the
            // concrete gap (Metal drawable / no Android GL surface / no native
            // library in the browser). Never a stub surface.
            diagnostic?.Invoke($"platform not wired: {platform.Describe()}");
            ImpellerBackendDiagnostics.Note("surface", $"platform not wired: {platform.Describe()}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }
        catch (Exception ex)
        {
            diagnostic?.Invoke($"window surface creation threw: {ex.GetType().Name}: {ex.Message}");
            ImpellerBackendDiagnostics.Note("surface", $"threw {ex.GetType().Name}: {ex.Message}");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }
    }

    // ------------------------------------------------------------------ GL --

    private static ImpellerWindowSurface? TryCreateGl(
        IPlatformGraphicsContext? graphicsContext, IEnumerable<object> surfaces, Action<string>? diag)
    {
        if (graphicsContext is not IGlContext gl)
        {
            var what = string.Join(",", surfaces.Select(s => s.GetType().Name).Distinct());
            var platform = CurrentPlatform();
            diag?.Invoke(
                $"presentation requires an IGlContext (Windows: ANGLE; Linux: X11 with Egl/Glx rendering mode), " +
                $"got {graphicsContext?.GetType().Name ?? "null"}; surfaces=[{what}]; platform={platform.Describe()}");
            ImpellerBackendDiagnostics.Note("surface-gl",
                $"no IGlContext (got {graphicsContext?.GetType().Name ?? "null"}; " +
                $"{platform.Title} → {platform.Path}; native-Wayland windows are not wired)");
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }

        var glSurface = surfaces.OfType<IGlPlatformSurface>().FirstOrDefault();
        if (glSurface is null)
        {
            var what = string.Join(",", surfaces.Select(s => s.GetType().Name).Distinct());
            diag?.Invoke($"no IGlPlatformSurface in the window's surfaces enumerable (has: [{what}])");
            ImpellerBackendDiagnostics.Note("surface-gl", $"no IGlPlatformSurface (has: [{what}])");
            // A machine that passed the deep probe yesterday but lost its GL
            // surface today (driver update, composition mode change) must
            // re-probe on next startup, not trust the cached pass forever.
            ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
            return null;
        }

        // The Impeller GLES context binds itself to the CURRENT GL context of
        // this thread at creation time — so make the window's context current
        // for the duration of the creation.
        using (gl.EnsureCurrent())
        {
            var renderTarget = glSurface.CreateGlRenderTarget(gl);
            // 失败路径守卫（L119 2026-12-17）：renderTarget 是平台会话资源，
            // 只有成功返回的 ImpellerWindowSurface 才在 Dispose 里放它。此前的
            // 两条失败出口（CreateOpenGLESNew 返回 null / 抛异常）直接离场，
            // 每窗口泄漏一个 IGlPlatformSurfaceRenderTarget（GL 会话锁）。
            ImpellerContext? context;
            try
            {
                context = ImpellerContext.CreateOpenGLESNew(gl.GlInterface.GetProcAddress);
            }
            catch
            {
                try { renderTarget.Dispose(); } catch { /* 防御性：清理失败不盖住主异常 */ }
                throw;
            }
            if (context is null)
            {
                try { renderTarget.Dispose(); } catch { /* 防御性：清理失败不盖住主结果 */ }
                diag?.Invoke("ImpellerContext.CreateOpenGLESNew returned null");
                ImpellerBackendDiagnostics.Note("surface-gl", "Impeller GLES context null");
                ImpellerProbeCache.InvalidateForEnvironmentChangeIfNoLiveWindow();
                return null;
            }
            diag?.Invoke($"gl context OK (renderer={SafeRenderer(gl)})");
            ImpellerBackendDiagnostics.Note("surface-gl", $"created (renderer={SafeRenderer(gl)})");
            return new ImpellerWindowSurface(context, gl, renderTarget);
        }
    }

    /// <summary>Per-frame GL path: open Avalonia's GL session (this makes the
    /// context current and binds the window's framebuffer — FBO 0 or the MSAA
    /// FBO Avalonia configured, at the session's CURRENT size), query whichever
    /// FBO is bound, and wrap it with <c>ImpellerSurfaceCreateWrappedFBONew</c>.
    /// Disposing the returned frame disposes the native surface and closes the
    /// session (which resolves MSAA and swaps buffers). Because size and
    /// scaling come from the live session each frame, window resizes and
    /// PerMonitorV2 DPI changes are picked up without any cached swapchain
    /// rebuild.</summary>
    public IImpellerFrame? BeginFrame(in RenderTargetSceneInfo sceneInfo)
    {
        ObjectDisposedException.ThrowIf(System.Threading.Volatile.Read(ref _disposed) != 0, this);
        if (_glRenderTarget is null || _gl is null)
            return null; // defensive: GL is the only wired presentation

        var session = _glRenderTarget.BeginDraw(sceneInfo);
        try
        {
            _gl.GlInterface.GetIntegerv(GlFramebufferBinding, out var fbo);
            var surface = Context.SurfaceCreateWrappedFBONew(
                (ulong)fbo,
                ImpellerPixelFormat.kImpellerPixelFormatRGBA8888,
                new ImpellerISize(session.Size.Width, session.Size.Height));
            if (surface is null)
            {
                ImpellerBackendDiagnostics.Note("frame-gl", $"FBO {fbo} wrap failed at {session.Size}");
                session.Dispose();
                return null;
            }
            // The session (not the raw FBO id) owns the lease lifetime.
            return new ImpellerFrame(surface, session.Size, session.Scaling, session.IsYFlipped, session);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Thread-affinity policy (impeller.h): a GLES context freed from
    /// a non-creator thread is undefined behavior. The honest options are
    /// "leak deliberately + say so" or "free only on the creator thread" —
    /// we pick the leak and record it. Pure function so tests pin the policy.</summary>
    internal static bool ShouldLeakContextOnDispose(int creatorThreadId, int currentThreadId)
        => creatorThreadId != currentThreadId;

    public void Dispose()
    {
        // 幂等且跨线程只生效一次（L223）：两个 owner 同时收尾时 bool 的
        // check-then-act 会让整段释放跑两遍（render target 与 context 双释放）。
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        try
        {
            _glRenderTarget?.Dispose();
        }
        catch (Exception ex)
        {
            // 平台会话释放失败不得跳过 context 策略（否则 context 与 caches 泄漏）。
            ImpellerBackendDiagnostics.Note("surface",
                $"GL platform render target dispose threw {ex.GetType().Name}: {ex.Message} → contained");
        }

        // Evict per-context GPU bookkeeping FIRST (subscribers must not touch
        // the context — this runs before its refcount drops). 订阅者异常同样
        // 不得阻止 context 释放。
        try
        {
            ImpellerContextLifetime.NotifyDisposing(Context);
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("surface",
                $"context-disposing subscriber threw {ex.GetType().Name}: {ex.Message} → contained (context policy still runs)");
        }

        if (ShouldLeakContextOnDispose(_creatorThreadId, Environment.CurrentManagedThreadId))
        {
            // Deliberate leak: freeing a GLES context off its creation thread is
            // UB per impeller.h. One diagnostic line, never a throw.
            ImpellerBackendDiagnostics.Note("surface",
                $"GLES context leaked deliberately: disposed on thread {Environment.CurrentManagedThreadId}, " +
                $"created on {_creatorThreadId} (impeller.h thread affinity)");
            return;
        }
        Context.Dispose();
    }

    private static string SafeRenderer(IGlContext gl)
    {
        try { var s = gl.GlInterface.Renderer; return string.IsNullOrWhiteSpace(s) ? "?" : s; }
        catch { return "?"; }
    }
}
