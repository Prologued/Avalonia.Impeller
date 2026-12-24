# Avalonia.Impeller

[![CI](https://github.com/Prologued/Avalonia.Impeller/actions/workflows/ci.yml/badge.svg)](https://github.com/Prologued/Avalonia.Impeller/actions/workflows/ci.yml)

An optional [Impeller](https://github.com/flutter/flutter/wiki/The-Impeller-renderer)
rendering backend for [Avalonia](https://avaloniaui.net) **12.2.1**, built on
[NImpeller](https://www.nuget.org/packages/NImpeller) 3.50.0.5 (AvaloniaUI O Ü's
bindings to Flutter's Impeller C SDK, Flutter 3.50 engine). It is an
independent, community-shareable library with **zero DashStudio.\* dependencies**
— only Avalonia + NImpeller.

> **License:** source-available under **MITNC-1.0** (MIT + NO CLAUDE), Copyright
> (c) 2026 YuanStudio. It is **not** OSI/FSF open source: Anthropic, PBC and its
> affiliates are excluded. See [LICENSE](LICENSE) and [NOTICE](NOTICE).

Changes are tracked in [`CHANGELOG.md`](CHANGELOG.md) (packed into the nupkg);
the version policy and the Avalonia/NImpeller compatibility matrix are at the
bottom of this README.

This package contains the **platform half** of the backend:

- `ImpellerRenderBackendSelector` — reads `AVALONIA_IMPELLER_RENDERER`
  (the community alias) with `DASHSTUDIO_RENDERER` as the fully-supported
  legacy name (`impeller` / `skia`, **default skia — opting in never changes
  the default**; a non-empty alias wins when both are set, and an empty value
  counts as unset), probes capabilities (the Vulkan and GL ladders in the
  platform's default order — see "Capability probes"), and falls
  back to Skia with a readable reason when everything fails;
- `ImpellerAppBuilderExtensions` — `UseImpeller()` /
  `UseSkiaOrImpeller(decision)` AppBuilder wiring (the GL presentation
  prerequisites are applied only when the selected presentation kind is `Gl`);
- `ImpellerBackendDiagnostics` — what got selected, which presentation kind
  (`SelectedPresentationKind`: `Gl` / `Vulkan`), why it fell back, and the
  full probe ladder (for status bars and logs);
- `Platform/ImpellerWindowSurface` + `Platform/ImpellerWindowRenderTarget` —
  per-window GL presentation (context creation, per-frame surface leases,
  present), and `Platform/ImpellerVulkanWindowSurface` — the per-window Vulkan
  swapchain presentation (see "Vulkan presentation" below); both sit behind the
  `IImpellerWindowPresentation` seam, `ImpellerWindowRenderTarget` dispatches on
  the selector's decision;
- `ImpellerContextLifetime` (in `Platform/ImpellerWindowSurface.cs`) —
   process-wide bookkeeping of the live per-window `ImpellerContext`s
   (`Latest`/`LiveCount`, plus the `ContextDisposing` event fired on the
   disposing thread before a window context goes away — per-context GPU
   bookkeeping such as the bitmap lane's texture caches subscribes to it to
   evict entries whose GL handles died with the window);
- `ImpellerProbeCache` (in `ImpellerRenderBackendSelector.cs`) — the persisted
   deep-probe PASS cache described under "Capability probes";
- `Platform/ImpellerPlatformMatrix.cs` — the single source of truth for "which
   platform can present at all" (`Windows`/`X11`/`Wayland` session/`macOS`/
   `Android`/`Browser`/`other`), consumed by the selector and the window
   surface, plus `ImpellerPlatformUnsupportedException` (platform name + reason);
- `Platform/ImpellerOffscreenRenderer.cs` — offscreen render + pixel readback
   for `RenderTargetBitmap` (own EGL context → own FBO → `glReadPixels`), and
   `ImpellerReadbackRows` (the bottom-up → top-down conversion, unit tested).

The drawing-core half (mapping Avalonia drawing calls to Impeller display
lists, bitmaps, text) lives in sibling files of this repository
(`ImpellerRenderInterface`, `ImpellerDrawingContextImpl*`, `Media/*`, `Text/*`)
and registers itself through the `ImpellerRenderIntegration` seam below.

## Quickstart (three lines)

**Windows prerequisite (GL fallback only) — handled by the library itself (no
user code to copy).** In `Gl` presentation mode Impeller presents through the
window's ANGLE GL surface (a wrapped FBO). Avalonia's default WinUI-composition
window exposes no `IGlPlatformSurface`, so `UseImpeller()` — and therefore
`UseSkiaOrImpeller(...)` whenever it selects Impeller **with the `Gl` kind** —
first calls `ImpellerWin32Composition.Apply(builder)`, which overrides
`Win32PlatformOptions.CompositionMode` to
`LowLatencyDxgiSwapChain → RedirectionSurface` via reflection (the option types
have moved namespaces across Avalonia 12.x). Every failure path (non-Windows,
`Avalonia.Win32` not deployed, type/enum member missing, reflection refusal)
degrades **silently into `ImpellerBackendDiagnostics`** and never throws; the
window path then reports honestly instead of rendering a blank window. If the
selection succeeds but the window still cannot present,
`ImpellerBackendDiagnostics.Describe()` says
`Impeller (selected but window failed: …)` — it never claims the backend is
running when the window is dead. In `Vulkan` presentation mode the override is
skipped (the Vulkan swapchain owns the window's presentation).

Consumers reference `Avalonia`, `Avalonia.Desktop` (for `UsePlatformDetect`) and
this package — nothing else. `using Avalonia; using Avalonia.Impeller; using
Avalonia.Impeller.Media;` is enough for the snippet below (verified by building
a consumer project against the packed `.nupkg`).

```csharp
// 1) register the render core (before the AppBuilder starts)
ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration {
    RenderInterfaceFactory = static () => {
        var ri = new ImpellerRenderInterface();
        ri.TextHooks   = ImpellerTextServices.CreateDefaultTextHooks();
        ri.BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(ri.Context);
        return ri;
    },
});
// 2+3) let the selector decide (Skia unless an impeller request is set)
AppBuilder.Configure<App>().UsePlatformDetect()
    .UseSkiaOrImpeller(new ImpellerRenderBackendSelector().Decide());
```

That is the whole integration: register the render core, then let the selector
decide. Without an explicit `impeller` request (`AVALONIA_IMPELLER_RENDERER`
or `DASHSTUDIO_RENDERER`) the builder is returned untouched
(stock Skia). See `samples/Impeller.Sample` for a runnable three-page demo
(basic drawing, offscreen `RenderTargetBitmap`, multi-window).

## Usage

```csharp
AppBuilder.Configure<App>()
    .UsePlatformDetect()                       // installs Skia by default
    .UseSkiaOrImpeller(new ImpellerRenderBackendSelector().Decide());
```

- Without an impeller request set (or with `skia`): the builder is returned
  untouched — byte-for-byte the stock Skia pipeline.
- With `AVALONIA_IMPELLER_RENDERER=impeller` (or the legacy
  `DASHSTUDIO_RENDERER=impeller`): the selector runs a probe ladder before
  the builder starts; on success `UseImpeller()` replaces the rendering
  subsystem, on any failure the app stays on Skia and
  `ImpellerBackendDiagnostics.FallbackReason` says why.

The render core registers itself at startup (module initializer or program
entry):

```csharp
ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
{
    Name = "ImpellerCore",
    RenderInterfaceFactory = static () => new ImpellerRenderInterface(...),
    FontManagerFactory   = static () => new ImpellerFontManager(),
});
```

`UseImpeller()` without a registered integration throws a pointed
`InvalidOperationException` at subsystem init — misuse should be loud; the
selector is what keeps real apps safe (it never selects Impeller while the
core is missing).

### The three layers of falling back

"Can a broken Impeller hurt my app?" — no, by construction, at three
distinct times:

| Layer | When it protects | What happens | Opt-in? |
| --- | --- | --- | --- |
| 1. Selection-time probe ladder | before the builder starts | native library load, platform gate, render-core registration and a REAL deep probe (context + draw + present) all run first; any failure selects Skia and `FallbackReason`/`ProbeLog` carry the reason | always on for an `impeller` request |
| 2. Runtime fatal fallback — `UseImpellerRuntimeFallback()` (lane L12, 2026-11-23) | during `AppBuilder.Setup`, when the render-core factory itself throws (the machine can change between the deep probe and the first real context — driver hot-swap, display topology change, corrupted native library) | the downgrade is recorded through the normal diagnostics surface (`Describe()` → `Skia (Impeller fallback: …)`, `runtime-fallback:` probe lines) and Avalonia.Skia's rendering subsystem is restored **in the same process** — startup continues on Skia | opt-in: plain `UseImpeller()` keeps the loud contract (a throwing core propagates); hosts that must never die — an editor with unsaved documents — arm it right after the selector selected Impeller. The Skia initializer is resolved by name at composition time (this package cannot reference Avalonia.Skia — it is the alternative to it); when Avalonia.Skia is absent or trimmed the arming reports "unavailable" up front and a later factory failure dies loud exactly as without the call |
| 3. Post-activation window failure | after activation, per window | the honest sticky state `Impeller (selected but window failed: …)` (see the `Describe()` glossary); there is deliberately **no in-process hot-switch** at this point — restart with the env switch `skia`/unset | always on |

### Environment variables

| Variable | Values | Read by |
| --- | --- | --- |
| `AVALONIA_IMPELLER_RENDERER` | `impeller` / `skia`. **Community alias, read FIRST**: a non-empty value wins over `DASHSTUDIO_RENDERER`; empty counts as unset and falls through to the legacy name. Same semantics otherwise (unset → `skia`, unknown values → `skia` with an "unknown value" reason that names **the variable the request actually arrived through** — since the 2026-11-21 alignment pass the fallback reason never blames a variable the user did not set) | `ImpellerRenderBackendSelector` |
| `DASHSTUDIO_RENDERER` | `impeller` / `skia`; unset → `skia` (the platform default never flips implicitly); unknown values → `skia` with an "unknown value" reason. **Legacy name, fully supported** (backward compatible — hosts that re-inject their persisted setting into this variable keep working unchanged) | `ImpellerRenderBackendSelector` (the DashStudio host app resolves env > persisted setting > default and re-injects the result as this variable) |
| `AVALONIA_IMPELLER_PROBE` | **Community alias** (2026-11-21) for `DASHSTUDIO_RENDERER_PROBE`, same values, read first when non-empty | `ImpellerRenderBackendSelector` |
| `DASHSTUDIO_RENDERER_PROBE` | `fast` (skip both deep probes) / `deep` (force both, ignoring a cached PASS) / `vkdeep` (force only the Vulkan probe) / `glonly` (skip the Vulkan ladder entirely — escape hatch for a broken Vulkan ICD); unset → the Vulkan ladder then the GL ladder, each skipped when a fresh cached PASS of its kind exists. **Legacy name, fully supported** | `ImpellerRenderBackendSelector` |
| `AVALONIA_IMPELLER_VULKAN` | **Community alias** (2026-11-21) for `DASHSTUDIO_IMPELLER_VULKAN`, same value `1`, read first when non-empty | `ImpellerRenderBackendSelector` |
| `DASHSTUDIO_IMPELLER_VULKAN` | `1` — the Windows Vulkan opt-in (the Windows ladder is GL-first because of the upstream fence-waiter idle spin, NImpeller issue [#7](https://github.com/AvaloniaUI/Avalonia.NImpeller/issues/7)); **legacy name, fully supported** (now a public const: `ImpellerRenderBackendSelector.VulkanOptInVariable`) | `ImpellerRenderBackendSelector` |
| `DASHSTUDIO_IMPELLER_VULKAN_SWAPCHAIN_SIZE_FIX` | `0` disables the Android 64-bit NImpeller swapchain-extent workaround; unset/default on. The workaround is version-pinned to NImpeller 3.50.0.5 and skips itself when the checked size lanes are not 1×1 | `ImpellerAndroidVulkanSwapchainSize` |
| `DASHSTUDIO_RENDERER_SMOKE` | `1` (host-app smoke hook: after the first real frame writes the honest backend ladder — selected backend / fallback reason / first-frame latency / full `ProbeLog` — to `plugins.log` under `[renderer-smoke]`, and captures render-loop trace to `logs/renderer-trace.log`; a safe fallback counts as pass) | `DashStudio.App` `Program.cs` (not the library) |
| `DASHSTUDIO_PERF_STATS` | `1` — turns on frame-statistics sampling (display-list half + presentation half, 600-frame percentile window; a `frame-stats count=… avg/p50/p95/max=… presentAvg=…` line every 5 s). Off by default; `DASHSTUDIO_RENDERER_SMOKE=1` implies it. Resolved once, on the first frame | `ImpellerFrameStats` |
| `DASHSTUDIO_PERF_STATS_PATH` | Report file for the periodic `frame-stats` lines; unset → `%LOCALAPPDATA%/Avalonia.Impeller/frame-stats.log` (same root as the probe cache). A bare file name (no directory) is written as-is instead of silently failing to create the directory (robustness lane R-11) | `ImpellerFrameStats` |
| `DASHSTUDIO_IMPELLER_TEXTURE_CACHE_BUDGET` | Texture-cache byte budget; default **512 MiB** (= 8× 8192² or 128× 1024² RGBA). `≤0` = explicitly unlimited; a non-numeric value falls back to the default with one `texture-cache:` diagnostic. Eviction is insertion-order (FIFO); when the working-set minimum exceeds the budget the cache honestly stays over budget (oldest entries still age out) and says so once: `still over budget after eviction: N/M bytes retained` | `ImpellerTextureCache` |
| `DASHSTUDIO_IMPELLER_MAX_DECODE_PIXELS` | PNG decode pixel cap, checked at IHDR parse time (before any allocation); default **128M pixels** (= 512 MiB RGBA output, the same order as the texture-cache budget — a bitmap larger than that would blow the cache ledger anyway). `≤0` = explicitly unlimited; a non-numeric value falls back to the default with one diagnostic. Covers mainstream camera photos (12–50 Mpx); rejects poster-scale images by name | `ImpellerPngDecoder` |

**Why these names (and not `AVALONIA_RENDERER`)** — there is no upstream
switch to copy: [NImpeller](https://github.com/AvaloniaUI/Avalonia.NImpeller) ships
bindings only (no selector, no AppBuilder surface, no env var), and Flutter's
own Impeller enablement is a command-line switch (`--enable-impeller` /
`FLTEnableImpeller`), not an environment variable. The names above follow two
deliberate rules. The community alias `AVALONIA_IMPELLER_RENDERER` uses
Avalonia's runtime-environment family (`AVALONIA_*`) and is **scoped to the
Impeller backend** — a plain `AVALONIA_RENDERER` was rejected because it
would claim to steer upstream Avalonia itself for every backend (Skia
included), which this package cannot promise, and it would collide with any
upstream switch of that name if one ever ships. The legacy
`DASHSTUDIO_RENDERER` stays the host-side knob: the DashStudio host keeps all
of its runtime switches under one `DASHSTUDIO_*` prefix, and it additionally
resolves `env > settings.json ("renderer" key) > default` through that one
name (see `RendererBackendGate` in the host).

### Capability probes (an explicit `impeller` request, either variable name)

1. native `impeller` library loads (deps.json runtimes probing + explicit
   runtimes-folder fallback);
2. render core registered (`ImpellerRenderIntegration`);
3. **Vulkan first** (2026-11-19 lane) on the Vulkan matrix (Windows HWND /
   Linux-X11·XWayland XID / Android ANativeWindow): a real Impeller Vulkan
   context (its own `VkInstance`/device), physical-device enumeration, a
   `VkSurfaceKHR` built from a REAL throwaway window (hidden 1×1 HWND / a 1×1 X
   window on our own Xlib connection), swapchain → acquire → one display list →
   present → everything disposed in reverse. A pass selects
   `ImpellerBackendKind.Vulkan`; **a failure is not terminal** — the GL ladder
   decides next. Android has no pre-window probe (no offscreen window exists);
   its gate is the matrix and its proof is the first window (honest NotReady
   reporting on failure);
4. GL ladder (the 2026-11-18 path): platform gate (GL matrix) → deep GL probe:
   a real EGL context (ANGLE on Windows, the system EGL stack on Linux) → real
   Impeller GLES context → FBO-0 wrap → one display list drawn and presented,
   everything disposed on the calling thread (Impeller's GLES context has
   thread affinity — impeller.h says so). A pass selects
   `ImpellerBackendKind.Gl`; a failure falls back to Skia.

Every step appends to `ImpellerBackendDiagnostics.ProbeLog`; the GL ladder's
failure becomes `FallbackReason`. `ImpellerBackendDiagnostics.SelectedPresentationKind`
carries the decision (`Gl` / `Vulkan`) — the render-target factory dispatches on
it, and the GL prerequisites (Win32 composition override, X11 rendering mode)
are applied **only in `Gl` mode** (a DXGI composition swapchain and a Vulkan
swapchain would fight over the same HWND's presentation rights).

A **passed deep probe is cached** (`ImpellerProbeCache`) because creating and
tearing down a full Impeller context (pipeline-library warmup) costs whole
seconds of first-frame time. Honesty rules: only PASSes are cached — the file
(`%LOCALAPPDATA%/Avalonia.Impeller/probe-cache.txt`, the per-user local
application data folder; `~/.local/share` on Linux) holds one line
`pass|vk|v2|<NImpeller version>|<arch>|<os>|<utcTicks>` (`gl` for the GL probe;
legacy three-field lines written before the Vulkan lane parse as `gl`) and is
written only when an `impeller` request was explicitly made (either variable
name) and a deep probe passed. The cache key includes the NImpeller version + architecture
+ OS with a 7-day TTL (a library/driver layout change re-probes);
`DASHSTUDIO_RENDERER_PROBE=deep`/`vkdeep` force a re-probe; a probe failure
invalidates only its own kind (a still-valid pass of the other kind survives),
and a window surface that later fails to create while no window context is
alive deletes the cache, so the next startup re-probes and falls back to Skia
with a real reason instead of trusting a stale pass.

## Quickstart

The fastest way to see the backend run is the bundled minimal sample
(`samples/Impeller.Sample` — deliberately **not** part of any solution, it
builds standalone):

```bash
dotnet run --project samples/Impeller.Sample                                           # default Skia
AVALONIA_IMPELLER_RENDERER=impeller dotnet run --project samples/Impeller.Sample       # opt in — community alias
DASHSTUDIO_RENDERER=impeller dotnet run --project samples/Impeller.Sample             # opt in — legacy name (equivalent; or set the env var first on Windows)

# automated smoke: prints window/first-frame diagnostics after the first frames, then exits
AVALONIA_IMPELLER_RENDERER=impeller DASHSTUDIO_IMPELLER_SAMPLE_SMOKE=1 \
  dotnet run --project samples/Impeller.Sample
```

It draws a gradient, real text, a WriteableBitmap (original + 2x scaled) and a
BoxShadow card with one backend-agnostic code path, and prints the selector's
probe ladder to stdout. On Impeller the smoke lines read
`window-opened: backend='Impeller'` and `frame-drawn: first frame drawn+presented
(gl, WxH, …, yFlip=…)` — the same criteria CI can parse.

Minimal wiring for your own app:

```csharp
// program entry, before the AppBuilder starts (idempotent):
ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
{
    RenderInterfaceFactory = static () =>
    {
        var ri = new ImpellerRenderInterface();
        ri.TextHooks   = ImpellerTextServices.CreateDefaultTextHooks();
        ri.BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks();
        return ri;
    },
});

AppBuilder.Configure<App>()
    .UsePlatformDetect()
    .UseSkiaOrImpeller(new ImpellerRenderBackendSelector().Decide());
```

`UseSkiaOrImpeller` never flips the default: without the env var the builder is
returned untouched.

## How the pieces map onto Avalonia 12.2.1

- `UsePlatformDetect()` installs Skia's rendering subsystem
  (`AppBuilder.UseRenderingSubsystem` keeps ONE deferred initializer — last
  call wins), so `UseImpeller()` must come after it.
- The Impeller initializer binds the registered `IPlatformRenderInterface`
  (plus optional `IFontManagerImpl`) into `AvaloniaLocator`, mirroring
  `SkiaPlatform.Initialize`.
- Per window, the compositor hands the backend a platform graphics context and
  a surfaces enumerable. Both wired platforms — Windows (ANGLE) and Linux/X11
  (EGL; GLX contexts implement the same interfaces) — hand the backend an
  `IGlContext` + an `IGlPlatformSurface`; `ImpellerWindowSurface.BeginFrame`
  opens Avalonia's GL session, queries the bound framebuffer, and wraps it with
  `ImpellerSurfaceCreateWrappedFBONew`; frame disposal draws the display list
  and closes the session (which swaps buffers).
- **Avalonia 12.x quirk this library is built around**: the *ref* assemblies
  mark several rendering contract members internal ("not implementable by user
  code"), while the shipped *lib* assemblies are clean. This project compiles
  against the lib assemblies (`ExcludeAssets="compile"` + `HintPath`), which is
  what makes a third-party `IPlatformRenderInterface`/`IRenderTarget`
  implementable at all.

## How this backend differs from Avalonia.Skia

Things to know before you switch, in rough order of how often they bite:

| Area | Avalonia.Skia | Avalonia.Impeller |
| --- | --- | --- |
| Bitmap decoding | every format (PNG/JPEG/SVG-raster…) | **PNG only**, by a built-in dependency-free decoder (`ImpellerPngDecoder`): gray/RGB/gray-alpha/RGBA at 8 and 16 bit, palette at 1/2/4/8 bit with tRNS, all five row filters, non-interlaced. Adam7 interlace and non-PNG formats (JPEG/BMP/GIF/WebP) throw a pointed error — never a blank image. `Bitmap(Stream)`/`Bitmap(path)` therefore work; `LoadBitmap(format, alpha, ptr, …)` and `WriteableBitmap` take the 7 raw formats of `PixelConverters`. `new WriteableBitmap(pngStream/path)` also loads (lane A-1, 2026-11-20: decode → writable copy in the honest RGBA8888-premul layout; `ToWidth`/`ToHeight` keep aspect like their immutable siblings) |
| ImageBrush | full tile/stretch/alignment semantics | **mapped** (P1-6 + lane A-2, 2026-11-20): the bitmap is uploaded and wrapped in a native image color source; `TileMode` maps to Repeat/Mirror/Decal; `Stretch` (None/Fill/Uniform/UniformToFill), `AlignmentX/Y`, `SourceRect` and `DestinationRect` are all folded into the color-source matrix (`PaintMapper.CalculateTileBrushMatrix` — the Skia tile-brush tokenize math, including centered margins for Uniform and two-sided crop for UniformToFill). Cross-backend bitmaps (loaded by Skia) are skipped with a diagnostic |
| ImageBrush on dashed strokes / as text foreground | paints via shader | dashed strokes paint per-segment through the same image shader (lane A-3, 2026-11-20; previously skipped whole); text foregrounds bake the image color source into `ParagraphStyle.SetForeground` exactly like gradient text **when a GPU context exists** — on pure-DL recording paths the text degrades to black with a one-time diagnostic (`image-brush:text-no-context`) (lane A-4) |
| Brush `Transform`/`TransformOrigin` | `T(-o)·M·T(o)` around the brush origin | same conjugation since lane A-5 (2026-11-20); `RadialGradientBrush.GradientOrigin` (focal point) **maps since the RenderParity lane (2026-11-21)** as a two-point conical via `CreateConicalGradientNew` — the earlier "C API has no focal entry" note was a misreading of the NImpeller 3.50.0.1 surface — and anisotropic (rx≠ry) radii follow Skia's `radius = RadiusX` + y-scale local matrix (was: `max(rx,ry)` circle, doubling the gradient's extent) |
| Bitmap encoding | PNG/JPEG/WebP… | **PNG only** (lossless); `JpegBitmapEncoderOptions` is rejected, not silently downgraded |
| Path boolean ops | full `GeometryCombineMode` | **unsupported** — `CreateCombinedGeometry` degrades to the first operand with a one-time diagnostic (Fluent templates use `CombinedGeometry`; crashing the app is worse than an inexact union) |
| Region clipping | `SupportsRegions = true` | `false`; `PushClip(region)`/`DrawRegion` throw |
| Text | HarfBuzz shaping, glyph outlines | paragraph-stack shaping; no glyph ids/outline access. Ligatures degrade to a cluster's first codepoint, `FontFeatures` cannot be forwarded, glyph offsets are always 0 |
| Effects | native filters | `IDrawingContextImplWithEffects` implemented (Blur / DropShadow / BoxShadows / opacity masks), coverage bounded by the C API |
| Offscreen | `RenderTargetBitmap` via a raster surface | `RenderTargetBitmap` via a private EGL context + FBO + `glReadPixels` (needs EGL; see above) |
| Window readback | `WindowImpl.ScreenShot` | not implemented |
| Threading | render thread | GLES contexts are thread-affine: window contexts are render-thread only, the readback context is serialised under a lock |
| Platforms | Windows/Linux/macOS/Android/Browser/WASM | Windows + Linux(X11/XWayland) present; macOS is probe-gated via MoltenVK (implemented, not real-machine verified); Android **GLES is device-verified (2026-12-20, Adreno 830 / Android 16)**; Android Vulkan is opt-in and **device-verified 2026-12-21 for the full scene (geometry + Latin/CJK text)** after the NImpeller 1×1 swapchain-extent workaround; Browser is explicit `Unsupported` |

## Window and context lifecycle

- **One `ImpellerContext` per window**, created by the window's presentation
  surface (`ImpellerWindowSurface` for GL, `ImpellerVulkanWindowSurface` for
  Vulkan) on the thread that will render with it; `ImpellerContextLifetime`
  records it (`Latest`, `LiveCount`).
- **GL: disposing a context off its creating thread is undefined** (impeller.h),
  so `ImpellerWindowSurface.Dispose` deliberately leaks the native context and
  logs one diagnostic line instead of freeing it from the wrong thread.
  **Vulkan: no such restriction** (impeller.h binds only the GLES context to its
  creation thread) — `ImpellerVulkanWindowSurface.Dispose` frees the context
  from any thread. The `ContextDisposing` event fires in both cases, so
  per-context GPU bookkeeping (the bitmap lane's texture caches) is evicted
  exactly once.
- **Textures are keyed by `(bitmap, context)`** — two windows drawing the same
  bitmap each own their texture; nothing is shared across contexts. A context's
  death evicts only its own entries.
- The render interface resolves its `ImpellerContext` as
  *live window context → injected context → null*; there is no process-wide
  probe context any more (creating one at startup cost whole seconds of
  first-frame time).

## Platform support matrix (honest)

The single source of truth is `ImpellerPlatformMatrix.Describe(in ImpellerPlatformFacts)`
(`Platform/ImpellerPlatformMatrix.cs`) — the selector, the window surface and this
table read the same function. `facts` is a parameter, so headless CI can pin the
macOS / Android / Browser / Wayland branches instead of trusting the OS it happens
to run on (`R5PlatformMatrixTests`).

| Platform | Window system | Status | Path / reason |
| --- | --- | --- | --- |
| Windows x64/arm64 | Win32 | **Vulkan: implemented, verified on real hardware** (2026-11-19, AMD Radeon, smoke screenshot `tools/shots/imp-vulkan-win.png`); **GL: implemented, verified 2026-11-18** | **Vulkan (default when the probe passes)**: `ImpellerContext.CreateVulkanNew` (Impeller-owned `VkInstance`) → `VkSurfaceKHR(HWND)` via `vkGetInstanceProcAddr` → NImpeller swapchain. No ANGLE, no composition override. **GL (fallback)**: ANGLE, wrapped window FBO — needs the two prerequisites below. |
| Linux x64/arm64 | X11 | **Vulkan: implemented, not verified on real Linux hardware** (the Vulkan deep probe exercises the full chain at startup); **GL: implemented** (EGL/GLX verified on WSL2 2026-11-18) | **Vulkan (default when the probe passes)**: `VkSurfaceKHR(XID, own Xlib connection)` + NImpeller swapchain — window IDs are server-global, so a second `XOpenDisplay` connection is legal (the official Avalonia X11 Vulkan support does the same with its own connection). **GL (fallback)**: EGL/GLX, wrapped window FBO — the same code path as Windows. |
| Linux x64/arm64 | Wayland session (XWayland client) | **Vulkan: implemented via the XID path** (XWayland), same verification status as X11; GL: verified on WSL2 | Same as X11 — Avalonia 12.2.1 has no native-Wayland window backend, so a Wayland session still hands the window an XID. GL: under XWayland Avalonia hands out an `IGlContext`; a **native Wayland window** does not exist in 12.2.1. |
| macOS (Cocoa) | MoltenVK (Vulkan) | **implemented, probe-gated — NOT verified on real hardware** (lane B, 2026-11-20) | **Vulkan via `vkCreateMetalSurfaceEXT` on a self-attached `CAMetalLayer`** (ObjC runtime shim attaches the layer to the window's `NSView`) + NImpeller swapchain over MoltenVK. Two runtime facts are probed at startup, not promised: the MoltenVK loader is loadable (`libvulkan.1.dylib` / `libvulkan.dylib` / `libMoltenVK.dylib`), and Impeller's own `VkInstance` enables `VK_EXT_metal_surface` (`vkCreateMetalSurfaceEXT` resolving to NULL = route over, honest fallback). Any failure → GL ladder (macOS has no GL bridge) → Skia, with the machine-actionable reason first in `FallbackReason`. The 2026-11-19 three-path analysis (Metal gives only `MTLTexture`, GL is NSOpenGL desktop GL ≠ GLES, MoltenVK needs a layer the public API does not hand out) is preserved as educational documentation in the GL matrix — the lane B route works around exactly the "no layer" gap by building the layer itself. Real-machine verification (instance-extension fact, marshalling families, swapchain chain, resize, fallback wording, screenshot) is the outstanding item. |
| Android | GLES (EglGlPlatformSurface); Vulkan (KHR) opt-in | **GLES: device-verified 2026-12-20** (Adreno 830, Android 16, OPD2413); **Vulkan: full scene (background/geometry/Latin+CJK text) device-verified 2026-12-21 after the swapchain-extent workaround** | **GLES (default)**: Avalonia 12.2.1's Android `TopLevelImpl` DOES expose `EglGlPlatformSurface` (an `IGlPlatformSurface`), and Impeller's GLES context wraps the window FBO — the whole AppShell (Chinese text, buttons, geometry) renders. **Vulkan (opt-in)**: `vkCreateAndroidSurfaceKHR` + NImpeller swapchain; the pipeline gate (serialized `vkCreateGraphicsPipelines`) eliminates the AdrenoVK shader-compile failures. The native draw pass had a 1×1 viewport/scissor because NImpeller's interop C API hardcodes `ISize::MakeWH(1,1)` and Android disables the surface-size recovery; `ImpellerAndroidVulkanSwapchainSize` writes the compositor extent into the version-pinned KHR swapchain, the first acquire recreates it at 2400×3392, and the full scene renders (`vkCmdSetViewport [0x3392 2400x-3392]`). Keep Vulkan opt-in (`DASHSTUDIO_IMPELLER_VULKAN=1` / `vkdeep`) until NImpeller exposes a surface-size C API; GLES remains the default. |
| Browser | — | **unsupported (explicit)** | No native `impeller` library (WebAssembly), no Vulkan loader, no GL platform surface. |
| Other (FreeBSD, …) | — | **unsupported (explicit)** | Not in the matrix; the reason carries the OS description. |

Unsupported platforms never produce a stub surface: `CreateRenderTarget` throws
`ImpellerPlatformUnsupportedException` (platform name + reason + the last probe
line), and the window surface returns `null` with the same text in
`ImpellerBackendDiagnostics.ProbeLog`. A 0×0 frame is never returned.

### Vulkan presentation (the 2026-11-19 lane)

The Vulkan path is self-managed presentation: the per-window
`ImpellerVulkanWindowSurface` creates an Impeller-owned Vulkan context, builds a
`VkSurfaceKHR` from the window's native handle **against Impeller's own
instance** (cross-instance surfaces are undefined; the instance-level create
functions are resolved through `vkGetInstanceProcAddr`, and a NULL resolution
means the instance did not enable the platform WSI extension — reported
verbatim), hands it to `ImpellerContext.VulkanSwapchainCreateNew`, and per frame
does `AcquireNextSurfaceNew → DrawDisplayList → Present`. Two machine-verified
ownership facts shape the design (both found in a standalone console harness
that drives the raw swapchain chain against a throwaway window — internal
verification record, 2026-11-19; any Vulkan harness that creates a
`VkSurfaceKHR` and an `ImpellerVulkanSwapchain` reproduces them):

- **The swapchain consumes its `VkSurfaceKHR`**: `ImpellerVulkanSwapchain.Dispose`
  destroys the surface — calling `vkDestroySurfaceKHR` afterwards is a double
  destroy (heap corruption → `coreclr` fail-fast `0xC0000409`, no managed
  exception).
- **Resize = recreate both**: the swapchain API has no size query and no resize,
  and the old surface dies with the old swapchain, so a size change rebuilds the
  `VkSurfaceKHR` from the still-live window handle first, then the swapchain.
  A failed present also queues a rebuild (the chain is suspect).

The Vulkan context has no GLES-style thread affinity (impeller.h binds only the
GL context to its creation thread), so disposal is legitimate from any thread —
in deliberate contrast with the GL surface's cross-thread leak policy.

### Offscreen rendering and pixel readback

`RenderTargetBitmap` is real: `CreateDrawingContext` records a display list, and
`Save` / `Lock` / `CopyPixels` / `DrawImage(rtb, …)` **return actual pixels**
(`Platform/ImpellerOffscreenRenderer.cs`). The C SDK has no `ReadPixels`, so the
readback is done in GL instead: this package creates its own EGL display +
context (the same link the deep probe exercises), creates a texture + FBO, wraps
that FBO with `SurfaceCreateWrappedFBONew`, draws the display list, and calls
`glReadPixels`. Consequences worth knowing:

- it does **not** require a window to exist first, and it does not disturb the
  window's render thread (the offscreen context is private to the readback and
  serialised under a lock);
- it needs a working EGL: Windows → ANGLE (`av_libglesv2.dll`, preloaded by the
  selector), Linux → `libEGL.so.1`. Without EGL, `Save`/`Lock` throw a
  `NotSupportedException` naming the reason — never a black image, never a
  blank bitmap that looks "rendered";
- a `RenderTargetBitmap` with no drawing content also throws (pointed message),
  because returning an empty surface would look identical to a successful render;
- pixel order is converted top-down on the CPU (`ImpellerReadbackRows`, unit
  tested); the GL half is verified on real hardware (record below), and the
  layout is `PixelFormats.Rgba8888` + `AlphaFormat.Premul`;
- **recording bitmaps into an RTB needs no window** (2026-11-23, lane L29 /
  L13-F1): when the RTB has no injected/window context, `CreateDrawingContext`
  borrows the offscreen renderer's context and keeps its GL context current for
  the whole recording session — bitmap texture upload happens at DL record time
  and now lands on the same context that later renders the DL (textures are
  per-context). The borrow fails honestly (a diagnostic + the usual
  `RequireContext` error on bitmap draws) when EGL is unavailable; geometry and
  text recording never needed a context and are unaffected;
- **a runtime-NULL `glFenceSync` degrades to synchronous readback** (2026-11-23,
  lane L29 / L13-F3): machines where the fence symbols resolve but the call
  returns NULL (observed 2026-11-22+, an ANGLE degradation) no longer fail the
  whole `Save`/`Lock` path — the first failure is noted once, the conclusion is
  cached, and every subsequent readback goes through the byte-identical
  synchronous path (`ReadbackMode` reports `sync (fence-degraded)`).

### Real-machine verification record (2026-11-18 GL, 2026-11-19 Vulkan, 2026-12-20 12.2.1 re-record, 2026-12-21 Android Vulkan)

The Windows end-to-end runs are recorded, not claimed:

**Avalonia 12.2.1 re-record (2026-12-20)** — same Windows machine (AMD
Radeon APU, ANGLE/D3D11), after the repo-wide 12.2.1 upgrade:

- deep GL probe (`AVALONIA_IMPELLER_RENDERER=impeller DASHSTUDIO_RENDERER_PROBE=deep`):
  `probe-gl: context OK, surface OK, draw=True present=True gl=ANGLE (AMD,
  AMD Radeon(TM) Graphics (0x00001681) Direct3D11 vs_5_0 ps_5_0,
  D3D11-32.0.21030.2001)` → `decision: Impeller`, Win32 composition override
  applied. This is a real hidden probe window + wrapped FBO + draw + present
  under 12.2.1;
- **windowed first frame** (`DASHSTUDIO_IMPELLER_SAMPLE_SMOKE=1`, the sample
  auto-closes after printing):
  `window-opened: backend='Impeller'` →
  `probe: surface-gl: created (renderer=ANGLE (AMD, AMD Radeon(TM) Graphics …))`
  → `probe: frame-drawn: first frame drawn+presented (gl, 1290x930,
  scaling=1.5, yFlip=True)`; this is the 12.2.1 replacement for the 12.1.x
  windowed record below;
- product offscreen path with asserted pixels: `R5OffscreenReadbackTests`
  (Lock/Save/Layer readback) + `FixTests` (geometry clip, fence-degraded
  sync pixels, headless RTB bitmap upload) **12/12 pass** on the same
  machine, after the test host began preloading ANGLE from
  `runtimes/<rid>/native/` (without it the system EGL has a broken GLES
  proc table on this machine — see CHANGELOG 0.2.0);

**Vulkan (2026-11-19)** — `DASHSTUDIO_RENDERER=impeller DASHSTUDIO_RENDERER_PROBE=vkdeep
DASHSTUDIO_RENDERER_SMOKE=1`:

- the probe ladder runs the full Vulkan chain on the machine:
  `probe-vk: context OK (1 device(s), first: 'AMD Radeon(TM) Graphics' (api=1.4.315))`,
  `probe-vk: context OK, surface OK, swapchain OK, draw=True, present=True`,
  `decision: Impeller (vulkan)`,
  `presentation: vulkan selected → Win32 composition & X11 rendering-mode GL prerequisites skipped`;
- the main window + a popup present through the swapchain:
  `frame-drawn: first frame drawn+presented (vulkan, 3840x2088, …, yFlip=False)`
  (`yFlip=False` — Vulkan swapchains are top-down, no flip wrapper);
- `tools/shots/imp-vulkan-win.png` — the matching full-app screenshot (229
  distinct colors — real UI, real text);
- the swapchain chain (context → surface → swapchain → acquire → draw →
  present → dispose → resize-rebuild with a fresh surface from the same HWND)
  was additionally verified standalone in a console harness before wiring
  (that is also where the two ownership facts above were found — the naive
  teardown fail-fasts the process).

**GL fallback (2026-11-19 re-verification)** — same machine,
`DASHSTUDIO_RENDERER_PROBE=glonly`: the ladder skips Vulkan, the GL probe passes
(`gl=ANGLE (AMD Radeon …)`), frames draw+present
(`frame-drawn … (gl, 3840x2088, …, yFlip=True)`), and the GL-fallback app
screenshot is `tools/shots/imp-gl-fallback-win.png` (taken with the window
restored — see the known issue below).

**Android Vulkan (2026-12-21)** — standalone probe `samples/Impeller.Android.Probe`
(package `com.avaloniatest.impellerprobe`, no DashStudio project references),
installed on OPD2413 (OnePlus Pad 2 Pro; Android 16; Adreno 830; Vulkan
1.3.284; driver 0800.74), `AVALONIA_IMPELLER_RENDERER=impeller` +
`AVALONIA_IMPELLER_VULKAN=1`:

- **Before the gate**: every install produced
  `AdrenoVK: Shader compilation failed for shaderType: 0` for the default
  Impeller pipeline set (14–34 failures per run, labels such as `RrectBlur`,
  `PorterDuffBlend`, `VerticesUber1/2`, `Gaussian`), followed by SIGABRT/SIGSEGV
  in a worker thread. The embedded shader archive's 57 SPIR-V modules pass
  `spirv-val` 57/57, and the same `imp_solid_fill`/`imp_rrect_blur` modules
  compile in a standalone Vulkan pipeline on the device — so the shaders and
  driver are not the problem.
- **Fix — `ImpellerVulkanPipelineGate`**: the shared `VkPipelineCache` is a
  host-synchronized object, and Impeller's async compile queue calls
  `vkCreateGraphicsPipelines` on it from several workers without serialization.
  The managed `vkGetInstanceProcAddr` delegate now returns a serializing shim
  for that one entry point (Android only, default on;
  `AVALONIA_IMPELLER_VK_PIPELINE_GATE=0` restores the old behavior). Probe
  lines: `[ImpellerVk] Android Vulkan pipeline-creation gate active …`,
  `[ImpellerVk] serialized vkCreateGraphicsPipelines(1) → 0`, and
  **zero** `Could not create graphics pipeline` failures in every gated run.
- **Fix — `ImpellerDrawingContextImpl.CountDraw`**: the probe exposed an
  accidental self-recursive diagnostic method (`CountDraw()` called itself),
  which surfaced as `System.StackOverflowException` → SIGSEGV after the
  pipeline fix. It now increments `DebugOpsThisContext` and the process-wide
  `DebugDrawOps` once. (The Impeller test suite is 743 passed / 0 failed /
  41 skipped after the change.)
- **Presentation verified**: `surface-vk: created (Android, SurfaceView …,
  built for 2400x3392, first: 'Adreno (TM) 830' (api=1.3.284))`,
  `frame-vk: first present returned 1`, `frame-drawn: first frame
  drawn+presented (vulkan, 2400x3392, scaling=2.625, yFlip=False, drawOps=8)`,
  and the process stays alive past the 8 s probe dump.
- **Full scene verified after the swapchain-extent fix**: the native draw
  state was `vkCmdSetViewport [0x1 1x-1]` / `vkCmdSetScissor [0x0 1x1]` — only
  a uniform fill survived. Root cause: NImpeller's interop C API
  `ImpellerVulkanSwapchainCreateNew` passes `ISize::MakeWH(1, 1)` to
  `SwapchainVK::Create`, and Android compiles out `KHRSwapchainVK`'s
  surface-size recovery (`#if !FML_OS_ANDROID`), so every window pass stayed
  1×1. `ImpellerAndroidVulkanSwapchainSize` (Android only, layout-checked,
  disabled with `DASHSTUDIO_IMPELLER_VULKAN_SWAPCHAIN_SIZE_FIX=0`) writes the
  compositor extent into the version-pinned `KHRSwapchainVK`; the next
  `AcquireNextDrawable` sees the mismatch, recreates the KHR chain at
  2400×3392, and the recursive acquire succeeds. Probe evidence after the fix:
  `vkCmdSetViewport first=0 count=1 [0x3392 2400x-3392]` and
  `vkCmdSetScissor first=0 count=1 [0x0 2400x3392]` (the negative height is
  Impeller's top-down Vulkan convention), plus the on-screen screenshot with
  the purple background, yellow rectangle, green ellipse and
  `IMPELLER VULKAN PROBE 你好` text. `DrawDisplayList` returns success and
  `first present returned 1` on the same frame. Android Vulkan stays opt-in
  until NImpeller exposes a surface-size C API; GLES remains the verified
  default. Upstream issue:
  [AvaloniaUI/Avalonia.NImpeller#29](https://github.com/AvaloniaUI/Avalonia.NImpeller/issues/29).

The original GL verification (2026-11-18, AMD Radeon/D3D11 via ANGLE) is the
baseline for the fallback path:

- `%APPDATA%/DashStudio/logs/plugins.log`, `[renderer-smoke]` line:
  `backend='Impeller' requested='impeller' activated=True firstFrameMs=…`
  with `probe-gl: context OK, surface OK, draw=True present=True gl=ANGLE
  (AMD Radeon … Direct3D11 …)` — the full probe ladder with timings, several
  runs on 2026-11-18.
- `tools/shots/renderer-impeller.png` — the matching full-app screenshot.
- `window-target-created` diagnostic markers for the wrapped-FBO render target.

**Offscreen readback (R5, 2026-11-18)** was verified on the same machine with a
standalone harness (a console app referencing this project, with ANGLE's
`av_libglesv2.dll` in `runtimes/win-x64/native/`): a 32×32 `RenderTargetBitmap`,
cleared transparent, with a red rectangle at (8,8,16,16) and a lime rectangle at
(0,0,4,4), produced via `Lock()`:

```
CENTER     rgba=(255,0,0,255)   (expect 255,0,0,255)   ← the red rect, at the right row
TOPLEFT    rgba=(0,255,0,255)   (expect 0,255,0,255)   ← the lime rect is top-left ⇒ row order correct
BOTTOMLEFT rgba=(0,0,0,0)       (expect 0,0,0,0)       ← nothing was drawn there
PNG bytes=113                                          ← Save() produced a real PNG
```

That run is what pins the row-order convention (glReadPixels is bottom-up,
`ILockedFramebuffer` is top-down): the lime square at the top-left can only be
there if the flip is right.

The `firstFrameMs` values from those runs (4329–18047 ms depending on machine
load and whether the deep probe was cached) are what motivated the probe
context removal, the probe cache and the `(+Nms)` ProbeLog timing described
under "Capability probes".

### Windows notes (what made it actually work)

1. **ANGLE preload (GL fallback only)**: the ANGLE combined library
   (`av_libglesv2.dll`) exports `EGL_GetProcAddress` (NOT `eglGetProcAddress`)
   and name-probing does not resolve the `runtimes/<rid>/native` deps layout at
   runtime. The selector preloads it from the explicit runtimes path — **only
   when the GL ladder runs** (the Vulkan path needs no ANGLE) — which also makes
   Avalonia.Win32's own by-name P/Invoke bind to the same module.
2. **Composition mode override (GL fallback only)**: Avalonia 12.x's default
   WinUI-composited window exposes only `WinUiCompositedWindowSurface` (Skia's
   private D3D interop) — no `IGlPlatformSurface`. The library applies
   `Win32PlatformOptions.CompositionMode = [LowLatencyDxgiSwapChain,
   RedirectionSurface]` itself (`ImpellerWin32Composition`, reflection-based,
   applied from `UseImpeller()` **only when the selected presentation kind is
   `Gl`** — a DXGI composition swapchain and a Vulkan swapchain would fight over
   the same HWND), and the window then exposes a DXGI-swapchain GL surface that
   the GL path wraps. The host app may apply the same override; applying it
   twice with the same value is harmless, but under Vulkan presentation it must
   be skipped (the library skips it; a host-side copy has to follow the same
   rule — see `ImpellerBackendDiagnostics.SelectedPresentationKind`).
3. **Known issue (observed 2026-11-19, machine-side, GL path)**: a MAXIMIZED
   window on the test machine (AMD Radeon, 2560×1440 @150%) presented black
   through the ANGLE/DXGI path while the same session's popup rendered fine and
   a restored (non-maximized) main window rendered fine
   (`tools/shots/imp-gl-fallback-win.png`); Skia's maximized window and the
   Vulkan path's maximized window render fine. The GL presentation code is
   byte-identical to the 2026-11-18 verified state (the Vulkan lane's refactor
   touched only the shared orchestration's types), so this is a driver/DWM-state
   interaction with large ANGLE surfaces, not an Impeller code path change —
   recorded here because it affects the GL fallback, not the Vulkan lane.

### Drawing-core status (2026-11-18, after the four follow-up lanes)

The gaps listed in the first integration batch have been closed lane by lane;
what remains is bounded by the C SDK surface (details in the per-file headers):

- **Effects pipeline reachable** (`IDrawingContextImplWithEffects` declared):
  Blur, DropShadow (nested display-list replay), BoxShadows (Skia line-by-line
  mirror incl. inset), dashed strokes (segmented DashWalker fallback),
  PushOpacityMask/PopOpacityMask, algebraic/full-opacity dual paths, conical
  gradients — each with contract tests (`R1EffectAndDrawContractTests`).
- **RenderParity lane (2026-11-21)** — Skia-parity sweep, 11 items: radial
  gradients gained anisotropy-correct radii (Skia's `radius = RadiusX` plus a
  y-scale local matrix; the old `max(rx,ry)` circle doubled the gradient's
  extent) and **focal points** (`GradientOrigin` ≠ center maps to a two-point
  conical `(focal,0)→(center,rx)` via `CreateConicalGradientNew` — the
  previous "C API has no focal entry" claim was a misreading of NImpeller
  3.50.0.1); gradient opacity now lands **exactly once** (the whole
  `brush.Opacity × accumulated` product is baked into the stop alphas and the
  paint stays fully-opaque white — correct whichever way the engine treats
  paint alpha; covers fills, dashed gradient strokes and gradient text);
  `GradientOrigin` joined the gradient content fingerprint (a changed focal
  point now rebuilds the cached paragraph); `DrawGeometry` /
  `FillContains` follow Skia's FillPath/StrokePath split
  (unfilled figures are no longer filled or hit-tested);
  `PushGeometryClip` emulates the clip with a double-layer `SaveLayer` +
  `DstIn` path mask (2026-11-23, lane L29 / L13-F2) because impeller 3.50's
  native `ClipPath` degenerates **any** path to its bounding box (measured for
  cubic/quadratic ovals, pure polylines and native `AddOval` alike — upstream
  report material in `docs/audits/2026-11-23-L29-impeller-fixes.md`); the mask
  matches Skia's `ClipPath(FillPath, antialias: true)` semantics, with the
  known approximation that non-SourceOver bitmap blending inside a geometry
  clip composites against the layer rather than the backdrop (same class of
  limitation as `PushOpacityMask`);
  `DrawGlyphRun` with a null foreground draws nothing (was: black);
  `PushTextOptions` got its `MergeWith` state machine (was a no-op that
  swallowed outer explicit values); degenerate geometries (empty/negative
  rects, empty figures, zero-length lines) are deterministic no-ops that never
  build a native path; cross-backend geometries fail with an honest NSE (was:
  `InvalidCast` into the render loop); and color-font (emoji) fidelity is an
  explicitly declared engine delegation — a one-time `color-font-boundary`
  ProbeLog note fires when the resolved face really carries
  COLR/CBDT/sbix/SVG. Contract tests: `RenderParity*` (three files, pure CPU);
  details: `docs/audit/2026-11-21/impeller-lane-render-report.md`.
- **Bitmaps**: per-`(bitmap, context)` texture cache with lifetime-event
  eviction (`ImpellerTextureCache` + `ImpellerContextLifetime.ContextDisposing`);
  full WriteableBitmap path (source-format framebuffer → version bump → lazy
  reupload), with `Format`/`AlphaFormat` now reporting the **source** layout so
  they can never disagree with `Lock()`; PNG-only lossless encoder;
  premultiplied-space resampler (interpolates in premultiplied space, so
  semi-transparent edges do not darken).
- **Text**: Impeller paragraph-stack shaping adapter with letter-spacing / tab
  / RTL cluster ordering. **Cluster advances come from each cluster's own glyph
  width** — `GetGraphemeClusterBounds` returns *cluster-local* coordinates (every
  cluster on a line reports the same X: the first glyph's left bearing), so
  neighbour-delta arithmetic yields 0 and a line-right fallback would charge the
  whole line width to the last character (fixed 2026-11-18; regression-tested).
  Ligature glyphs degrade to the cluster's first codepoint cmap mapping
  (documented distortion — the C SDK exposes no glyph ids); no HarfBuzz access
  (the C API has no shaping entry beyond paragraphs). **Gradient-filled text
  works** (2026-11-19): linear/radial/conic foreground brushes bake an
  `ImpellerColorSource` into the cached paragraph's foreground paint, with
  Skia-parity bounds (baseline-origin-translated) and a content-fingerprint
  cache key — pixel-verified offscreen (`ImpellerGradientTextTests`); empty-stop
  gradients fall back to the representative color. **ImageBrush foregrounds map
  the same way when a GPU context exists** (lane A-4, 2026-11-20, bitmap identity
  + version in the fingerprint); pure-DL recording paths (no window yet) degrade
  to black with a one-time diagnostic. Details:
  `docs/IMPELLER_GRADIENT_TEXT.md`.
- **Honest boundaries that remain**: PNG-only decoding for file/stream loads
  (JPEG etc. are rejected by name; wire `BitmapHooks.StreamBitmapLoader` to
  bring your own decoder), no path boolean ops, no glyph-outline geometry, no
  region clipping. The selector still defaults to Skia.

- **Windows: Vulkan presentation has an idle CPU regression → GL is the default.**
  Measured 2026-11-19 on a 16-core Windows box: **673 ms CPU per second while
  idle** (Skia 15.6, GLES 9.0) and 1461 ms/s under pointer-driven load. A
  `dotnet-trace` top-N puts the managed call sites at 0.05 %, i.e. the spin is
  inside NImpeller's prebuilt `renderer/backend/vulkan/fence_waiter_vk.cc`
  (+ absl spinlock) — third-party, not fixable in this repository. GLES and
  Skia do not exhibit it. Consequently **the Windows default ladder order is
  GL first**; Vulkan needs an explicit opt-in
  (`DASHSTUDIO_IMPELLER_VULKAN=1` or `DASHSTUDIO_RENDERER_PROBE=vkdeep`).
  Windows is GL-first (the Android default is GLES and Linux keeps Vulkan first).
  Flip the default back once upstream fixes the fence waiter.
- **Windows: impeller-GL can render black when maximized.** Observed
  2026-11-19 (restored size is fine; Skia and Vulkan are fine maximized).
  Suspected Driver/DWM interaction with large ANGLE surfaces. Not a regression
  from the Vulkan batch; tracked for the GL path.
- **Offscreen vs windowed performance are two different things.** Offscreen
  (`RenderTargetBitmap` / thumbnails / export) pays a per-frame
  `glReadPixels` + CPU row-flip (4 MB at 1280x800, scaling linearly with
  pixels) — measured 2026-11-19: record-only 0.002 ms, +GPU raster 0.015 ms,
  +readback **2.894 ms** (99.5 % of the cost, at 0 draws). The **windowed**
  path has no readback (the display list goes straight to the swapchain) and
  is fast: GLES 0.80 ms/frame with 9 ms CPU per second idle. Never compare an
  offscreen Impeller number against a CPU rasteriser's and call it an engine
  gap. The full three-stage decomposition behind these numbers: at 0 draws the
  GPU raster step costs 0.011–0.015 ms regardless of resolution while the
  readback scales linearly with pixels (0.72 → 2.89 → 7.48 ms across
  0.26 → 1.02 → 2.30 Mpx) — the memcpy-plus-sync signature, not a raster
  signature; at 1000 draws the engine's fragment work (~2.8 ms, resolution-
  independent) appears on top while the readback cost stays constant.
- **Rasterisation cost, not correctness:** Impeller rasterises ~1.5-1.6× slower
  than Skia's tuned CPU rasteriser at high draw counts offscreen (same-batch
  measurement, 2026-11-19 — internal verification record; both the offscreen
  micro-benchmark and the windowed frame numbers above come from that batch).
  Frame pacing on the real window is comparable; the gap is fragment work in
  the engine.

## Known boundaries

- **Offscreen readback needs EGL.** `RenderTargetBitmap` pixels come from a
  private EGL context created for the readback (see "Offscreen rendering and
  pixel readback"). With no working EGL (or no `impeller` native library) it
  throws a `NotSupportedException` naming the reason instead of returning a
  black image. **Reading back the window framebuffer itself is not exposed** —
  there is no public API for that in this package.
- GLES contexts are single-thread (impeller.h); every member of the platform
  classes is render-thread-only.
- The window GL path renders through Avalonia's session per frame — MSAA
  resolve and buffer swap are Avalonia's, state preservation around Impeller
  draws is not guaranteed (impeller.h warns it clobbers GL state).
- Effect/blend coverage is bounded by the Impeller C API surface; see the
  drawing-core half for the per-API mapping tables.
- **First-frame latency.** The eager probe context is gone (B-8, 2026-11-18:
  `new ImpellerRenderInterface()` no longer builds a backend-mismatched probe
  context at activation) and the probe cache skips repeated deep probes; the
  remaining bulk is each window's Impeller context creation (pipeline-library
  warmup, whole seconds on first use). `ImpellerBackendDiagnostics.ProbeLog`
  appends a `(+Nms)` delta to every entry — read the log as a timeline to
  localize where startup time goes.
- **Bitmap decoding is PNG-only, in-library (P0-1, 2026-11-18).**
  `Bitmap(Stream)` / `Bitmap(path)` / `Bitmap.DecodeToWidth(...)` go through
  `ImpellerPngDecoder` — a dependency-free PNG decoder (gray / RGB / gray-alpha /
  RGBA at 8 and 16 bit; palette at 1/2/4/8 bit with tRNS; all five row filters;
  non-interlaced). It rejects **Adam7 interlace** and every non-PNG format
  (JPEG/BMP/GIF/WebP) with a pointed exception; it never returns a blank image.
  `gAMA`/`iCCP`/`sRGB`/`pHYs` are not applied (DPI is reported as 96, same as
  Skia). For anything else, decode yourself and feed
  `new Bitmap(PixelFormat, AlphaFormat, ptr, size, dpi, stride)` or
  `new WriteableBitmap(...)` — both work, including Bgra8888 / Rgb32 / Rgb565 /
  Bgr24 / Rgb24 sources (converted to premultiplied RGBA8888 before upload;
  `IsSupportedBitmapPixelFormat` reports exactly that set).
- **Shaping is paragraph-only.** There is no standalone HarfBuzz entry in the C
  SDK and no glyph-id advance out of it. Consequences worth knowing before you
  file a bug: `FontFeatures` cannot be forwarded (no font-feature setter on
  `ImpellerParagraphStyle`); glyph offsets are always 0; contextual/ligature
  forms fall back to the cluster's first codepoint cmap mapping.

## Troubleshooting

Everything below is read from three places (all thread-safe, all populated by
the selector/presentation code itself):

- `ImpellerBackendDiagnostics.Describe()` — the one-line state for a status
  bar or a bug report;
- `ImpellerBackendDiagnostics.FallbackReason` — why an Impeller request was
  downgraded to Skia (null when Impeller is active);
- `ImpellerBackendDiagnostics.ProbeLog` — the chronological ladder; entries
  read `step: result (+Nms)` where the delta is measured **since the previous
  entry**, so the log doubles as a startup timeline. Exact repeats collapse in
  place as `step: result [×N]` (a per-frame retry loop must not drown the
  log) and the log is hard-capped at 4096 entries.

### What `Describe()` can say, and what each state means

| Output | Meaning |
| --- | --- |
| `undecided` | no selector ran in this process |
| `Skia` | no impeller request (default), or `skia` requested explicitly |
| `Skia (Impeller fallback: …)` | impeller was requested; the probe ladder failed at the step named after the colon — that text is the actionable reason. Since the L12 lane this state ALSO covers the armed runtime fallback: `UseImpellerRuntimeFallback()` caught a throwing render-core factory during `AppBuilder.Setup` and restored Skia in-process; the matching `runtime-fallback:` `ProbeLog` lines tell the two apart (probe-ladder fallbacks never reach the initializer) |
| `Impeller (pending activation)` | selected, but the rendering subsystem has not initialized yet |
| `Impeller` | selected, activated, window presentation healthy so far |
| `Impeller (selected but window failed: …)` | selected and activated, but at least one window failed to present AFTER activation. The state is sticky (first failure wins) by design — read the reason and the tail of `ProbeLog` for the per-frame retry |

### Symptom → first thing to read

| Symptom | Read | Typical findings |
| --- | --- | --- |
| App silently stays on Skia although I requested impeller | `FallbackReason`, then `ProbeLog` from the top | `request: unknown value '…'` (typo); `native: FAILED to load — tried: …` (native library not deployed); `integration: missing` (render core not registered before `Decide()`); a `probe-vk`/`probe-gl` failure line (driver/ICD problem — see per-platform notes below) |
| Window opens black / blank but the app is alive | `Describe()` | `Impeller (selected but window failed: …)` → the reason names the missing piece (e.g. no `IGlPlatformSurface` on the window); on Windows GL also see the maximized-window known issue below |
| Startup takes seconds before the first frame | `ProbeLog` as a timeline (`+Nms` deltas) | Cold deep probe + first-window Impeller context warmup (pipeline-library precompile) dominate; a warm probe cache (`probe-vk/gl: cached PASS from …`) removes the probe half. `…_PROBE=fast` skips deep probes entirely at the cost of not verifying the machine |
| Impeller worked yesterday, fell back today | `probe-cache:` entries | The 7-day TTL expired, the native stack changed (environment key mismatch re-probes), or a window failure deleted the cache (`invalidated (environment changed under a cached pass)`) — all by design; the next explicit request re-probes |
| Windows: Vulkan selected, machine burns a whole core while idle | `probe-vk` entries | Known NImpeller `fence_waiter_vk` spin (upstream); this is why **GL is the Windows default** and Vulkan is opt-in. If you opted in deliberately, that cost is the trade |
| A `RenderTargetBitmap` `Save`/`Lock` failed once — is a retry safe, or will it hand me garbage? | retry the call; read the failure text | Retry semantics (robustness lane R-3): a readback that failed (fence `WAIT_FAILED`, map failure, or the hard-cap below) **can never complete as success afterwards** — the failed ticket is reported with a "Destination was never filled" reason and dropped, and the retried `Save` does a full re-render (readback count +1). An all-zero "black" image returned as success is exactly the outcome this state machine exists to make impossible |
| GPU lost / driver reset (TDR, eGPU unplug, VM snapshot resume) — does `Save`/`Lock` hang forever? | it throws after ~60 s; read the exception text | Fence hard cap (robustness lane R-6): instead of waiting forever on a fence a dead device will never signal, the readback path caps the wait at ~60 s (`FenceHardCapSlices` = 60,000 × 1 ms slices — far above llvmpipe's worst sane case) and then throws a named exception ("the command stream of this context has stalled — device lost / driver reset suspected"); it never returns unfinished DMA as pixels. **There is no in-process hot-switch back to Skia after device loss** — the honest state is "window stops drawing + `Describe()` says window failed"; actually falling back to Skia means restarting the process with the env switch `skia`/unset |
| Loading a large PNG throws a `NotSupportedException` naming a pixel count | the exception text names the cap and the override | Decode cap (robustness lane R-9): the message reads `PNG {width}x{height} = {pixels} exceeds the decode cap {max} (default 134,217,728; DASHSTUDIO_IMPELLER_MAX_DECODE_PIXELS adjusts it)` — checked at IHDR parse, before any allocation, so a few-KB malicious/corrupt header (e.g. 32768×32768) cannot drive GB-scale allocations that end in an OOM instead of a named refusal. Raise the variable (or set `≤0` = unlimited) only if you genuinely need poster-scale images |
| App runs on Skia although impeller was requested and every probe passed | `runtime-fallback:` lines in `ProbeLog` | the armed runtime fallback (L12): the render-core factory threw during `AppBuilder.Setup` — the machine changed under the selection-time probe (driver hot-swap, corrupted native library). Skia's subsystem was restored in-process and startup continued; the reason names the exception. Without `UseImpellerRuntimeFallback()` this same failure crashes startup loudly instead — that is the documented opt-in trade |

### Per-platform failure notes

- **Windows (Vulkan opt-in)**: `probe-vk: skipped on Windows by default …` is
  *not* a failure — it is the documented default ladder (GL first; Vulkan
  needs `DASHSTUDIO_IMPELLER_VULKAN=1` or `DASHSTUDIO_RENDERER_PROBE=vkdeep`).
  A failing Vulkan ICD you did not ask for is irrelevant; a failing one you
  DID ask for prints its own `probe-vk: failed — falling through to the GL
  ladder (…)` line. A machine with a broken Vulkan ICD that must reach GL can
  skip the ladder outright with `DASHSTUDIO_RENDERER_PROBE=glonly`.
- **Windows (GL)**: `angle: not found — GL window path will report no
  IGlPlatformSurface` means ANGLE's `av_libglesv2.dll` is not next to the app
  (it ships inside `NImpeller.Native`'s `runtimes/<rid>/native/`; the library
  preloads it from there — a trimmed/self-contained publish that drops the
  runtimes folder is the usual culprit). A GL deep-probe failure line names
  the EGL step that failed.
- **Linux X11/XWayland**: GL needs the system `libEGL.so.1`; the Vulkan ladder
  needs a Vulkan loader (`libvulkan.so.1`) plus a working ICD. The native
  engine library is `libimpeller.so` (the `lib` prefix is a packaging fact of
  NImpeller.Native — the by-name probe tries it first). Wayland *sessions*
  are fine (windows are XWayland XIDs); native-Wayland windows do not exist
  in Avalonia 12.2.1.
- **macOS (MoltenVK route, probe-gated)**: the fallback text lists the
  machine-actionable rung first — typically the MoltenVK loader
  (`libvulkan.1.dylib` / `libMoltenVK.dylib`) is not installed, or the
  Impeller `VkInstance` did not enable `VK_EXT_metal_surface`
  (`vkCreateMetalSurfaceEXT` resolved to NULL). Install the Vulkan SDK /
  MoltenVK and re-run with `DASHSTUDIO_RENDERER_PROBE=vkdeep`; if the
  extension fact fails, the route is over on that engine build and the honest
  answer stays Skia (the GL ladder has no macOS bridge either — its reason is
  appended for context). **This route is implemented but not real-machine
  verified** (see the platform matrix).
- **Any platform — stale probe cache**: the cache file is
  `%LOCALAPPDATA%/Avalonia.Impeller/probe-cache.txt` (Windows) or
  `~/.local/share/Avalonia.Impeller/probe-cache.txt` (Linux); delete it or
  set `DASHSTUDIO_RENDERER_PROBE=deep` to force a full re-probe. Only PASSes
  are ever cached, so a stale file can cause an unexpected *success-then-
  window-failure*, which the window-failure path then invalidates — the state
  is self-correcting across restarts.

### Diagnostic-string glossary (recurring `ProbeLog` steps)

| Step | What it reports |
| --- | --- |
| `request` | what the selector was asked for and through which variable (`unset → default skia`, `skia (explicit)`, `unknown value '…' → skia`, `impeller (via AVALONIA_IMPELLER_RENDERER|DASHSTUDIO_RENDERER)`) |
| `native` | native `impeller`/`libimpeller` library load (by name or from `runtimes/<rid>/native/`), with every path tried on failure; on success the line carries `nimpeller=<bindings version>` (the first fact every upstream bug report asks for — see `ImpellerBackendDiagnostics.NimpellerBindingsVersion`) |
| `integration` | render core registration (`ImpellerBackendDiagnostics.RegisterIntegration`) |
| `platform` / `platform-vk` | the GL / Vulkan platform-matrix answer for this machine (window system + path or reason) |
| `probe-vk` / `probe-gl` | deep-probe outcome: `context OK, surface OK, draw=True present=True …` on success; the failing rung on failure; `cached PASS from …` when the 7-day cache skips it; `skipped …` lines are policy, not errors |
| `angle` | Windows ANGLE preload outcome (GL ladder only) |
| `probe-cache` | PASS recorded / cache read / invalidation events |
| `decision` | the final pick, e.g. `Impeller (vulkan)` or `Skia ← <reason>` |
| `presentation` | which prerequisites were applied/skipped for the selected kind (Win32 composition override, X11 rendering mode) |
| `surface-gl` / `surface-vk` / `frame-drawn` / `window-target-created` | per-window presentation events after activation (`frame-drawn … (gl|vulkan, WxH, …, yFlip=…)`) |
| `mac-metal-layer` | macOS: which CAMetalLayer attach strategy was used (lane B; only reachable on macOS) |

### Packaging form

`dotnet pack src/Avalonia.Impeller -o <dir>` produces `Avalonia.Impeller.0.2.1`
(`IsPackable=true`, MITNC-1.0 via an embedded `LICENSE` file, README embedded,
`IncludeSymbols` → `.snupkg`). The package is a **library**, not an app: it
carries `lib/net10.0` + the XML docs + `README.md` + `LICENSE` +
`CHANGELOG.md`. Dependency versions are pinned to the contract the code was
verified against: **Avalonia 12.2.1 exactly** (the rendering contract is
pinned member-by-member at 12.2.1, so a range would be a false promise) and
`NImpeller [3.50.0.5, 3.51.0)` — the C-SDK member surface is likewise not
something this library can promise across versions.
Consuming it is enough to *use* the backend; you only need the lib-HintPath
compile trick (below) if you intend to *implement* Avalonia's rendering
contracts yourself.

The nuspec carries `RepositoryUrl` = https://github.com/Prologued/Avalonia.Impeller.
The SDK also records the public repository commit in `repository/@commit`; the
URL and commit identify the published source, not a local working copy.

## Upstream alignment status (2026-11-21)

What "upstream" is, precisely: [AvaloniaUI/Avalonia.NImpeller](https://github.com/AvaloniaUI/Avalonia.NImpeller)
is **bindings only** — impeller.h is the single source of truth, InteropGen
(CppAst) generates the P/Invoke layer plus ~90 % of the managed classes
(`FooHandle` SafeHandle + `Foo` wrapper, `New`-suffixed factories, `*Retain`
refcounting, no object tracking), tests run on Mesa llvmpipe, and native
binaries come from the Flutter nightly feed (`impeller_sdk.zip`). **There is
no upstream Avalonia backend** — no selector, no AppBuilder surface, no
presentation layer. This package is that missing half, so the alignment
contract below is about naming/diagnostics/issue terminology, not about
copying an API that does not exist.

### Aligned with upstream (audited 2026-11-21)

| Surface | Upstream reference | Our state |
| --- | --- | --- |
| Context-kind naming | impeller.h `ImpellerContextCreateVulkanNew` / `…OpenGLESNew` / `…MetalNew` | `ImpellerContextBackend` mirrors the three exactly (`Vulkan`/`OpenGLES`/`Metal` + managed `None`); pinned by `UpstreamPublicSurfaceTests` |
| Handle/factory usage | NImpeller `Foo`/`FooHandle`, `New` factories, `*Retain` | the drawing core uses `ImpellerDisplayListBuilder.New`, `SurfaceCreateWrappedFBONew`, `CreateVulkanNew`, `CreateMetalNew` etc. verbatim |
| Version pinning | impeller.h has **no stability guarantee** | NImpeller `[3.50.0.5, 3.51.0)` + Flutter engine commit recorded; `NimpellerApiDumpTests` pins the C-SDK member surface |
| Issue #7 terminology | "Vulkan render mem leak in windows", `fence_waiter_vk.cc` spin | same root cause measured here (673 ms CPU/s idle); Windows ladder is GL-first, Vulkan opt-in, diagnostics name `fence_waiter_vk` verbatim; our measurement comment lives on the issue |
| #22886 terminology | `IMetalPlatformSurfaceRenderingSession.Drawable`, `ImpellerSurfaceCreateWrappedMetalDrawableNew` | lane B implements the issue's "alternative 1" (self-attached `CAMetalLayer` + MoltenVK); the migration path to the clean fix (`session.Drawable` → `SurfaceCreateWrappedMetalDrawableNew`) is one function once the issue lands |
| Bug-report hygiene | upstream reports ask "which engine build" | the `native:` probe entry now carries `nimpeller=<version>`; `ImpellerBackendDiagnostics.NimpellerBindingsVersion` exposes it for status bars |
| Community env naming | `AVALONIA_*` convention | every switch has an `AVALONIA_IMPELLER_*` alias read first (`RENDERER`/`PROBE`/`VULKAN`), legacy `DASHSTUDIO_*` fully supported |

### Known differences (deliberate, with reasons)

| Difference | Why it stays |
| --- | --- |
| `UseImpeller` / `UseSkiaOrImpeller` method names | no upstream backend API exists to collide with; the names follow Avalonia's own `UseSkia` convention — ours to keep stable for the community |
| `ImpellerBackendKind` (`Gl`/`Vulkan`) vs `ImpellerContextBackend` (`Vulkan`/`OpenGLES`/`Metal`) | two different questions: *how a selected backend presents to a window* vs *which C-API context factory*. Same names would lie about one of them |
| Chinese in code comments, English in diagnostics | comments are repository-internal; every string that can reach a community bug report (`ProbeLog`, `FallbackReason`, `Describe()`, `ImpellerContextFactory` reports) is English — `ImpellerContextFactory` was translated in this pass |
| Diagnostics timeline (`step: result (+Nms)`, dedup, 4096 cap) | no upstream equivalent; kept because upstream issues need exactly this evidence (the #7 measurement came out of it) |

### Give-back plan (PR split)

1. **PR 1 — evidence, zero code**: the #7 measurement comment and the two
   swapchain ownership facts are posted on
   [Avalonia.NImpeller#7](https://github.com/AvaloniaUI/Avalonia.NImpeller/issues/7).
   Status 2026-12-22: a status update was posted; the upstream fence-waiter
   fix has not landed, so the Windows ladder remains GL-first and Vulkan
   opt-in. Flip the ladder back the same day the fix is verified here.
2. **PR 2 — Avalonia#22886** (`IMetalPlatformSurfaceRenderingSession.Drawable`
   + Cocoa implementation): proposal posted 2026-11-19; an implementation
   note was added 2026-12-22 and the current shim is documented in
   [`docs/MACOS_METAL_SEAM_NOTES.md`](docs/MACOS_METAL_SEAM_NOTES.md). Code
   remains gated until the public API is accepted; then replace the
   self-attached-layer workaround with `session.Drawable` and delete the ObjC
   shim.
3. **PR 3 — llvmpipe CI path (landed 2026-12-22)**: the `ubuntu-llvmpipe`
   job installs Mesa llvmpipe and Xvfb (software GL, no GPU) and runs the
   native GLES/EGL pixel tests with the Linux gate opened. It asserts from the
   TRX result that `FixTests.RtbHeadless_DrawBitmap_ReadsBackRealPixels` and
   `R5OffscreenReadbackTests.Readback_ReturnsTheDrawnColor` **passed**, not
   skipped; helper tests that need GL fences/PBOs still skip with a reason on
   llvmpipe. The separate `ubuntu-test` job remains the fast CPU/contract gate.
4. **PR 4 — ref-assembly sentinel documentation (landed 2026-12-22)**: the
   complete `ExcludeAssets="compile"` + lib-HintPath scheme, its verification
   steps, and the proposed upstream contract surface are in
   [`docs/REF_ASSEMBLY_SENTINEL.md`](docs/REF_ASSEMBLY_SENTINEL.md). The status
   ledger for all five give-back items is
   [`docs/UPSTREAM_GIVEBACK_STATUS.md`](docs/UPSTREAM_GIVEBACK_STATUS.md).
5. **PR 5 — this backend itself**: the public source repository now exists;
   the selector/probe/diagnostics half (managed, no SDK involvement) is
   separable from the drawing core and the upstream-experiment outline is in
   [`docs/UPSTREAM_EXPERIMENT_PROPOSAL.md`](docs/UPSTREAM_EXPERIMENT_PROPOSAL.md).
   Status 2026-12-24: the proposal is posted as Avalonia Discussion
   [#23334](https://github.com/AvaloniaUI/Avalonia/discussions/23334) and is
   waiting for a maintainer answer on ownership. The README's "ours vs the
   SDK's" table is the cut line.


This backend exists because the official Avalonia–Flutter Impeller experiment
(announced 2025-11-07 with Google's Flutter team) ships bindings
([NImpeller](https://github.com/AvaloniaUI/Avalonia.NImpeller)) but no complete,
community-reusable Avalonia backend source. The pieces below are what this
repository had to build around; each maps to an upstream gap worth tracking:

1. **Ref-assembly sentinel.** Avalonia 12.x's *ref* assemblies mark rendering
   contract members internal ("not implementable by user code"), so a
   third-party `IPlatformRenderInterface` cannot compile against stock
   packages (CS9044/CS0535). This project compiles against the *lib*
   assemblies via `ExcludeAssets="compile"` + explicit `HintPath`s — see the
   csproj comments. **If you consume this package, you don't need that trick**
   (you use the backend, not implement it); only projects that *implement*
   Avalonia's rendering contracts hit the wall. The clean upstream fix is for
   Avalonia to expose an official backend-extension surface.
2. **C SDK gaps this backend works around — and the ones it refuses to fake**
   (upstream feature requests, in rough order of user impact):
   - **GPU readback** — no `ReadPixels` anywhere in `impeller.h` and
     `ImpellerContext` exposes neither `MakeCurrent` nor a share group. This
     backend therefore does *not* read back through Impeller: for
     `RenderTargetBitmap` it creates its own EGL context + FBO and calls
     `glReadPixels` (`ImpellerOffscreenRenderer`). A `ReadPixels` in the C API
     would let the GL dance go away; until then the GL path is the honest one.
     Reading back **the window framebuffer** is still not exposed.
   - **Offscreen surfaces** — only wrapped FBO (needs a GL context), Metal
     drawable and Vulkan swapchain entry points; no standalone render-to-texture
     surface. The offscreen readback above is a workaround, not a surface API:
     it always allocates its own texture/FBO.
   - **Path API** — no boolean ops, no widening, no point-at-distance on the
     C API (the backend keeps a managed shadow model instead).
   - **Per-glyph rendering/outline access** — no glyph-id draw or outline
     query, which is why glyph runs are replayed as paragraphs and text→
     geometry is unsupported.
   - **Typography knobs** — paragraph style has no font-feature / word-spacing
     setters; HarfBuzz-level shaping is unreachable.
3. **Version pinning.** The C SDK explicitly has no stability guarantee; this
   backend pins NImpeller 3.50.0.5 (Flutter 3.50 engine) and re-verifies on
   every bump. Keep that discipline when rebasing onto newer bindings.
4. **Verification protocol.** True rasterization evidence comes from (a) the
   real-machine smoke record above, (b) the offscreen readback record (a
   known-geometry render whose pixels are asserted, see the R5 record), and
   (c) upstream NImpeller's own Linux test path (EGL + Mesa llvmpipe + SDL).
   Reproducing (c) in CI is the most valuable open contribution; the test suite
   itself skips the real-readback tests with a reason when no EGL is present
   (`Assert.SkipUnless`, never a silent pass).
5. **What is *ours* vs the SDK's hard boundary** (the line to use when filing
   an upstream issue):

   | Layer | Owner | Notes |
   | --- | --- | --- |
   | Backend selector, probe ladder, probe cache, diagnostics | this package | pure managed, no SDK involvement |
   | Platform matrix (`ImpellerPlatformMatrix`) | this package | pure managed; the "unsupported on macOS/Android/Browser" answers are ours, not the SDK's |
   | Window presentation (wrapped-FBO GL) | this package | uses `SurfaceCreateWrappedFBONew` + Avalonia's `IGlPlatformSurface` |
   | Offscreen render + readback | this package | EGL display/context + FBO + `glReadPixels` (the SDK contributes nothing here) |
   | Display-list recording, paint/brush/geometry mapping | this package | `ImpellerDrawingContextImpl`, `ImpellerGeometryImpl`, `PaintMapper` … |
   | Rasterization, shader compilation, pipeline state | **SDK** | cannot be influenced from managed code |
   | Shaping (paragraphs), glyph ids, font features | **SDK** | no HarfBuzz entry point; `ImpellerTextShaper` works around it |
   | Surface creation primitives (wrapped FBO / Metal drawable / Vulkan swapchain) | **SDK** | the only entry points; no offscreen surface, no readback |

## Installing it in your own project

This package has **zero DashStudio dependencies** — it references only
`Avalonia` and `NImpeller`. Nothing in it knows about DashStudio; the only
coupling is a few environment-variable *names*. Every switch has a community
alias (read first) plus a fully-supported legacy name:
`AVALONIA_IMPELLER_RENDERER` / `DASHSTUDIO_RENDERER` (backend request),
`AVALONIA_IMPELLER_PROBE` / `DASHSTUDIO_RENDERER_PROBE` (probe mode),
`AVALONIA_IMPELLER_VULKAN` / `DASHSTUDIO_IMPELLER_VULKAN` (Windows Vulkan
opt-in). Community consumers never need to set a `DASHSTUDIO_*` variable;
you can also bypass all of them by calling
`UseSkiaOrImpeller(ImpellerRenderBackend.Impeller)` directly.

```xml
<PackageReference Include="Avalonia.Impeller" Version="0.2.1" />
```

Or, while developing locally:

```bash
dotnet pack src/Avalonia.Impeller -c Release -o ./artifacts
dotnet add package Avalonia.Impeller --source ./artifacts
```

### What "independent" means in practice

| Concern | Status |
| --- | --- |
| Compiles against a stock Avalonia 12.2.1 app | yes — `samples/Impeller.Sample` is a standalone csproj that does exactly this |
| Needs DashStudio assemblies | no (verified: zero `DashStudio.*` references) |
| Needs the DashStudio host at runtime | no |
| Repository test suite | the **library** has zero host references; the **test project** still links two shared test helpers from the host repo (`TestEnvironment` env-name constants, `RepositoryRoot`) and a few parity tests read host build artifacts. Before publishing the tests in a standalone repo, copy those two helpers locally (they are small and self-contained) and let the host-artifact tests skip when the artifacts are absent |
| Native binaries | shipped by the `NImpeller` dependency under `runtimes/<rid>/native/`; the selector probes them and falls back to Skia if absent |
| Picking the backend | `AVALONIA_IMPELLER_RENDERER=impeller` (alias, read first) or `DASHSTUDIO_RENDERER=impeller` (legacy), or call `UseSkiaOrImpeller(ImpellerRenderBackend.Impeller)` |
| Falling back | any probe failure → Skia, reason in `ImpellerBackendDiagnostics.FallbackReason` / `ProbeLog`. The default (no env var) is byte-for-byte the stock Skia path |

### Honest limits before you ship it to users

Read `Platform support matrix` and `Known boundaries` above. In short: Windows is
verified on real hardware (GL default; Vulkan opt-in, verified); Linux X11 /
XWayland GL is verified on WSL2 and Vulkan is implemented but not verified on
bare-metal Linux hardware; macOS (MoltenVK route) and Android are implemented
but not real-machine verified; Browser is explicitly unsupported (it throws
`ImpellerPlatformUnsupportedException` with a reason rather than rendering a
blank window); the C SDK has no path-boolean / glyph-outline / ReadPixels entry
points, so those either degrade honestly or are done in GL on our side.

## Version policy and compatibility matrix

**Pinned versions.** Built against **Avalonia 12.2.1** +
**NImpeller 3.50.0.5** (Flutter 3.50 engine, AvaloniaUI/flutter commit
`76d5ee7045`). The nuspec dependency versions are
deliberately exact — **Avalonia 12.2.1** and `NImpeller
[3.50.0.5, 3.51.0)` — because two contract surfaces must not drift silently:
the Avalonia rendering-contract member list and the Impeller C-SDK member
surface. Other Avalonia 12.x / NImpeller 3.5x versions are untested; the
package refuses to install outside the verified ranges rather than promising
an untested combination.

| Axis | Current | Verification status | Notes |
| --- | --- | --- | --- |
| Avalonia | `12.2.1` (exact) | compile-time pinned via the lib-HintPath scheme (ref-assembly sentinel workaround, see above); the 12.2 upgrade added `CreateStreamGeometryBuilder` + `GetFillIntersectionResult`, both implemented | `R5ApiContractTests` pins the member lists of `IPlatformRenderInterface`, `IDrawingContextImpl`, `IDrawingContextImplWithEffects`, `IPlatformRenderInterfaceContext` and the bitmap/layer contracts — an Avalonia bump shows up as a **red test naming the added/removed members**, never as a silent runtime regression |
| NImpeller | `[3.50.0.5, 3.51.0)` | the C-SDK member surface is reflected and pinned by `NimpellerApiDumpTests`; native binaries ship in the package dependency | the Impeller C SDK explicitly has **no stability guarantee** — every bump is a re-verification, not an assumption |
| .NET | `net10.0` | single target | — |
| Package version | `0.2.1` (prerelease-grade semver: `0.x`) | see [`CHANGELOG.md`](CHANGELOG.md) | while `0.x`, breaking changes may land in minor bumps; the default-Skia contract (opt-in never changes the default) is the one promise held absolutely |

**Upgrade protocol** (what a maintainer does on a bump):

1. change the exact version in `Avalonia.Impeller.csproj` (and the HintPath
   versions) and build — `R5ApiContractTests` / `NimpellerApiDumpTests` name
   every contract delta as red tests;
2. re-run the full test suite; the GPU-pixel tests skip honestly when no EGL
   is present, so a real-machine smoke (`…_RENDERER=impeller` + the sample
   app) is the rasterization evidence;
3. re-record the real-machine verification section above on at least one
   Windows machine (GL default path) before shipping the bumped version.

**When versions may move**: only after the contract tests pass unmodified
on the new version AND a real-machine smoke of both the GL and (opt-in)
Vulkan paths re-verified. Avalonia minor versions that add rendering-contract
members are expected to fail step 1 until this backend implements them —
that is the design, not an accident.

### Standalone test suite

`dotnet test tests/Avalonia.Impeller.Tests/Avalonia.Impeller.Tests.csproj` builds and
runs the public test project. It is a curated subset of the developing repository's
suite: the monorepo-only L13 pixel-parity/perf harnesses and the process-environment
serialization gate are not included because they require DashStudio.App outputs or
a larger repository layout. Current standalone result: **0 failed on both
runners** (2026-12-22 CI: Windows 732 passed / 28 skipped; Ubuntu headless
679 passed / 81 skipped). Native GPU/EGL pixel tests skip honestly when the
runner lacks the needed display/native surface; the CPU/contract suite is still
enforced on both runners.

## CI and NuGet publishing

- **CI**: `.github/workflows/ci.yml` builds the solution and runs the standalone
  test suite on **both Windows and Ubuntu**. Ubuntu has two jobs: the contract
  job keeps the CPU tests as a hard gate (native GLES/EGL tests skip there so a
  headless runner cannot crash testhost), and the `ubuntu-llvmpipe` job installs
  Mesa llvmpipe under Xvfb and runs the native GLES/EGL pixel tests with
  `YUANSTUDIO_IMPELLER_ALLOW_LINUX_GPU_TESTS=1`, `LIBGL_ALWAYS_SOFTWARE=1`,
  and `EGL_PLATFORM=x11` under Xvfb.
  The job also asserts from the TRX result that the
  `FixTests.RtbHeadless_DrawBitmap_ReadsBackRealPixels` and
  `R5OffscreenReadbackTests.Readback_ReturnsTheDrawnColor` pixel tests **passed**
  rather than skipping. Reference local result: **689 passed / 0 failed /
  71 skipped** (CI may vary by one or two font/fence-gated cases). A
  license-boundary job checks the MITNC-1.0 file and README notice on every
  push/PR.
- **NuGet release**: `.github/workflows/publish-nuget.yml` runs on `v*` tags
  (or manually). It builds/tests/packs, then publishes to nuget.org. It prefers
  a `NUGET_API_KEY` repository secret; if absent it uses
  [NuGet Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing)
  through `NuGet/login@v1` and the `NUGET_USER` secret. The repository's trusted
  publisher policy must name the workflow file `publish-nuget.yml`.
  Package version 0.2.1 is built and attached to the GitHub release; the
  nuget.org push requires one of those two credentials.

## Public source repository

The source repository is https://github.com/Prologued/Avalonia.Impeller (public).
`RepositoryUrl` is set in the csproj; issues for this backend can be filed there.
The upstream NImpeller feature requests remain at
https://github.com/AvaloniaUI/Avalonia.NImpeller (the Android swapchain issue is
[Avalonia.NImpeller#29](https://github.com/AvaloniaUI/Avalonia.NImpeller/issues/29)).

Still deferred until the package is actually pushed to nuget.org: SourceLink
(`SourceLink` + `ContinuousIntegrationBuild`) and a generated API-docs site.
The README remains the primary documentation.

### What is already release-ready

- **Independent package** — zero `DashStudio.*` references in the library
  (only Avalonia + NImpeller); the runnable sample is its own csproj outside
  every solution; `dotnet pack` produces nupkg + snupkg with README,
  LICENSE and CHANGELOG embedded.
- **Honest fallback and diagnostics** — the three fallback layers, the probe
  ladder, the 7-day PASS cache and the English `ProbeLog` are all shipped
  and documented above.
- **Contract pins** — Avalonia 12.2.1 exact + NImpeller range, both guarded
  by tests that name a drifting member instead of silently accepting it.
- **Verification levels are labelled per platform** in the platform matrix:
  Windows GL/Vulkan real-machine verified; Linux X11/XWayland verified on
  WSL2 (bare metal pending); Android **GLES device-verified 2026-12-20**
  (Adreno 830 / Android 16); Android Vulkan **full scene device-verified
  2026-12-21** (pipeline gate + 1×1 swapchain-extent workaround), so it is
  usable opt-in; macOS MoltenVK implemented, not real-machine
  verified; Browser explicitly unsupported.

## License

This repository's original code and documentation are **source-available** under
[MIT + NO CLAUDE License (MITNC-1.0)](LICENSE), Copyright (c) 2026 YuanStudio.
This is **not** OSI/FSF open source: the license excludes Anthropic, PBC and its
affiliates (including Claude pipelines), so GitHub reports it as `Other`. NImpeller
and its native libraries remain MIT, Copyright (c) AvaloniaUI OÜ; Avalonia remains
MIT. Third-party dependencies are not relicensed here — see [NOTICE](NOTICE).
