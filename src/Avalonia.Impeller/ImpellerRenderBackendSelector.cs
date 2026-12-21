using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Impeller.Platform;
using NImpeller;

namespace Avalonia.Impeller;

/// <summary>Chooses between the stock Skia backend and the Impeller backend.
///
/// Reads <c>AVALONIA_IMPELLER_RENDERER</c> (the community alias, FIRST when
/// non-empty) falling through to <c>DASHSTUDIO_RENDERER</c> (the fully
/// supported legacy name):
/// <list type="bullet">
/// <item><c>skia</c> or unset (the default) — Skia, no probing, zero change
/// compared to a build without this package;</item>
/// <item><c>impeller</c> — run a capability-probe ladder first; any failure
/// falls back to Skia with the reason recorded in
/// <see cref="ImpellerBackendDiagnostics.FallbackReason"/>;</item>
/// <item>anything else — treated as Skia with an "unknown value" reason that
/// names the variable the request actually arrived through (fail loud in
/// diagnostics, fail safe in behavior).</item>
/// </list>
///
/// The probe ladder (each step lands in <see cref="ImpellerBackendDiagnostics.ProbeLog"/>
/// with an elapsed-ms delta; the per-platform DEFAULT order is the
/// <see cref="ImpellerPlatformMatrix.DefaultLadder"/> table — "one card per
/// platform" (I27, 2026-12-15): Windows GL first, every other presenting
/// platform Vulkan first; the measured rationale lives with the table):
/// 1. native <c>impeller</c> library loads;
/// 2. render core registered (<see cref="ImpellerBackendDiagnostics.RegisterIntegration"/>);
/// 3. VULKAN first on the Vulkan matrix (Windows HWND / Linux X11-XWayland XID /
///    Android ANativeWindow / macOS NSView→CAMetalLayer over MoltenVK — lane B,
///    probe-gated): a recent cached vk PASS skips it, the
///    <see cref="DeepProbeVulkan"/> body runs a real Impeller Vulkan context +
///    a real throwaway window + surface + swapchain + one display list +
///    present. A pass selects <see cref="ImpellerBackendKind.Vulkan"/>; a
///    failure is NOT terminal — the GL ladder decides next.
/// 4. GL ladder (the 2026-11-18 path): platform gate (GL matrix) → deep probe
///    (real EGL context → Impeller GL context → FBO wrap → draw+present) —
///    skip with <c>DASHSTUDIO_RENDERER_PROBE=fast</c>, force with <c>=deep</c>
///    (forces BOTH probes), force vk-only with <c>=vkdeep</c>. A pass selects
///    <see cref="ImpellerBackendKind.Gl"/>; a failure falls back to Skia.
///
/// Probe passes are cached per kind (single file, most recent pass; legacy
/// GL-only files parse as "gl") with a 7-day TTL keyed by native-library
/// version + RID — creating and tearing down a full Impeller context costs
/// whole seconds of first-frame time. Only passes are cached; probe failures
/// invalidate their own kind only, and any window-surface creation failure
/// later deletes the cache so the NEXT startup re-probes and honestly falls
/// back to Skia.
///
/// The decision must be made ONCE and on the thread that will own the GL
/// context (the UI thread): Impeller's GLES context has thread affinity per
/// the C SDK header, and the GL deep probe exercises exactly that (the
/// Vulkan context has no such restriction but follows the same thread).</summary>
public sealed class ImpellerRenderBackendSelector
{
    /// <summary>Environment variable that requests the Impeller backend.
    /// Absence means Skia — the platform default must never flip implicitly.
    /// </summary>
    public const string EnvironmentVariable = "DASHSTUDIO_RENDERER";

    /// <summary>Community alias for <see cref="EnvironmentVariable"/>
    /// (lane C, 2026-11-20): read FIRST when set to a non-empty value; the
    /// <c>DASHSTUDIO_</c> name remains fully supported (backward compatible).
    /// An empty or absent alias falls through to the legacy variable.
    /// </summary>
    public const string AliasEnvironmentVariable = "AVALONIA_IMPELLER_RENDERER";

    /// <summary>Probe-mode override: <c>fast</c> skips the deep GL probe
    /// entirely (escape hatch for machines where an early headless EGL context
    /// is undesirable); <c>deep</c> forces the full probe ignoring the cached
    /// result; unset (or any other value) means "deep probe unless a fresh
    /// cached PASS exists". Legacy name.</summary>
    public const string ProbeModeVariable = "DASHSTUDIO_RENDERER_PROBE";

    /// <summary>Community alias for <see cref="ProbeModeVariable"/>
    /// (2026-11-21 upstream-alignment lane): same values (<c>fast</c> /
    /// <c>deep</c> / <c>vkdeep</c> / <c>glonly</c>), read FIRST when set to a
    /// non-empty value. Community consumers should not have to set a
    /// <c>DASHSTUDIO_*</c> variable to steer a probe.</summary>
    public const string AliasProbeModeVariable = "AVALONIA_IMPELLER_PROBE";

    /// <summary>Windows Vulkan opt-in (legacy name): the Windows ladder is
    /// GL-first because of the upstream idle CPU spin in the prebuilt
    /// <c>fence_waiter_vk.cc</c> (NImpeller issue #7); set to <c>1</c> to let
    /// the Vulkan ladder run on Windows anyway.</summary>
    public const string VulkanOptInVariable = "DASHSTUDIO_IMPELLER_VULKAN";

    /// <summary>Community alias for <see cref="VulkanOptInVariable"/>
    /// (2026-11-21 upstream-alignment lane): same value <c>1</c>, read FIRST
    /// when set to a non-empty value.</summary>
    public const string AliasVulkanOptInVariable = "AVALONIA_IMPELLER_VULKAN";

    private static IntPtr _nativeLibrary;

