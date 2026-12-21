using System.Diagnostics;
using Avalonia.Platform;

namespace Avalonia.Impeller;

/// <summary>Which rendering backend the process is running (or attempted to
/// run) with. <see cref="Skia"/> is always the safe default.</summary>
public enum ImpellerRenderBackend
{
    /// <summary>Not decided yet (no selector ran).</summary>
    None = 0,

    /// <summary>The stock Avalonia.Skia path — the default and the fallback.
    /// </summary>
    Skia = 1,

    /// <summary>The Impeller backend (NImpeller native library).</summary>
    Impeller = 2,
}

/// <summary>How the Impeller backend presents frames once selected: through
/// the window's GL framebuffer (wrapped FBO — the 2026-11-18 path) or through
/// a Vulkan swapchain (the 2026-11-19 path). The selector records its choice
/// here so every later seam reads the ONE answer: the render-target factory
/// dispatches on it, and the Win32-composition / X11-rendering-mode GL
/// prerequisites are only applied in <see cref="Gl"/> mode (a DXGI
/// composition swapchain and a Vulkan swapchain would fight over the same
/// HWND's presentation rights; see ImpellerVulkanWindowSurface).
/// Default <see cref="Gl"/> keeps the pre-Vulkan behavior for any caller that
/// activates Impeller without running the selector.</summary>
public enum ImpellerBackendKind
{
    /// <summary>Wrapped-window-FBO GLES presentation (Windows ANGLE /
    /// Linux EGL/GLX). The original and fallback path.</summary>
    Gl = 0,

    /// <summary>Vulkan swapchain presentation (Impeller-owned VkInstance,
    /// external VkSurfaceKHR per window).</summary>
    Vulkan = 1,
}

/// <summary>The integration seam between this package's plumbing (backend
/// selector, subsystem registration, platform presentation) and the Impeller
/// render core (the <see cref="IPlatformRenderInterface"/> implementation that
/// maps Avalonia drawing calls to Impeller display lists).
///
/// The render core is a separate module. It registers itself at module init:
/// <code>
/// ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
/// {
///     Name = "ImpellerCore",
///     RenderInterfaceFactory = static () => new ImpellerPlatformRenderInterface(),
///     FontManagerFactory = static () => new ImpellerFontManager(),
/// });
/// </code>
/// Until that happens the backend selector honestly reports
/// "integration not registered" and the app stays on Skia — the absence of a
/// core must degrade into a fallback, never into a blank window.</summary>
public sealed class ImpellerRenderIntegration
{
    /// <summary>Creates the Impeller implementation of
    /// <see cref="IPlatformRenderInterface"/>. Called once, inside the
    /// rendering-subsystem initializer (i.e. on the UI thread, after platform
    /// init, before the first window is created).</summary>
    public required Func<IPlatformRenderInterface> RenderInterfaceFactory { get; init; }

    /// <summary>Optional <see cref="IFontManagerImpl"/> (Impeller typography).
    /// When null the subsystem registration logs a warning and no font manager
    /// override is bound — Skia's is NOT available in impeller mode because
    /// its initializer never runs, so text may be missing until the typography
    /// module registers here.</summary>
    public Func<IFontManagerImpl>? FontManagerFactory { get; init; }

    /// <summary>Diagnostic name of the integrating module.</summary>
    public string? Name { get; init; }
}

/// <summary>Process-wide, thread-safe record of the renderer-backend decision:
/// what was requested, what was selected, why it fell back, and what the
/// capability probes actually saw. The app reads this for the status bar and
/// startup logs; tests read it to assert the fallback ladder.
/// <para>
/// Entry format: <c>step: result (+NNms)</c> — the millisecond delta since the
/// PREVIOUS entry, so a startup log reads as a timeline (the 4-7 s
/// first-frame investigation lives off this). Repeated identical entries are
/// collapsed in place as <c>step: result ×N</c>: a machine whose window GL
/// surface is missing retries render-target creation every frame, and an
/// unbounded per-frame log once drowned everything else in thousands of
/// lines. The log is also hard-capped (oldest entries dropped) for the same
/// reason.</para></summary>
public static class ImpellerBackendDiagnostics
{
    private const int MaxEntries = 4096;

    private static readonly object Gate = new();
    private static readonly List<string> ProbeLogImpl = new();
    private static readonly Dictionary<string, (int Index, int Count)> DuplicateIndex = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static long _lastTickMs;
    private static ImpellerRenderIntegration? _integration;

