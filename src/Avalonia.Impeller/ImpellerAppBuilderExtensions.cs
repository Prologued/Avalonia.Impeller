using Avalonia;
using Avalonia.Platform;
using System.Diagnostics.CodeAnalysis;

namespace Avalonia.Impeller;

/// <summary>AppBuilder wiring for the Impeller rendering backend.
///
/// Upstream note (2026-11-21 alignment pass): the official
/// NImpeller repository (https://github.com/AvaloniaUI/Avalonia.NImpeller) ships
/// bindings only — there is no upstream AppBuilder surface to collide with,
/// so these method names follow the Avalonia backend convention
/// (<c>UseSkia</c> → <c>UseImpeller</c>) and are ours to keep stable for the
/// community.
///
/// Registration model (mirrors how Avalonia.Skia's own <c>UseSkia</c> works
/// in 12.1.1 — verified against the shipped IL, see README): an AppBuilder
/// carries ONE deferred rendering-subsystem initializer;
/// <c>AppBuilder.UseRenderingSubsystem(init, name)</c> overwrites it, and
/// <c>UsePlatformDetect()</c> had already installed Skia's. So the useful
/// call order is:
/// <code>
///     AppBuilder.Configure&lt;App&gt;()
///         .UsePlatformDetect()          // installs Skia by default
///         .UseSkiaOrImpeller(selector.Decide())  // impeller REPLACES it only when selected
/// </code>
/// Calling <see cref="UseImpeller"/> without a registered render core throws
/// with a pointed message at startup (library misuse must be loud); the
/// selector is what keeps the app safe — it never selects Impeller while the
/// core is missing. Hosts that must survive even a throwing render core can
/// additionally arm the runtime fallback with
/// <see cref="UseImpellerRuntimeFallback"/> (see there for the trade-off).
/// </summary>
public static class ImpellerAppBuilderExtensions
{
    /// <summary>Registers the Impeller rendering subsystem and applies the
    /// platform presentation prerequisites (P0-2 + 2026-11-18 Linux run). The
    /// initializer binds the registered <see cref="ImpellerRenderIntegration"/>'s
    /// <see cref="IPlatformRenderInterface"/> (and optional
    /// <see cref="IFontManagerImpl"/>) into the current
    /// <see cref="AvaloniaLocator"/>. Must be called AFTER
    /// <c>UsePlatformDetect()</c> — otherwise the Skia registration installed
    /// there would overwrite this one.
    /// <para>
    /// Windows: overrides <c>Win32PlatformOptions.CompositionMode</c> to
    /// <c>LowLatencyDxgiSwapChain → RedirectionSurface</c> via
    /// <see cref="ImpellerWin32Composition"/> — the default WinUI composition
    /// window exposes no <c>IGlPlatformSurface</c> for Impeller to wrap.
    /// Linux/X11: sets <c>X11PlatformOptions.RenderingMode=[Egl,Glx]</c> via
    /// <see cref="ImpellerX11GlRendering"/> — X11 initializes its own
    /// display-connected <c>EglPlatformGraphics</c> only in a GL rendering
    /// mode, and Impeller replaced the initializer that used to do it.
    /// All failures degrade silently into diagnostics (see
    /// <see cref="ImpellerBackendDiagnostics"/>), so no user-side reflection
    /// code is needed on either platform.</para></summary>
    public static AppBuilder UseImpeller(this AppBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        // 呈现种类门控（2026-11-19 Vulkan 车道）：Win32 组合覆盖与 X11 GL
        // 渲染模式覆盖是 **GL wrapped-FBO 路径的前提**——Vulkan swapchain
        // 自己持有窗口的呈现权，DXGI 组合交换链会跟它争抢同一个 HWND，X11
        // 的 EGL 初始化对 Vulkan 没有作用。选择器选中 Vulkan 时两条都跳过
        // （把两个 hack 的副作用省掉）；未选（Gl/默认/未跑选择器）保持原行为。
        if (ImpellerBackendDiagnostics.SelectedPresentationKind == ImpellerBackendKind.Vulkan)
        {
            ImpellerBackendDiagnostics.Note("presentation",
                "vulkan selected → Win32 composition & X11 rendering-mode GL prerequisites skipped");
        }
        else
        {
            builder = ImpellerWin32Composition.Apply(builder);
            // Linux 同族（2026-11-18 WSL2 真机验证）：必须在**构建期**改
            // X11PlatformOptions（windowing init 执行时读取），所以挂在
            // UseImpeller 的调用点而不是 rendering initializer 里。
            builder = ImpellerX11GlRendering.Apply(builder);
        }
        return builder.UseRenderingSubsystem(ImpellerPlatformBackend.Initialize, "Impeller");
    }