    /// <summary>Runs the decision and records it in
    /// <see cref="ImpellerBackendDiagnostics"/>. Returns the selected backend.
    /// </summary>
    public ImpellerRenderBackend Decide()
    {
        // Alias first (AVALONIA_IMPELLER_RENDERER, lane C 2026-11-20): a
        // non-empty alias wins; otherwise fall through to the legacy name.
        // 2026-11-21 upstream-alignment lane: the SOURCE variable is tracked so
        // diagnostics never blame a variable the user did not set — the
        // unknown-value fallback used to hardcode the legacy name even when
        // the request arrived through the community alias.
        var (requestedRaw, requestSource) = ReadWithAlias(AliasEnvironmentVariable, EnvironmentVariable);
        var requested = requestedRaw;
        if (string.IsNullOrEmpty(requested))
        {
            requested = null; // normalize "unset" — IsNullOrEmpty keeps "" honest too
            ImpellerBackendDiagnostics.Note("request", "unset → default skia");
            DecideInternal(ImpellerRenderBackend.Skia, requested, null);
            return ImpellerRenderBackend.Skia;
        }

        requested = requested.Trim().ToLowerInvariant();
        if (requested is not ("impeller" or "skia"))
        {
            ImpellerBackendDiagnostics.Note("request", $"unknown value '{requested}' → skia");
            DecideInternal(ImpellerRenderBackend.Skia, requested,
                $"unknown {requestSource} value '{requested}'");
            return ImpellerRenderBackend.Skia;
        }

        if (requested == "skia")
        {
            ImpellerBackendDiagnostics.Note("request", "skia (explicit)");
            DecideInternal(ImpellerRenderBackend.Skia, requested, null);
            return ImpellerRenderBackend.Skia;
        }

        // A valid impeller request: name the source variable up front — an
        // upstream bug report (NImpeller#7-style) must be able to say which
        // switch the user actually set, not guess between alias and legacy.
        ImpellerBackendDiagnostics.Note("request", $"impeller (via {requestSource})");

        // impeller requested (via the alias or the legacy name) — probe
        // ladder, first failure wins.
        if (!ProbeNativeLibrary(out var nativeReason))
        {
            DecideInternal(ImpellerRenderBackend.Skia, requested, nativeReason);
            return ImpellerRenderBackend.Skia;
        }

        if (ImpellerBackendDiagnostics.TryGetIntegration() is null)
        {
            var reason = "Impeller render core not registered (ImpellerBackendDiagnostics.RegisterIntegration)";
            ImpellerBackendDiagnostics.Note("integration", "missing → fallback");
            DecideInternal(ImpellerRenderBackend.Skia, requested, reason);
            return ImpellerRenderBackend.Skia;
        }

        // R3 性能-4（2026-12-01 perf-infra-lite）：黑名单驱动根本不进深探测。
        // 已知问题驱动上深探测"通过"只是把崩溃推迟到第一个真实窗口——探测
        // 的最小上下文常常绕开了生产呈现才会踩中的病态路径。命中即回退
        // Skia（可用路径换掉赌崩溃）；有读取器的平台上连 GPU 身份都读不到时
        // 同样回退（拿不到身份就无法排除黑名单）。无读取器的平台（macOS/
        // Android/Browser）跳过——平台矩阵与首窗诚实回退已经在把门，一刀切
        // 回退会把受支持通道整条关掉。该检查在探测缓存之前：驱动升级进黑
        // 名单版本时，昨天的 cached PASS 拦不住今天崩。native 库加载在它之前
        // 已跑完（加载无副作用），这里拦下的是所有真上下文创建。
        if (ImpellerGpuBlacklist.IsBlocked(out var gpuReason))
        {
            DecideInternal(ImpellerRenderBackend.Skia, requested, gpuReason);
            return ImpellerRenderBackend.Skia;
        }

        // Alias-aware read (2026-11-21): AVALONIA_IMPELLER_PROBE (community)
        // wins over DASHSTUDIO_RENDERER_PROBE (legacy) when non-empty — the
        // same discipline as the renderer request itself.
        var (probeModeRaw, _) = ReadWithAlias(AliasProbeModeVariable, ProbeModeVariable);
        var probeMode = probeModeRaw;
        // "vkdeep" forces ONLY the Vulkan probe; "deep" forces both; "fast"
        // skips both; "glonly" skips the Vulkan ladder entirely (escape hatch
        // for machines with a broken Vulkan ICD that still must reach the GL
        // path, and the vehicle for re-verifying the GL fallback on machines
        // where Vulkan would otherwise win).
        var forceVkProbe = string.Equals(probeMode, "vkdeep", StringComparison.OrdinalIgnoreCase)
            || string.Equals(probeMode, "deep", StringComparison.OrdinalIgnoreCase);
        var forceGlProbe = string.Equals(probeMode, "deep", StringComparison.OrdinalIgnoreCase);
        var vkLadderAllowed = !string.Equals(probeMode, "glonly", StringComparison.OrdinalIgnoreCase);

        // Platform facts read ONCE (the test seam feeds them wholesale — the
        // probe decision follows the SAME facts as the matrices, so an
        // overridden Android facts set means "no pre-window probe" even on a
        // desktop test host).
        var platformFacts = ImpellerWindowSurface.FactsOverrideForTests is { } factsFn
            ? factsFn()
            : ImpellerPlatformMatrix.CurrentFacts();

        // ---- Ladder order (2026-11-19 perf batch REVISED it): the Vulkan
        // presentation path burns roughly a full CPU core while the app is
        // IDLE on Windows (measured: 673 ms CPU per second idle vs Skia 15.6 /
        // GLES 9.0; `dotnet-trace` puts the managed call sites at 0.05 %, so
        // the spin is inside NImpeller's prebuilt
        // `renderer/backend/vulkan/fence_waiter_vk.cc` — third-party, not
        // fixable here). GLES and Skia do not show it.
        //
        // So on Windows the default order is GL **first**, and Vulkan needs an
        // explicit opt-in (`DASHSTUDIO_RENDERER_PROBE=vkdeep`) until upstream
        // fixes the fence waiter. On Android the GL ladder does not exist
        // (no IGlPlatformSurface), so Vulkan stays the only path and runs
        // first there regardless.
        //
        // The vk→gl→skia ladder (and its probes/caches) remains intact: it is
        // what `vkdeep` exercises, and other platforms keep Vulkan-first.
        // Since I27 (2026-12-15) the concrete per-platform order lives in
        // ImpellerPlatformMatrix.DefaultLadder ("one card per platform") —
        // this block is the WHY, the table is the WHICH.
        var presentationKind = ImpellerBackendKind.Gl;
        string? vkFailReason = null; // machine-specific vk probe failure, for the GL platform-gate fallback text
        var vulkanPlatform = ImpellerPlatformMatrix.DescribeVulkan(platformFacts);
        // I27（2026-12-15）："哪级在前"不再由 !IsWindows 隐式决定——缺省阶梯
        // 来自矩阵的每平台一张牌（纯函数、可测、与两张平台矩阵同源）。Windows
        // 的缺省牌是 GL（Vulkan 需 opt-in/vkdeep 提级），其余平台 Vulkan 先；
        // 深探失败回退序（第 N 级败 → 第 N+1 级 → 末级败 → Skia）不变。
        var ladder = ImpellerPlatformMatrix.DefaultLadder(platformFacts);
        ImpellerBackendDiagnostics.Note("ladder", ImpellerPlatformMatrix.DescribeLadder(platformFacts));
        var vulkanRungAllowed = ladder.Contains(ImpellerBackendKind.Vulkan)
            || string.Equals(probeMode, "vkdeep", StringComparison.OrdinalIgnoreCase)
            || ReadWithAlias(AliasVulkanOptInVariable, VulkanOptInVariable).Value == "1";
        if (!vulkanRungAllowed && vulkanPlatform.IsSupported)
        {
            // 只有"平台本有 Vulkan 桥、却被缺省表排除"时才有这条 skip 话——
            // Windows（空闲 CPU 回归）与 Android（GLES 是已验证默认；Vulkan 已真机
            // 跑通全场景，但依赖版本 pin 的 NImpeller 1×1 swapchain workaround）是仅有的两例。
            if (platformFacts.IsAndroid)
            {
                ImpellerBackendDiagnostics.Note("probe-vk",
                    "skipped on Android by default — Vulkan presentation is implemented and device-verified " +
                    "(pipeline gate removes the Adreno 830 shader-compile crashes; the NImpeller interop 1×1 " +
                    "swapchain extent is corrected to the live window size, so geometry/glyph/text now render). GLES is " +
                    "the device-verified 2026-12-20 default and remains preferred until NImpeller exposes a " +
                    "surface-size C API; " +
                    $"{AliasVulkanOptInVariable}=1 (or {VulkanOptInVariable}=1) / " +
                    $"{AliasProbeModeVariable}=vkdeep opts in.");
            }
            else
            {
                ImpellerBackendDiagnostics.Note("probe-vk",
                    "skipped on Windows by default — the Vulkan presentation path has an idle CPU " +
                    "regression (NImpeller fence_waiter_vk spin, ~1 core; upstream issue #7). " +
                    $"{AliasVulkanOptInVariable}=1 (or {VulkanOptInVariable}=1) / " +
                    $"{AliasProbeModeVariable}=vkdeep opts in.");
            }
        }
        if (vulkanPlatform.IsSupported && vulkanRungAllowed)
        {
            ImpellerBackendDiagnostics.Note("platform-vk", vulkanPlatform.Describe());
            // A probe needs an offscreen window, which only desktop platforms
            // can conjure; Android's proof is its first real window. macOS
            // (lane B) probes against a bare offscreen NSView + CAMetalLayer —
            // if the probe's premise (MoltenVK loader present AND the Impeller
            // VkInstance enables VK_EXT_metal_surface) fails on this machine,
            // the failure falls through to the GL ladder → Skia, honestly.
            var wantsVkProbe = vulkanPlatform.WindowSystem is ImpellerWindowSystem.Win32
                or ImpellerWindowSystem.X11 or ImpellerWindowSystem.Wayland
                or ImpellerWindowSystem.Cocoa;
            bool vkPass;
            if (!vkLadderAllowed)
            {
                ImpellerBackendDiagnostics.Note("probe-vk",
                    $"skipped ({ProbeModeVariable}=glonly) — the GL ladder decides");
                vkPass = false;
            }
            else if (!wantsVkProbe)
            {
                // Android (and any future probe-less platform): no offscreen
                // window exists before the first window — the gate + the first
                // window's honest NotReady reporting are the contract.
                ImpellerBackendDiagnostics.Note("probe-vk",
                    "not probed on this platform (no offscreen window) — the first window is the proof");
                vkPass = true;
            }
            else if (!forceVkProbe
                && ImpellerProbeCache.TryTakeCachedPass(out var vkCachedKind, out var vkCachedAt)
                && vkCachedKind == "vk")
            {
                ImpellerBackendDiagnostics.Note("probe-vk",
                    $"cached PASS from {vkCachedAt:u} (skip; {ProbeModeVariable}=vkdeep re-runs, window failure invalidates)");
                vkPass = true;
            }
            else if (DeepProbeVulkan(out var vkReason))
            {
                vkPass = true;
            }
            else
            {
                // NOT terminal — the GL ladder is the fallback.
                ImpellerBackendDiagnostics.Note("probe-vk", $"failed — falling through to the GL ladder ({vkReason})");
                vkFailReason = vkReason;
                vkPass = false;
            }
            if (vkPass)
                presentationKind = ImpellerBackendKind.Vulkan;
        }

        if (presentationKind == ImpellerBackendKind.Gl)
        {
            if (!ladder.Contains(ImpellerBackendKind.Gl))
            {
                // 阶梯没有 GL 牌（macOS/Android 只有 Vulkan；Browser/未知是空
                // 阶梯）：vk 牌没立住（macOS = vk 深探失败；Android 理论不可达；
                // 空阶梯 = 压根没有呈现桥）→ 如实回 Skia。文案序保持既有形状：
                // 机器级 vk 失败原因在前，"no GL bridge either" 并列在后；没有
                // vk 原因时（Browser/未知）就是 GL 矩阵那句——与旧 gate 拒绝路
                // 逐字一致。"platform:" 诊断行也保持旧 gate 的形状，排障表里
                // 的 "platform" 步在空阶梯平台上照样有据可查。
                var glGateInfo = ImpellerPlatformMatrix.Describe(platformFacts);
                ImpellerBackendDiagnostics.Note("platform",
                    $"unsupported — {glGateInfo.Title} [{glGateInfo.WindowSystem}]: {glGateInfo.Reason}");
                var noGlRungReason = vkFailReason is not null
                    ? $"{vkFailReason} (platform has no GL bridge either: {glGateInfo.Describe()})"
                    : glGateInfo.Describe();
                DecideInternal(ImpellerRenderBackend.Skia, requested, noGlRungReason);
                return ImpellerRenderBackend.Skia;
            }
            // ANGLE preload (Windows): the Win32 windowing platform loads
            // av_libglesv2.dll by name, and name probing does NOT resolve the
            // runtimes/<rid>/native deps layout at runtime (verified
            // 2026-11-18: both impeller.dll and av_libglesv2.dll fail
            // TryLoad-by-name while loading fine from the explicit path).
            // Without the preload the window silently falls back to software
            // rendering and the GL window path finds no IGlPlatformSurface.
            // Preloading pins the module in the process so later name-based
            // P/Invokes bind to it. Best effort — a missing ANGLE is noted,
            // never fatal (the deep probe will fail honestly instead).
            // 2026-11-19: moved INSIDE the GL branch — the Vulkan path needs
            // no ANGLE, and running the GL gate first would wrongly reject
            // Vulkan-only platforms (Android) before the vk ladder ran.
            PreloadAngle();

            if (!ProbePlatformFor(platformFacts, out var glPlatformReason))
            {
                // Platform-STATIC GL rejection (macOS since lane B; Browser):
                // when a Vulkan deep probe also ran and failed on THIS machine,
                // its reason is the actionable one ("MoltenVK loader not
                // loadable"), while the GL text is a constant the user cannot
                // change — surface both, machine reason first. Last-failure-
                // wins stays for machine-level GL probe failures (Linux with
                // both stacks broken: the GL reason is the freshest evidence).
                var fallback = vkFailReason is not null
                    ? $"{vkFailReason} (platform has no GL bridge either: {glPlatformReason})"
                    : glPlatformReason;
                DecideInternal(ImpellerRenderBackend.Skia, requested, fallback);
                return ImpellerRenderBackend.Skia;
            }
            var glPlatform = ImpellerPlatformMatrix.Describe(platformFacts);

            var wantsGlProbe = glPlatform.WindowSystem is ImpellerWindowSystem.Win32
                or ImpellerWindowSystem.X11;
            if (wantsGlProbe && !string.Equals(probeMode, "fast", StringComparison.OrdinalIgnoreCase))
            {
                if (!forceGlProbe
                    && ImpellerProbeCache.TryTakeCachedPass(out var glCachedKind, out var glCachedAt)
                    && glCachedKind == "gl")
                {
                    ImpellerBackendDiagnostics.Note("probe-gl",
                        $"cached PASS from {glCachedAt:u} (skip deep probe; {ProbeModeVariable}=deep re-runs, window failure invalidates)");
                }
                else if (!DeepProbeOpenGl(out var glReason))
                {
                    DecideInternal(ImpellerRenderBackend.Skia, requested, glReason);
                    return ImpellerRenderBackend.Skia;
                }
            }
            else if (!wantsGlProbe)
            {
                ImpellerBackendDiagnostics.Note("probe-gl", platformFacts.IsAndroid
                    ? "not run on Android (no pre-window offscreen surface) — the first window is the proof"
                    : "not run on this platform (presentation not wired)");
            }
        }

        DecideInternal(ImpellerRenderBackend.Impeller, requested, null, presentationKind);
        return ImpellerRenderBackend.Impeller;
    }