    /// <summary>Backend chosen for this process. <see cref="ImpellerRenderBackend.None"/>
    /// until a selector ran.</summary>
    public static ImpellerRenderBackend Selected { get; private set; } = ImpellerRenderBackend.None;

    /// <summary>How the Impeller backend presents frames (GL wrapped FBO vs
    /// Vulkan swapchain). Defaults to <see cref="ImpellerBackendKind.Gl"/> so
    /// every pre-Vulkan caller keeps byte-identical behavior; the selector
    /// records <see cref="ImpellerBackendKind.Vulkan"/> only after the Vulkan
    /// decision actually won. The render-target factory and the GL
    /// prerequisites (Win32 composition override, X11 GL rendering mode) read
    /// this — one decision, every seam agrees.</summary>
    public static ImpellerBackendKind SelectedPresentationKind { get; private set; }
        = ImpellerBackendKind.Gl;

    /// <summary>Raw value of the selector environment variable (null = unset
    /// → default Skia).</summary>
    public static string? Requested { get; private set; }

    /// <summary>Why an Impeller request was downgraded to Skia (null when
    /// Impeller is active, or when Skia was requested outright). This is the
    /// string shown to the user — first failure of the probe ladder, not a
    /// stack trace.</summary>
    public static string? FallbackReason { get; private set; }

    /// <summary>When <see cref="Selected"/> was decided (UTC).</summary>
    public static DateTimeOffset? DecidedAtUtc { get; private set; }

    /// <summary>
    /// Why window presentation failed after Impeller was selected and activated
    /// (P0-3, 2026-11-18). Null while the window path is healthy (or before a
    /// window was ever attempted).
    /// <para>
    /// Before this existed, <see cref="Describe"/> kept saying "Impeller"
    /// forever after activation — a user whose window then failed to acquire a
    /// GL surface saw a blank window and a status bar claiming the backend was
    /// running. The render interface records the first window-creation failure
    /// here (one-time) so the honest state is observable from the status bar,
    /// logs and tests: "selected but window failed: reason".
    /// </para>
    /// </summary>
    public static string? WindowFailureReason { get; private set; }

    /// <summary>Chronological record of every probe step (native load,
    /// platform gate, integration, GL context test) with its outcome and
    /// elapsed-ms delta — the honest "how far did it get, how long did each
    /// step take" ladder for logs and smoke markers.</summary>
    public static IReadOnlyList<string> ProbeLog
    {
        get { lock (Gate) { return ProbeLogImpl.ToArray(); } }
    }

    /// <summary>The NImpeller managed-bindings version this process actually
    /// loaded (2026-11-21 upstream-alignment lane), e.g. <c>3.50.0.1</c>.
    /// Upstream bug reports (NImpeller issue #7, Avalonia issue #22886) always
    /// need to know which engine build a report is against, so the version now
    /// rides along the <c>native:</c> probe entry and is queryable here for
    /// status bars. Read once and cached; <c>"?"</c> when the assembly name
    /// cannot be read (never throws — diagnostics must not break the thing
    /// being diagnosed).</summary>
    public static string NimpellerBindingsVersion
    {
        get
        {
            if (_nimpellerVersion is null)
            {
                try { _nimpellerVersion = typeof(NImpeller.ImpellerContext).Assembly.GetName().Version?.ToString() ?? "?"; }
                catch { _nimpellerVersion = "?"; }
            }
            return _nimpellerVersion;
        }
    }

    private static string? _nimpellerVersion;

    /// <summary>True once <see cref="UseImpeller"/> actually activated the
    /// Impeller render interface (as opposed to merely being selected).
    /// </summary>
    public static bool Activated { get; private set; }

    /// <summary>Registers the render core (see <see cref="ImpellerRenderIntegration"/>).
    /// Safe to call before or after the selector runs; the selector re-reads
    /// this at decide time. Idempotent — the last registration wins.</summary>
    public static void RegisterIntegration(ImpellerRenderIntegration integration)
    {
        ArgumentNullException.ThrowIfNull(integration);
        lock (Gate) { _integration = integration; }
        Note("integration", $"registered '{integration.Name ?? "unnamed"}'");
    }

    /// <summary>Restores the pre-test integration state — pass the value
    /// <see cref="TryGetIntegration"/> returned before a test registered its
    /// own (null = none was registered). Without this, a test that starts from
    /// "no integration" leaves its throwing integration registered forever and
    /// every later selector decision in the process sees "core available"
    /// (2026-11-24: that leaked a witness integration into
    /// ImpellerBackendSelectorTests and flipped its degrade-to-Skia verdict).</summary>
    public static void RestoreIntegration(ImpellerRenderIntegration? integration)
    {
        lock (Gate) { _integration = integration; }
        Note("integration", integration is null ? "cleared (restore)" : "restored");
    }