    /// <summary>Applies an already-made selector decision: installs the
    /// Impeller subsystem when <paramref name="selected"/> is
    /// <see cref="ImpellerRenderBackend.Impeller"/>, otherwise returns the
    /// builder untouched (Skia stays installed by <c>UsePlatformDetect()</c> —
    /// byte-for-byte the stock pipeline; we never re-register Skia here, so
    /// the default path has zero behavioral delta).
    /// The decision is passed in (not re-probed) so the deep GL probe runs
    /// exactly once per process.</summary>
    public static AppBuilder UseSkiaOrImpeller(this AppBuilder builder, ImpellerRenderBackend selected)
        => selected == ImpellerRenderBackend.Impeller ? builder.UseImpeller() : builder;

    /// <summary>Arms the LAST-resort runtime fallback (lane L12,
    /// 2026-11-23): if the Impeller render-core factory throws while
    /// <c>AppBuilder.Setup</c> runs the subsystem initializer — the one
    /// failure window the selection-time probe ladder cannot cover, because
    /// the machine can change between the probe and the first real context —
    /// <see cref="ImpellerPlatformBackend"/> restores Avalonia.Skia's
    /// rendering subsystem <b>in the same process</b> instead of letting the
    /// exception kill startup.
    /// <para>
    /// Trade-off, deliberately: <see cref="UseImpeller"/> without this call
    /// keeps the loud contract (a throwing core propagates — library misuse
    /// should be heard), matching "the selector is what keeps real apps
    /// safe". Hosts that must never die (an editor with unsaved documents)
    /// opt in here; the decision is recorded through the normal
    /// <see cref="ImpellerBackendDiagnostics"/> surface, so
    /// <c>Describe()</c> says <c>Skia (Impeller fallback: …)</c> and the
    /// probe log carries <c>runtime-fallback:</c> lines.</para>
    /// <para>
    /// Restoration resolves <c>Avalonia.Skia.SkiaPlatform.Initialize</c> by
    /// reflection (this package must not reference Avalonia.Skia — it is the
    /// alternative to it). Resolution is attempted <b>now</b>, at composition
    /// time, so its outcome is a startup diagnostic rather than a
    /// mid-crash surprise; when Avalonia.Skia is not deployed at all (a
    /// community consumer that ships only Impeller), arming honestly reports
    /// "unavailable" and a later factory failure dies loud exactly as
    /// without this call. Returns the builder unchanged.</para></summary>
    public static AppBuilder UseImpellerRuntimeFallback(this AppBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ImpellerPlatformBackend.RuntimeFallbackArmed = true;
        SkiaRestore.Prime();
        ImpellerBackendDiagnostics.Note("runtime-fallback",
            SkiaRestore.IsPrimed
                ? "armed (a render-core failure during startup will restore Avalonia.Skia in-process)"
                : $"armed, but Skia restore is unavailable — {SkiaRestore.State}");
        return builder;
    }
}

/// <summary>The rendering-subsystem initializer invoked by AppBuilder.Setup
/// on the UI thread. Kept internal: the public surface is the extensions
/// above.</summary>
internal static class ImpellerPlatformBackend
{
    /// <summary>Set by <see cref="ImpellerAppBuilderExtensions.UseImpellerRuntimeFallback"/>.
    /// False keeps the loud contract: a throwing render core propagates out
    /// of <c>AppBuilder.Setup</c> (library misuse should be heard). True
    /// routes a factory failure into <see cref="SkiaRestore"/> instead.</summary>
    public static bool RuntimeFallbackArmed { get; set; }

    public static void Initialize()
    {
        var integration = ImpellerBackendDiagnostics.TryGetIntegration()
            ?? throw new InvalidOperationException(
                "UseImpeller() ran with no ImpellerRenderIntegration registered. " +
                "The Impeller render core must call ImpellerBackendDiagnostics.RegisterIntegration(...) " +
                "before the app builder starts (module initializer or program entry).");

        try
        {
            ActivateCore(integration);
        }
        catch (Exception ex) when (RuntimeFallbackArmed)
        {
            // Lane L12 (2026-11-23): the machine can change between the
            // selection-time deep probe and the first real context — this is
            // the one failure window the probe ladder cannot close. Record
            // the downgrade through the normal diagnostics surface (Describe()
            // becomes "Skia (Impeller fallback: …)"), restore Skia in-process,
            // and only rethrow when restoration is impossible (die loud
            // rather than half-initialized).
            var reason = $"Impeller render-core initialization failed: {ex.GetType().Name}: {ex.Message}";
            ImpellerBackendDiagnostics.RecordDecision(ImpellerRenderBackend.Skia,
                ImpellerBackendDiagnostics.Requested, reason);
            ImpellerBackendDiagnostics.Note("runtime-fallback", reason);
            if (SkiaRestore.TryRestore())
                return;
            throw;
        }
    }

    private static void ActivateCore(ImpellerRenderIntegration integration)
    {
        var renderInterface = integration.RenderInterfaceFactory();
        AvaloniaLocator.CurrentMutable
            .Bind<IPlatformRenderInterface>()
            .ToConstant(renderInterface);

        // Text platform services (IFontManagerImpl + ITextShaperImpl). Skia's
        // implementations never exist in impeller mode (Skia's initializer was
        // replaced), so without these the FIRST text layout crashes — the
        // typography module (Lane I3) provides exactly this installer and
        // documents that the impeller subsystem initializer should call it
        // (idempotent).
        ImpellerTextServices.Install();

        if (integration.FontManagerFactory is { } fonts)
        {
            // Explicit composition overrides the installer's default font
            // manager (later Bind wins).
            AvaloniaLocator.CurrentMutable
                .Bind<IFontManagerImpl>()
                .ToConstant(fonts());
        }

        ImpellerBackendDiagnostics.MarkActivated(renderInterface.GetType().Name);
    }
}