    private static void DecideInternal(ImpellerRenderBackend selected, string? requested, string? fallbackReason,
        ImpellerBackendKind presentationKind = ImpellerBackendKind.Gl)
    {
        ImpellerBackendDiagnostics.RecordDecision(selected, requested, fallbackReason, presentationKind);
        var selectedText = selected == ImpellerRenderBackend.Impeller && presentationKind == ImpellerBackendKind.Vulkan
            ? "Impeller (vulkan)"
            : selected.ToString();
        ImpellerBackendDiagnostics.Note("decision",
            fallbackReason is null ? selectedText : $"{selectedText} ← {fallbackReason}");
    }

    /// <summary>Alias-aware environment read shared by every switch this
    /// selector honors (2026-11-21 upstream-alignment lane): a NON-EMPTY
    /// community alias (<c>AVALONIA_IMPELLER_*</c>) wins over the legacy
    /// <c>DASHSTUDIO_*</c> name; an empty alias counts as unset and falls
    /// through. Returns the value plus the NAME of the variable that supplied
    /// it, so diagnostics attribute a bad value to the variable the user
    /// actually set (never to the one they did not).</summary>
    private static (string? Value, string Source) ReadWithAlias(string alias, string legacy)
    {
        var aliasValue = Environment.GetEnvironmentVariable(alias);
        if (!string.IsNullOrEmpty(aliasValue))
            return (aliasValue, alias);
        return (Environment.GetEnvironmentVariable(legacy), legacy);
    }