    /// <summary>The registered render core, or null when the core module has
    /// not been wired yet.</summary>
    public static ImpellerRenderIntegration? TryGetIntegration()
    {
        lock (Gate) { return _integration; }
    }

    /// <summary>One-line human summary: "Skia", "Impeller",
    /// "Impeller (pending activation)", "Impeller (selected; window failed: …)"
    /// or "Skia (Impeller fallback: …)". This is what the status bar shows.
    /// The "selected but window failed" state (P0-3) is the honest middle
    /// ground between "Impeller is running" (false) and a silent blank window.
    /// </summary>
    public static string Describe()
    {
        lock (Gate)
        {
            return Selected switch
            {
                ImpellerRenderBackend.Impeller => Activated
                    ? string.IsNullOrEmpty(WindowFailureReason)
                        ? "Impeller"
                        : $"Impeller (selected but window failed: {WindowFailureReason})"
                    : "Impeller (pending activation)",
                ImpellerRenderBackend.Skia => string.IsNullOrEmpty(FallbackReason)
                    ? "Skia"
                    : $"Skia (Impeller fallback: {FallbackReason})",
                _ => "undecided",
            };
        }
    }

    /// <summary>Appends one probe step to <see cref="ProbeLog"/> with its
    /// elapsed-ms delta, collapsing exact repeats. Never throws — diagnostics
    /// must not break the thing being diagnosed.</summary>
    internal static void Note(string step, string result)
    {
        var text = $"{step}: {result}";
        lock (Gate)
        {
            var tick = Clock.ElapsedMilliseconds;
            var delta = tick - _lastTickMs;
            _lastTickMs = tick;

            // Exact duplicates (the every-frame render-target retry loop) are
            // collapsed in place instead of growing the log unbounded.
            if (DuplicateIndex.TryGetValue(text, out var dup) && dup.Index < ProbeLogImpl.Count)
            {
                DuplicateIndex[text] = (dup.Index, dup.Count + 1);
                ProbeLogImpl[dup.Index] = $"{text} [×{dup.Count + 1}]";
                return;
            }

            ProbeLogImpl.Add($"{text} (+{delta}ms)");
            DuplicateIndex[text] = (ProbeLogImpl.Count - 1, 1);
            if (ProbeLogImpl.Count > MaxEntries)
            {
                ProbeLogImpl.RemoveAt(0); // keep recent history; oldest goes first
                DuplicateIndex.Clear();   // stored indices just shifted — restart dedup
            }
        }
    }

    /// <summary>Records the selector's decision.</summary>
    internal static void RecordDecision(ImpellerRenderBackend selected, string? requested, string? fallbackReason,
        ImpellerBackendKind presentationKind = ImpellerBackendKind.Gl)
    {
        lock (Gate)
        {
            Selected = selected;
            Requested = requested;
            FallbackReason = fallbackReason;
            SelectedPresentationKind = selected == ImpellerRenderBackend.Impeller ? presentationKind : ImpellerBackendKind.Gl;
            DecidedAtUtc = DateTimeOffset.UtcNow;
            Activated = false;
            WindowFailureReason = null; // a new decision resets the window-failure state
        }
    }

    /// <summary>
    /// Records the FIRST window-presentation failure after activation (P0-3).
    /// One-time by design: the compositor retries render-target creation every
    /// frame on a broken machine, and an unbounded/per-frame state churn would
    /// make the status bar flicker. Later successes do <b>not</b> clear it —
    /// the honest claim is "this process failed to present at least once",
    /// not "the last frame worked"; a genuinely recovered window is still
    /// described by the probe log timeline.
    /// </summary>
    internal static void RecordWindowFailure(string reason)
    {
        lock (Gate)
        {
            WindowFailureReason ??= reason;
        }
    }

    /// <summary>Test/reset seam for the window-failure state.</summary>
    internal static void ClearWindowFailureForTests()
    {
        lock (Gate) { WindowFailureReason = null; }
    }

    /// <summary>Marks the Impeller subsystem as actually activated (called
    /// from the rendering-subsystem initializer).</summary>
    internal static void MarkActivated(string renderInterfaceTypeName)
    {
        lock (Gate)
        {
            Activated = true;
            ProbeLogImpl.Add($"activated: {renderInterfaceTypeName}");
        }
    }
}