/// <summary>Best-effort in-process restore of Avalonia.Skia's rendering
/// subsystem for the armed runtime fallback (lane L12, 2026-11-23).
/// <c>UseImpeller</c> replaced the deferred subsystem initializer, so by the
/// time the render-core factory throws, nobody else will install a render
/// interface — without this helper the process dies. This package must not
/// reference Avalonia.Skia (it is the alternative to it), so the initializer
/// is resolved by name; every failure degrades into an honest
/// <c>runtime-fallback:</c> diagnostic and the original exception propagates.
/// <para>
/// Trimming/AOT note: name-based reflection over Avalonia.Skia can fail under
/// aggressive trimming — that is the documented degradation, not a bug: the
/// helper reports "unavailable" at PRIME time (process composition, before
/// anything can throw), so a host that armed the fallback knows immediately
/// whether the safety net exists.</para></summary>
internal static class SkiaRestore
{
    private static Action? _restore;

    /// <summary>Human-readable state of the last Prime attempt ("primed",
    /// "not-primed", or the failure reason) — surfaced through the
    /// <c>runtime-fallback:</c> diagnostics.</summary>
    public static string State { get; private set; } = "not-primed";

    public static bool IsPrimed => _restore is not null;

    /// <summary>Resolve <c>Avalonia.Skia.SkiaPlatform.Initialize()</c> now
    /// (composition time) rather than mid-crash. Never throws.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Name-based resolution by design: this library cannot reference Avalonia.Skia at compile time (see the class doc). Under trimming the type or method may be missing; that lands in State and the fallback honestly reports unavailable.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Same name-based resolution: the target type is discovered at runtime by assembly name, so its members cannot be statically rooted. Missing members land in State as an honest unavailable fallback.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Same name-based resolution: Initialize() is selected from runtime-discovered type metadata. A missing overload lands in State as an honest unavailable fallback.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Same name-based resolution: GetMethods/FirstOrDefault run over a runtime-discovered type. A missing member lands in State as an honest unavailable fallback.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Same name-based resolution: CreateDelegate<Action> on the runtime-discovered method may not be AOT-precompiled; failure is caught and reported in State instead of crashing.")]
    public static void Prime()
    {
        if (_restore is not null)
            return;
        try
        {
            // IL2026/IL2070/IL3050: name-based resolution by design — this
            // library cannot reference Avalonia.Skia at compile time (see the
            // class doc). Under trimming the type/method may be missing; that
            // lands in State and the fallback honestly reports unavailable.
            var asm = System.Runtime.Loader.AssemblyLoadContext.Default
                .LoadFromAssemblyName(new System.Reflection.AssemblyName("Avalonia.Skia"));
            var type = asm.GetType("Avalonia.Skia.SkiaPlatform");
            // 12.1.1 ships TWO overloads — Initialize() and
            // Initialize(SkiaOptions) — so GetMethod(name, flags) would throw
            // AmbiguousMatchException. Select the parameterless one explicitly
            // (verified against the shipped IL with a reflection probe).
            var method = type?.GetMethods(
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "Initialize"
                                     && m.GetParameters().Length == 0
                                     && m.ReturnType == typeof(void));
            if (type is null || method is null)
            {
                State = "Avalonia.Skia's parameterless SkiaPlatform.Initialize() not found by reflection " +
                        "(not deployed, trimmed, or renamed)";
                ImpellerBackendDiagnostics.Note("runtime-fallback", $"skia restore unavailable — {State}");
                return;
            }
            _restore = method.CreateDelegate<Action>();
            State = "primed";
        }
        catch (Exception ex)
        {
            State = $"{ex.GetType().Name}: {ex.Message}";
            ImpellerBackendDiagnostics.Note("runtime-fallback", $"skia restore unavailable — {State}");
        }
    }

    /// <summary>Invokes the resolved Skia initializer. Returns false (with a
    /// diagnostic) when it was never resolvable or itself threw — the caller
    /// then rethrows the original render-core exception.</summary>
    public static bool TryRestore()
    {
        if (_restore is null)
            Prime();
        if (_restore is null)
        {
            ImpellerBackendDiagnostics.Note("runtime-fallback",
                $"cannot restore Skia — {State}; rethrowing the original failure");
            return false;
        }
        try
        {
            _restore();
            ImpellerBackendDiagnostics.Note("runtime-fallback",
                "Avalonia.Skia rendering subsystem restored in-process; continuing startup on Skia");
            return true;
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("runtime-fallback",
                $"skia restore itself threw {ex.GetType().Name}: {ex.Message}; rethrowing the original failure");
            return false;
        }
    }
}