    /// <summary>Step 1: can the native impeller library be loaded into this
    /// process? Tries the plain name (deps.json runtimes probing) plus the
    /// well-known runtimes layout next to this assembly. The loaded handle is
    /// kept for process lifetime so NImpeller's P/Invokes resolve to the same
    /// module we probed.</summary>
    public static bool ProbeNativeLibrary(out string reason)
    {
        // By-name first (works when the library is on the loader path or was
        // copied next to the host). Linux/macOS ship a "lib" prefix — probed
        // BEFORE the bare name so a system libimpeller wins over a stray file.
        var bareName = OperatingSystem.IsWindows() ? "impeller" : "libimpeller";
        if (NativeLibrary.TryLoad(bareName, out var h) ||
            NativeLibrary.TryLoad("impeller", out h))
        {
            _nativeLibrary = h;
            ImpellerBackendDiagnostics.Note("native",
                $"loaded by name '{bareName}' (0x{h:X}); nimpeller={ImpellerBackendDiagnostics.NimpellerBindingsVersion}");
            reason = "";
            return true;
        }

        // Fallback: probe the RID folders that ship beside this assembly.
        // NImpeller.Native delivers runtimes/<rid>/native/impeller.dll on
        // Windows but runtimes/<rid>/native/libimpeller.so on Linux and
        // libimpeller.dylib on macOS — the "lib" prefix is a real packaging
        // fact, not a style choice (2026-11-18 Linux run: the bare-name-only
        // probe never loaded on Linux, so the selector always fell back to
        // Skia even though the EGL deep probe passed).
        var assemblyDir = Path.GetDirectoryName(typeof(ImpellerRenderBackendSelector).Assembly.Location)
            ?? AppContext.BaseDirectory;
        var rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => OperatingSystem.IsWindows() ? "win-x64"
                : OperatingSystem.IsMacOS() ? "osx-x64" : "linux-x64",
            Architecture.Arm64 => OperatingSystem.IsWindows() ? "win-arm64"
                : OperatingSystem.IsMacOS() ? "osx-arm64" : "linux-arm64",
            _ => "",
        };
        var tried = new List<string>();
        if (rid.Length > 0)
        {
            var ext = OperatingSystem.IsWindows() ? ".dll"
                : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
            var prefix = OperatingSystem.IsWindows() ? "" : "lib";
            foreach (var name in new[] { prefix + "impeller" + ext, "impeller" + ext })
            {
                var candidate = Path.Combine(assemblyDir, "runtimes", rid, "native", name);
                tried.Add(candidate);
                if (NativeLibrary.TryLoad(candidate, out h))
                {
                    _nativeLibrary = h;
                    ImpellerBackendDiagnostics.Note("native",
                        $"loaded from runtimes folder ({rid}) as '{name}'; nimpeller={ImpellerBackendDiagnostics.NimpellerBindingsVersion}");
                    reason = "";
                    return true;
                }
            }
        }

        reason = tried.Count == 0
            ? "native impeller library failed to load (no RID mapping for this architecture)"
            : "native impeller library failed to load; tried: " + string.Join(" | ", tried);
        ImpellerBackendDiagnostics.Note("native", "FAILED to load — tried: " +
            (tried.Count == 0 ? "(no candidates)" : string.Join(", ", tried)));
        return false;
    }

    private static IntPtr _angleLibrary;

    /// <summary>Windows: pin av_libglesv2.dll into the process (name probe
    /// first, explicit runtimes path as fallback) so Avalonia.Win32's own
    /// by-name ANGLE loads succeed and the window exposes a GL platform
    /// surface. See the call site for why this is needed.</summary>
    public static void PreloadAngle()
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (NativeLibrary.TryLoad("av_libglesv2", out var byName))
        {
            _angleLibrary = byName;
            ImpellerBackendDiagnostics.Note("angle", "preloaded by name");
            return;
        }
        var assemblyDir = Path.GetDirectoryName(typeof(ImpellerRenderBackendSelector).Assembly.Location)
            ?? AppContext.BaseDirectory;
        var rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        var candidate = Path.Combine(assemblyDir, "runtimes", rid, "native", "av_libglesv2.dll");
        if (NativeLibrary.TryLoad(candidate, out var byPath))
        {
            _angleLibrary = byPath;
            ImpellerBackendDiagnostics.Note("angle", $"preloaded from runtimes folder ({rid})");
        }
        else
        {
            ImpellerBackendDiagnostics.Note("angle", "not found — GL window path will report no IGlPlatformSurface");
        }
    }

    /// <summary>Step 2 (GL ladder): is the current platform one this package
    /// knows how to present on via the wrapped-FBO GL path? The answer comes
    /// from the ONE platform matrix (<see cref="ImpellerPlatformMatrix"/>) —
    /// Windows and Linux/X11 wrap the window's GL framebuffer (ANGLE / EGL /
    /// GLX — the same code path); native-Wayland windows expose no GL platform
    /// surface and fail honestly at window creation; macOS, Android and the
    /// browser are unsupported with a spelled-out reason (never a stub
    /// surface).
    ///
    /// <paramref name="reason"/> is EMPTY on success and the matrix's
    /// <see cref="ImpellerPlatformInfo.Describe"/> line (platform name +
    /// reason) on failure — an empty fallback reason was the R2 bug this
    /// contract exists to prevent.</summary>
    public static bool ProbePlatform(out string reason)
        => ProbePlatformFor(ImpellerPlatformMatrix.CurrentFacts(), out reason);

    /// <summary>Facts-parameter twin of <see cref="ProbePlatform"/>: the
    /// selector feeds the SAME facts it gave the Vulkan matrix, so a test
    /// override steers both matrices together.</summary>
    private static bool ProbePlatformFor(in ImpellerPlatformFacts facts, out string reason)
    {
        var info = ImpellerPlatformMatrix.Describe(in facts);
        if (info.IsSupported)
        {
            ImpellerBackendDiagnostics.Note("platform", info.Describe());
            reason = "";
            return true;
        }

        // Unsupported: say which platform, why, and which window system we saw
        // (X11 vs Wayland matters for anyone reading a Linux failure).
        ImpellerBackendDiagnostics.Note("platform",
            $"unsupported — {info.Title} [{info.WindowSystem}]: {info.Reason}");
        reason = info.Describe();
        return false;
    }

    /// <summary>Step 4 (Windows and Linux): full honest GL exercise on the
    /// calling thread — an EGL context (ANGLE on Windows, system EGL on
    /// Linux), an Impeller GLES context, an FBO-0 wrap, one clear-paint
    /// display list, present, dispose. If this passes, the exact same calls
    /// will work when the first window wraps its framebuffer. Everything is
    /// created AND disposed here (Impeller GLES contexts must be collected on
    /// their creation thread). A pass is recorded in
    /// <see cref="ImpellerProbeCache"/> so subsequent startups can skip this
    /// (whole seconds of first-frame time).</summary>
    public static bool DeepProbeOpenGl(out string reason)
    {
        reason = "";
        LastProbeFailure = null;
        try
        {
            var passed = DeepProbeRunnerOverride is { } run ? run() : ImpellerGlProbe.Run();
            if (!passed)
            {
                // Kind-aware (2026-11-19): a GL failure must not erase a
                // still-valid Vulkan pass — the next startup legitimately
                // skips the vk probe and goes straight to Vulkan.
                ImpellerProbeCache.InvalidateForEnvironmentChange("gl");
                reason = LastProbeFailure ?? "GL deep probe failed (see ImpellerBackendDiagnostics.ProbeLog)";
                return false;
            }
            ImpellerProbeCache.RecordPass();
            return true;
        }
        catch (Exception ex)
        {
            reason = $"GL probe threw: {ex.Message}";
            ImpellerBackendDiagnostics.Note("probe-gl", $"threw {ex.GetType().Name}: {ex.Message}");
            ImpellerProbeCache.InvalidateForEnvironmentChange("gl");
            return false;
        }
    }

    /// <summary>The probe's own one-line failure text (every failing path in
    /// <see cref="ImpellerGlProbe.Run"/> and <see cref="ImpellerVulkanProbe.Run"/>
    /// sets it right before returning false) — this is what becomes the
    /// selector's FallbackReason. Before the R2 lane this channel did not
    /// exist and a deep-probe failure produced an EMPTY fallback reason, i.e.
    /// "Skia (Impeller fallback: )".</summary>
    internal static void SetLastProbeFailure(string reason) => LastProbeFailure = reason;

    /// <summary>Test seam for the deep GL probe body (a real probe needs a
    /// real EGL stack — CI pins the fallback ladder with a fake runner
    /// instead). Return value mimics <c>ImpellerGlProbe.Run</c>; a fake that
    /// fails should call <see cref="SetLastProbeFailure"/> first.</summary>
    internal static Func<bool>? DeepProbeRunnerOverride;

    /// <summary>Test seam for the deep Vulkan probe body (same rationale as
    /// <see cref="DeepProbeRunnerOverride"/> — CI has no Vulkan ICD).</summary>
    internal static Func<bool>? DeepProbeVulkanRunnerOverride;

    private static string? LastProbeFailure;

    /// <summary>Full honest Vulkan exercise on the calling thread: a real
    /// Impeller Vulkan context (its own VkInstance/device), physical-device
    /// enumeration, a VkSurfaceKHR built from a REAL throwaway window (hidden
    /// 1×1 HWND on Windows; a 1×1 X window on our own Xlib connection on
    /// Linux — the swapchain needs a window, and honest means a real one),
    /// swapchain, acquire, one display list, present, then everything disposed
    /// in reverse. A pass is cached per kind so subsequent startups skip it.
    /// Unlike the GL probe a failure is NOT terminal: the selector falls
    /// through to the GL ladder.</summary>
    public static bool DeepProbeVulkan(out string reason)
    {
        reason = "";
        LastProbeFailure = null;
        try
        {
            var passed = DeepProbeVulkanRunnerOverride is { } run ? run() : ImpellerVulkanProbe.Run();
            if (!passed)
            {
                // Kind-aware invalidation (2026-11-19): a Vulkan failure must
                // not erase a still-valid GL pass — the GL ladder is exactly
                // what the fallback needs next.
                ImpellerProbeCache.InvalidateForEnvironmentChange("vk");
                reason = LastProbeFailure ?? "Vulkan deep probe failed (see ImpellerBackendDiagnostics.ProbeLog)";
                return false;
            }
            ImpellerProbeCache.RecordPass("vk");
            return true;
        }
        catch (Exception ex)
        {
            reason = $"Vulkan probe threw: {ex.Message}";
            ImpellerBackendDiagnostics.Note("probe-vk", $"threw {ex.GetType().Name}: {ex.Message}");
            ImpellerProbeCache.InvalidateForEnvironmentChange("vk");
            return false;
        }
    }
}

/// <summary>Persisted record of a successful deep probe (GL or Vulkan), kept
/// in the user's local-application-data folder. Rationale: the deep probes
/// create a real context (EGL display + pipeline precompile for GL — whole
/// seconds; Vulkan loader + context + swapchain), draw, present, and tear it
/// all down. On a machine that passed yesterday, re-running on every startup
/// is pure first-frame latency (measured first frames: 4.3–7.1 s before this
/// cache).
///
/// Honesty rules (the failure-fallback contract must survive):
/// <list type="bullet">
/// <item>only PASSes are cached — a failed probe never poisons a later run;</item>
/// <item>the key includes the NImpeller native version, OS and architecture —
/// a library/driver layout change re-probes;</item>
/// <item>entries expire after <see cref="Ttl"/> (7 days);</item>
/// <item>when a WINDOW surface later fails to create (the machine changed
/// under the cache), <see cref="InvalidateForEnvironmentChange"/> deletes the
/// entry so the next startup re-probes and falls back to Skia with a real
/// reason instead of trusting a stale pass (one file holds the latest pass of
/// either kind — invalidating wipes both, which only costs a re-probe);</item>
/// <item>read/write failures of any kind are noted and ignored — the cache
/// must never break selection.</item>
/// </list>Hand-rolled line format (no JSON): the host app may publish AOT
/// with reflection-free serialization, and a library must not lean on
/// reflection JSON there. Line format:
/// legacy <c>pass|&lt;envkey&gt;|&lt;ticks&gt;</c> (= a GL pass written before
/// the Vulkan lane) and current <c>pass|gl|&lt;envkey&gt;|&lt;ticks&gt;</c> /
/// <c>pass|vk|&lt;envkey&gt;|&lt;ticks&gt;</c>.</summary>
public static class ImpellerProbeCache
{
    /// <summary>How long a cached PASS is trusted.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(7);

    internal static Func<string>? PathOverrideForTests;

    /// <summary>The cache file: <c>%LOCALAPPDATA%/Avalonia.Impeller/probe-cache.txt</c>
    /// (or the temp dir when the profile path is unavailable).</summary>
    internal static string CachePath
    {
        get
        {
            if (PathOverrideForTests is { } p) return p();
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
            return Path.Combine(root, "Avalonia.Impeller", "probe-cache.txt");
        }
    }

    /// <summary>Key describing "which native stack the probe validated":
    /// NImpeller assembly version + OS + process architecture.</summary>
    internal static string EnvironmentKey()
    {
        var nimpeller = typeof(ImpellerContext).Assembly.GetName().Version?.ToString() ?? "?";
        return $"v2|{nimpeller}|{RuntimeInformation.ProcessArchitecture}|{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "other")}";
    }

    /// <summary>True when the cache holds a fresh PASS of ANY kind for this
    /// environment (pre-Vulkan callers; kind-aware callers use the two-out
    /// overload).</summary>
    public static bool TryTakeCachedPass(out DateTimeOffset passedAtUtc)
        => TryTakeCachedPass(out _, out passedAtUtc);

    /// <summary>True when the cache holds a fresh PASS for this environment;
    /// reports which probe kind the pass belongs to ("gl" or "vk"). Legacy
    /// three-field lines (written before the Vulkan lane) parse as "gl" —
    /// only the GL probe existed then.</summary>
    public static bool TryTakeCachedPass(out string kind, out DateTimeOffset passedAtUtc)
    {
        kind = "gl";
        passedAtUtc = default;
        try
        {
            if (!File.Exists(CachePath))
                return false;
            // The environment key itself contains '|' — the last field is the
            // timestamp, everything between "pass" and it is the key (plus,
            // in the current format, a one-token kind field right after it).
            var parts = File.ReadAllText(CachePath).Trim().Split('|');
            if (parts.Length < 3 || parts[0] != "pass")
                return false;
            if (parts.Length >= 4 && parts[1] is "vk" or "gl")
            {
                kind = parts[1];
                var key = string.Join('|', parts[2..^1]);
                if (key != EnvironmentKey())
                    return false;
            }
            else
            {
                kind = "gl"; // legacy line: GL was the only probe kind
                var key = string.Join('|', parts[1..^1]);
                if (key != EnvironmentKey())
                    return false;
            }
            if (!long.TryParse(parts[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
                return false;
            passedAtUtc = new DateTimeOffset(ticks, TimeSpan.Zero);
            var age = DateTimeOffset.UtcNow - passedAtUtc;
            if (age < TimeSpan.Zero || age > Ttl)
                return false; // expired (or a clock jump to the future) → re-probe
            return true;
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("probe-cache", $"read failed ({ex.GetType().Name}) — ignoring");
            return false;
        }
    }

    /// <summary>Records a PASS for this environment (best effort). The kind
    /// ("gl" or "vk") becomes the second field; one file holds the most
    /// recent pass of either kind.</summary>
    public static void RecordPass(string kind = "gl")
    {
        try
        {
            var path = CachePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,
                $"pass|{kind}|{EnvironmentKey()}|{DateTimeOffset.UtcNow.UtcTicks.ToString(CultureInfo.InvariantCulture)}");
            ImpellerBackendDiagnostics.Note("probe-cache", $"PASS({kind}) recorded → {path}");
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("probe-cache", $"write failed ({ex.GetType().Name}) — ignoring");
        }
    }

    /// <summary>Deletes the cached PASS. Called when the environment betrayed
    /// the cache: a window surface failed to create although the (possibly
    /// cached) probe had passed. The next startup re-runs the deep probe and
    /// falls back to Skia honestly instead of showing a dead window.
    /// <para>2026-11-19 kind-aware overload: a probe failure of ONE kind must
    /// not erase the other kind's still-valid pass (single-line file — the
    /// deletion only happens when the cached line IS that kind). Null kind
    /// wipes unconditionally (the window-failure catch-all keeps that).</para>
    /// </summary>
    public static void InvalidateForEnvironmentChange(string? kind = null)
    {
        try
        {
            if (kind is not null && TryTakeCachedPass(out var cachedKind, out _) && cachedKind != kind)
                return; // the other kind's pass is not this probe's to kill
            if (File.Exists(CachePath))
            {
                File.Delete(CachePath);
                ImpellerBackendDiagnostics.Note("probe-cache",
                    "invalidated (environment changed under a cached pass)");
            }
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("probe-cache", $"invalidate failed ({ex.GetType().Name}) — ignoring");
        }
    }

    /// <summary>Invalidation for the window-creation failure path: only busts
    /// the cache when NO window context is alive. A machine where the main
    /// window presents fine but one popup lacks a GL surface has a working GL
    /// stack — that must not erase a valid cached probe.</summary>
    public static void InvalidateForEnvironmentChangeIfNoLiveWindow()
    {
        if (ImpellerContextLifetime.LiveCount == 0)
            InvalidateForEnvironmentChange();
    }
}

/// <summary>The deep GL probe, kept separate so its disposals stay obvious:
/// everything below is created and torn down on the calling thread, in
/// reverse order, in one method — the GLES thread-affinity warning in
/// impeller.h leaves no room for clever lifetimes.
///
/// EGL loading reality: on Windows the combined ANGLE library
/// av_libglesv2.dll exports <c>EGL_GetProcAddress</c> (NOT
/// eglGetProcAddress) and name-probing fails without an explicit path; on
/// Linux the system libEGL.so.1 exports <c>eglGetProcAddress</c> (the same
/// entry NImpeller's own Linux tests resolve through — upstream runs its
/// real-rendering test suite on Mesa llvmpipe). Avalonia's
/// Win32AngleEglInterface that wraps the ANGLE quirk is private, so the
/// probe builds the same shape itself: explicit library load → the platform's
/// GetProcAddress export → <see cref="Avalonia.OpenGL.Egl.EglInterface"/> →
/// <see cref="Avalonia.OpenGL.Egl.EglDisplay"/> → context.</summary>
internal static class ImpellerGlProbe
{
    public static bool Run()
    {
        var eglLib = TryLoadEgl(out var getProcExportName);
        if (eglLib == IntPtr.Zero)
        {
            ImpellerBackendDiagnostics.Note("probe-gl", "no EGL library loadable (windows: av_libglesv2.dll; linux: libEGL.so.1)");
            FailWith("EGL library not loadable (windows: av_libglesv2.dll; linux: libEGL.so.1)");
            return false;
        }

        var display = TryCreateEglDisplay(eglLib, getProcExportName, out var displayDiag);
        if (display is null)
        {
            ImpellerBackendDiagnostics.Note("probe-gl", $"EglDisplay FAILED: {displayDiag}");
            FailWith($"EGL display unavailable ({displayDiag})");
            return false;
        }

        var glContext = display.CreateContext(new Avalonia.OpenGL.Egl.EglContextOptions());
        if (glContext is not Avalonia.OpenGL.IGlContext gl)
        {
            ImpellerBackendDiagnostics.Note("probe-gl", "EGL context creation FAILED");
            FailWith("EGL context unavailable");
            return false;
        }

        ImpellerContext? imp = null;
        ImpellerSurface? surface = null;
        ImpellerDisplayList? dl = null;
        ImpellerDisplayListBuilder? b = null;
        try
        {
            using (gl.MakeCurrent())
            {
                imp = ImpellerContext.CreateOpenGLESNew(gl.GlInterface.GetProcAddress);
                if (imp is null)
                {
                    ImpellerBackendDiagnostics.Note("probe-gl", "ImpellerContext.CreateOpenGLESNew returned null");
                    FailWith("Impeller GLES context creation failed");
                    return false;
                }

                surface = imp.SurfaceCreateWrappedFBONew(
                    0, ImpellerPixelFormat.kImpellerPixelFormatRGBA8888, new ImpellerISize(8, 8));
                if (surface is null)
                {
                    ImpellerBackendDiagnostics.Note("probe-gl", "SurfaceCreateWrappedFBONew returned null");
                    FailWith("Impeller FBO-0 wrap failed");
                    return false;
                }

                b = ImpellerDisplayListBuilder.New(null)
                    ?? throw new InvalidOperationException("ImpellerDisplayListBuilder.New returned null");
                var paint = ImpellerPaint.New();
                if (paint is null)
                {
                    FailWith("ImpellerPaint.New returned null");
                    return false;
                }
                using (paint)
                {
                    paint.SetColor(ImpellerColor.FromArgb(255, 32, 32, 40));
                    b.DrawRect(new ImpellerRect(0, 0, 8, 8), paint);
                }
                dl = b.CreateDisplayListNew();
                if (dl is null)
                {
                    FailWith("display list build failed");
                    return false;
                }
                var drew = surface.DrawDisplayList(dl) != 0;
                var presented = surface.Present() != 0;
                ImpellerBackendDiagnostics.Note("probe-gl",
                    $"context OK, surface OK, draw={drew} present={presented} gl={SafeRenderer(gl)}");
                if (!drew || !presented)
                {
                    FailWith($"Impeller draw/present failed (draw={drew}, present={presented})");
                    return false;
                }
                return true;
            }
        }
        finally
        {
            dl?.Dispose();
            b?.Dispose();
            surface?.Dispose();
            imp?.Dispose();
            glContext.Dispose();
            display.Dispose();
        }
    }

    /// <summary>Loads the platform EGL library: Windows uses ANGLE's combined
    /// av_libglesv2 (name probing first, then the explicit runtimes/&lt;rid&gt;/native
    /// layout next to this assembly); Linux uses the system libEGL.so.1.
    /// Internal: the offscreen readback path (ImpellerOffscreenRenderer) must
    /// resolve the same library — ANGLE's <c>EGL_GetProcAddress</c> quirk and
    /// the runtimes-folder fallback are exactly the traps it would otherwise
    /// re-discover.</summary>
    internal static IntPtr TryLoadEgl(out string getProcExportName)
    {
        if (OperatingSystem.IsWindows())
        {
            getProcExportName = "EGL_GetProcAddress";
            if (NativeLibrary.TryLoad("av_libglesv2", out var h))
                return h;
            var assemblyDir = Path.GetDirectoryName(typeof(ImpellerGlProbe).Assembly.Location)
                ?? AppContext.BaseDirectory;
            var rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
            var candidate = Path.Combine(assemblyDir, "runtimes", rid, "native", "av_libglesv2.dll");
            return NativeLibrary.TryLoad(candidate, out h) ? h : IntPtr.Zero;
        }

        getProcExportName = "eglGetProcAddress";
        foreach (var lib in new[] { "libEGL.so.1", "libEGL.so" })
            if (NativeLibrary.TryLoad(lib, out var h))
                return h;
        return IntPtr.Zero;
    }

    internal static Avalonia.OpenGL.Egl.EglDisplay? TryCreateEglDisplay(
        IntPtr eglLib, string getProcExportName, out string diag)
    {
        diag = "";
        try
        {
            if (!NativeLibrary.TryGetExport(eglLib, getProcExportName, out var getProcPtr))
            {
                diag = $"library loaded but export '{getProcExportName}' missing";
                return null;
            }
            var getProc = Marshal.GetDelegateForFunctionPointer<EglGetProcDelegate>(getProcPtr);
            var egl = new Avalonia.OpenGL.Egl.EglInterface(name => getProc(name));
            return new Avalonia.OpenGL.Egl.EglDisplay(
                new Avalonia.OpenGL.Egl.EglDisplayCreationOptions { Egl = egl });
        }
        catch (Exception ex)
        {
            diag = ex.Message;
            return null;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglGetProcDelegate(string name);

    private static string SafeRenderer(Avalonia.OpenGL.IGlContext gl)
    {
        try { var s = gl.GlInterface.Renderer; return string.IsNullOrWhiteSpace(s) ? "?" : s; }
        catch { return "?"; }
    }

    private static void FailWith(string reason)
    {
        ImpellerRenderBackendSelector.SetLastProbeFailure(reason);
        ImpellerBackendDiagnostics.Note("probe-gl", $"FAILED: {reason}");
    }
}
