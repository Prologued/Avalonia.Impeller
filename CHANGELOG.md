# Changelog

All notable changes to `Avalonia.Impeller` are documented here. Format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versioning is
prerelease semver (`0.x.y`) — the policy and the Avalonia/NImpeller
compatibility matrix live in README.md ("Version policy and compatibility
matrix"). Commit hashes refer to the public source repository
(https://github.com/Prologued/Avalonia.Impeller).

## [Unreleased]

### Changed

- **Linux CI is now a real test gate** (2026-12-21): the Ubuntu job builds and
  runs the standalone test suite instead of build-only. The test project gained
  an opt-in headless GPU gate (`YUANSTUDIO_IMPELLER_ALLOW_LINUX_GPU_TESTS=1` on
  a real GPU host); on a headless runner the native GLES/EGL tests skip with a
  reason, the CPU/contract suite still fails the job on any regression, and a
  seeded offscreen-reprobe refusal reason remains visible through the gate.
- **Mesa llvmpipe CI job**: `.github/workflows/ci.yml` gained an
  `ubuntu-llvmpipe` job (Mesa `libegl1`/`libegl-mesa0`/`libgl1-mesa-dri`/
  `libgles2`, `LIBGL_ALWAYS_SOFTWARE=1`) that runs the native GLES/EGL pixel
  tests with `YUANSTUDIO_IMPELLER_ALLOW_LINUX_GPU_TESTS=1`, `LIBGL_ALWAYS_SOFTWARE=1`
  and `EGL_PLATFORM=x11` under Xvfb (Mesa's EGL X11 platform needs a display;
  no GPU required). A TRX assertion fails the job if the two native pixel tests
  skip instead of pass; GL-fence-dependent helper tests still skip with a
  reason on llvmpipe. Reference local run: **689 passed / 0 failed /
  71 skipped**. The existing `ubuntu-test` job stays as the fast CPU/contract
  gate.
- **Cross-platform selector tests** now pin an X11 Linux facts set and disable
  the host GPU blacklist for their duration, so the mocked ladders behave the
  same on Windows, headless Linux, and Wayland runners; the two Win32 surface-
  dispatch tests skip outside Windows instead of failing on a missing kernel32.

### Added

- **Upstream experiment proposal (README PR 5)**: posted as Avalonia
  Discussion [#23334](https://github.com/AvaloniaUI/Avalonia/discussions/23334)
  on 2026-12-24, asking whether the backend should stay a community package or
  be considered under `AvaloniaUI/*`, who would own the NImpeller pin and the
  Windows/Android workarounds, and whether the Metal seam (#22886) is a
  prerequisite. No code PR is opened before that answer.

## [0.2.1] — 2026-12-21 public source repository

### Changed

- **Public source repository**: source, tests and samples are now published at
  https://github.com/Prologued/Avalonia.Impeller; `RepositoryUrl` is set in the
  package metadata.
- **License**: the original code and documentation of this repository are
  source-available under **MITNC-1.0** (MIT + NO CLAUDE), Copyright (c) 2026
  YuanStudio. This is not OSI/FSF open source because it excludes Anthropic,
  PBC and its affiliates. NImpeller and Avalonia remain MIT; see NOTICE.
- **CI and NuGet pipeline**: `.github/workflows/ci.yml` builds on Windows and
  Ubuntu (Linux is compile-only until the native GLES/EGL tests are
  runner-friendly) and runs the standalone test suite on Windows. The
  `publish-nuget.yml` workflow packs on `v*` tags and publishes to nuget.org
  through `NUGET_API_KEY` or NuGet Trusted Publishing (`NUGET_USER`).

## [0.2.0] — 2026-12-20 release-readiness pass

### Changed

- **Avalonia 12.1.1 → 12.2.1** (repo upgrade landed 2026-12-13): the two new
  `IPlatformRenderInterface` members are implemented —
  `CreateStreamGeometryBuilder` (reuses the existing geometry context and
  gains `ToGeometry()`) and `IGeometryImpl.GetFillIntersectionResult`
  (degrades to bounding-box classification; it never pretends to be an exact
  boolean) — and every lib-HintPath is pinned to 12.2.1. Contract tests were
  updated with the 12.2 members.
- **Package version 0.1.0 → 0.2.0**, and the package authors no longer claim
  a host product (`Avalonia.Impeller contributors` instead of
  `DashStudio contributors`). The public repository now sets `RepositoryUrl`
  to https://github.com/Prologued/Avalonia.Impeller.
- **README version matrix synchronized with the csproj**: the dependency is
  an exact `Avalonia 12.2.1` pin (not a 12.1 range), the package version is
  0.2.0, and the platform/verification tables read 12.2.1 where they describe
  the current contract.

### Added / Fixed — Android real-device verification (2026-12-20/21)

- **Android GLES is now the platform default and device-verified.** Avalonia
  Android's `TopLevelImpl` does expose `EglGlPlatformSurface` (an
  `IGlPlatformSurface`), so the wrapped-window-FBO GLES path works. On an
  OPD2413 (OnePlus Pad, Android 16, Adreno 830) the full AppShell rendered:
  Chinese text, buttons, shapes. Probe lines:
  `ladder: Android: gl`, `surface-gl: created (renderer=Adreno (TM) 830)`,
  `frame-drawn: first frame drawn+presented (gl, 2400x3392, scaling=2.625,
  yFlip=False)`.
- **Android font discovery fixed**: `ImpellerFontManager` scanned only
  Windows/macOS/Linux font roots; Android's `/system/fonts` was missing, so
  the font index was empty and text (and therefore nearly every control)
  disappeared. `/system/fonts`, `/product/fonts`, `/vendor/fonts` are scanned
  now; Latin and CJK text render on device.
- **Android Vulkan pipeline-creation gate (2026-12-21)**: on the same device,
  Impeller's async pipeline set failed with `AdrenoVK: Shader compilation
  failed for shaderType: 0` and then SIGABRT/SIGSEGV in a worker thread. The
  shared `VkPipelineCache` is host-synchronized, so the managed
  `vkGetInstanceProcAddr` delegate now returns a serializing shim for
  `vkCreateGraphicsPipelines` (Android only, default on;
  `AVALONIA_IMPELLER_VK_PIPELINE_GATE=0` disables). After the gate: zero
  pipeline failures in every gated device run; `surface-vk` created,
  `first present returned 1`, `frame-drawn … (vulkan, 2400x3392 …)`.
- **Android Vulkan geometry fix (2026-12-21, opt-in)**: the 1×1 viewport/scissor
  came from NImpeller's interop C API: `ImpellerVulkanSwapchainCreateNew` passes
  `ISize::MakeWH(1, 1)` to the KHR swapchain, and Android compiles out the
  surface-size recovery (`#if !FML_OS_ANDROID`). The managed backend now writes
  the compositor extent into the version-pinned `KHRSwapchainVK` (Android only,
  layout-checked, `DASHSTUDIO_IMPELLER_VULKAN_SWAPCHAIN_SIZE_FIX=0` disables);
  the next acquire recreates the chain at 2400×3392. Probe evidence:
  `vkCmdSetViewport [0x3392 2400x-3392]` / `vkCmdSetScissor [0x0 2400x3392]`
  and the full scene (background, yellow rect, green ellipse, Latin/CJK text)
  on screen. Vulkan stays opt-in (`DASHSTUDIO_IMPELLER_VULKAN=1` / `vkdeep`)
  until NImpeller exposes a surface-size C API; GLES remains the verified default.
  Upstream report: https://github.com/AvaloniaUI/Avalonia.NImpeller/issues/29
- **Fixed a probe-only stack overflow**: `ImpellerDrawingContextImpl.CountDraw`
  called itself instead of incrementing `DebugDrawOps`, producing
  `System.StackOverflowException` → SIGSEGV after the pipeline fix. It now
  increments both counters once (Impeller suite: 743 passed / 0 failed /
  41 skipped).
- Repo-only: the Android head can be built with
  `-p:AndroidImpellerTest=true` to force the Impeller backend and log the
  decision/ladder/first-frame lines under the `DashStudioImpeller` logcat tag.

### Fixed

- **Sample accepted only the legacy variable.** `samples/Impeller.Sample` read
  `DASHSTUDIO_RENDERER` only, so the README's primary `AVALONIA_IMPELLER_RENDERER=impeller`
  start fell back to Skia with `integration: missing`. The sample now reads the
  community alias first and the legacy name second, matching the selector
  (2026-12-20).
- **Sample never attached its window.** It created `MainWindow` inside the
  `Start`/`StartWithClassicDesktopLifetime` callback, which runs before the
  platform services are registered (`Unable to locate
  'Avalonia.Platform.IWindowingPlatform'`) and the process exited at once. It
  now uses `StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose)`
  and assigns `MainWindow` in `OnFrameworkInitializationCompleted` (the
  standard Avalonia desktop pattern). `DASHSTUDIO_IMPELLER_SAMPLE_SMOKE=1`
  (or `YUANSTUDIO_IMPELLER_SAMPLE_SMOKE=1`) prints the post-first-frame
  diagnostics and auto-closes, so CI can read a `frame-drawn` criterion line.
- **Test host could not load ANGLE by name** (repo-only). NImpeller's
  `av_libglesv2.dll` lives under `runtimes/<rid>/native/`, which
  `NativeLibrary.TryLoad` does not search; the GPU readback tests therefore
  fell through to the system EGL and failed or hung (`Could not resolve
  glGetError` → proc-table failure; blame-hang caught
  `R5OffscreenReadbackTests.Readback_ReturnsTheDrawnColor` and
  `FixTests.RtbHeadless_DrawBitmap_ReadsBackRealPixels`). A test-assembly
  `[ModuleInitializer]` now prepends that directory to `PATH`; the same 12
  readback/fence tests pass 12/12 with real pixels, no hang.
- **Two selector tests leaked process-global integration state** (repo-only):
  `IntegrationRegistration_RoundTrips` registered a witness integration and
  never restored it, so the later degrade-to-Skia / initialize-throws assertions
  either flipped red or skipped. Both now capture and restore
  `TryGetIntegration()` (the API exists for exactly this leak).
- **Stale guard whitelist key** (repo-only): the parallel-admission guard
  pointed at `L13/L13ParityTargets.cs` after the file was renamed to
  `L13/ParityTargets.cs`, turning both guard tests red for a non-issue.

### Verified in this pass

- `dotnet build src/Avalonia.Impeller` and `tests/Avalonia.Impeller.Tests`
  succeed under the repo lane lock.
- `dotnet pack` produces `Avalonia.Impeller.0.2.0` + `.snupkg` with README,
  LICENSE and CHANGELOG embedded.
- A fresh consumer project outside the repository resolves the packed nupkg
  from a local feed, builds, and the standalone sample keeps the default
  Skia path byte-identical.
- Real-machine (Windows, AMD Radeon, ANGLE/D3D11, Avalonia 12.2.1):
  `probe-gl: context OK, surface OK, draw=True present=True`,
  `window-opened: backend='Impeller'`,
  `frame-drawn: first frame drawn+presented (gl, 1290x930, scaling=1.5,
  yFlip=True)`, and the product offscreen readback/fence suite passes 12/12
  with asserted pixels (`R5OffscreenReadbackTests` + `FixTests`).
- Full Impeller test suite (774 total): **733 pass / 0 fail / 41 skip**,
  14 s, no hang under `--blame-hang`. The skips are capability gates
  (no fence on this ANGLE build, no Vulkan ICD on the runner, headless-only
  paths), not silent passes.

## [Unreleased] — the 2026-11-23 upstream-defect fix lane (L29)

Task book: fix the three upstream defects L13's verification lane reported in
`lane-queue/L13-shared.md` (render/integration lanes had released `src/`).
Report: `docs/audits/2026-11-23-L29-impeller-fixes.md`.

### Fixed

- **Geometry clips no longer clip to the bounding box** (L13-F2). The native
  `ImpellerDisplayListBuilderClipPath` of impeller 3.50 degenerates *any* path
  to its bounds rectangle (measured: cubic/quadratic ovals, pure `LineTo`
  polylines, native `AddOval` — diagonal clip region up to √2−1 ≈ 41% too
  large; `DrawPath` on the same path is a true curve). `PushGeometryClip` now
  emulates the clip with the proven `PopOpacityMask` structure — content
  `SaveLayer` + nested `SaveLayer(DstIn)` with the fill path drawn as a white
  mask in the push-time transform — matching Skia's
  `ClipPath(FillPath, antialias: true)` semantics. Rect/rounded-rect clips
  were never affected (their native primitives are correct). Parity: the
  `clip-geometry` scene went from honest-Skip to PASS (maxΔ 81, overTol 0%).
- **Recording bitmaps into a `RenderTargetBitmap` works headless** (L13-F1).
  With no window/injected context the drawing context used to carry a null
  `ImpellerContext`, so `DrawBitmap` threw at `RequireContext()`. It now
  borrows the offscreen renderer's context and holds its GL context current
  for the whole recording session (texture upload happens at DL record time
  and lands on the same context that renders the DL). When EGL is unavailable
  the borrow fails with a one-time diagnostic and the old honest error.
- **A runtime-NULL `glFenceSync` degrades to synchronous readback** (L13-F3)
  instead of throwing and killing every `Save`/`Lock` on such machines (an
  ANGLE degradation observed since 2026-11-22). The first failure is noted
  once and the conclusion cached; subsequent readbacks take the byte-identical
  synchronous path with zero retry cost. `ReadbackMode` reports
  `sync (fence-degraded)` for diagnosis.

## [Unreleased] — the 2026-11-23 integration lane (L12)

Task book: backend switching / safe fallback / shareable packaging — the
experience half on top of the selector work. Report:
`docs/audits/2026-11-23-L12-impeller-integration.md`.

### Added

- **`UseImpellerRuntimeFallback()`** — arms the LAST-resort fallback: when the
  Impeller render-core factory throws inside `AppBuilder.Setup` (the one
  failure window the selection-time probe ladder cannot cover — the machine
  can change between the deep probe and the first real context),
  `ImpellerPlatformBackend` records the downgrade through the normal
  diagnostics surface (`Describe()` becomes
  `Skia (Impeller fallback: …)`, probe log gains `runtime-fallback:` lines)
  and restores `Avalonia.Skia.SkiaPlatform.Initialize()` **in the same
  process** instead of letting the exception kill startup. Opt-in by design:
  plain `UseImpeller()` keeps the loud misuse contract; the DashStudio host
  app arms it whenever Impeller was actually selected. The Skia initializer
  is resolved by name at composition time (this package cannot reference
  Avalonia.Skia), and the 12.1.1 IL fact that there are TWO `Initialize`
  overloads (`Initialize()` / `Initialize(SkiaOptions)`) is encoded in the
  resolution (a naive `GetMethod(name, flags)` throws
  `AmbiguousMatchException`). When Avalonia.Skia is not deployed or was
  trimmed, arming reports "unavailable" at startup and a later factory
  failure dies loud exactly as without the call.

## [Unreleased] — the 2026-11-21 upstream-alignment lane

Task book: align this backend's public surface with upstream
([AvaloniaUI/Avalonia.NImpeller](https://github.com/AvaloniaUI/Avalonia.NImpeller) bindings +
[Avalonia#22886](https://github.com/AvaloniaUI/Avalonia/issues/22886)),
without breaking any existing caller (all call sites grepped; App/Shell/
sample/sample tests untouched and compatible). The alignment report lives at
`docs/audit/2026-11-21/impeller-lane-upstream-report.md` in the developing
repository.

### Fixed

- **Alias attribution bug**: requesting a garbage value through the community
  alias `AVALONIA_IMPELLER_RENDERER` produced a fallback reason naming
  `DASHSTUDIO_RENDERER` — a variable the user never set. The selector now
  tracks the source variable of every request; the unknown-value reason names
  the variable that actually supplied the value, and a valid `impeller`
  request leaves a `request: impeller (via <variable>)` probe entry (an
  upstream bug report must be able to say which switch was set).

### Added

- **Community aliases for the remaining switches** (same alias-first
  discipline as the renderer request; legacy names fully supported):
  `AVALONIA_IMPELLER_PROBE` → `DASHSTUDIO_RENDERER_PROBE`, and
  `AVALONIA_IMPELLER_VULKAN` → `DASHSTUDIO_IMPELLER_VULKAN` (the Windows
  Vulkan opt-in is now also a public const,
  `ImpellerRenderBackendSelector.VulkanOptInVariable`, instead of a magic
  string). Community consumers never need to set a `DASHSTUDIO_*` variable.
- **`ImpellerBackendDiagnostics.NimpellerBindingsVersion`** — the NImpeller
  managed-bindings version this process loaded, and the `native:` probe entry
  now carries `nimpeller=<version>`. Upstream issues (NImpeller#7,
  Avalonia#22886) always ask which engine build a report is against.
- **Upstream alignment section in README** — the alignment table (what
  matches upstream and why), the deliberate-differences table, and the
  five-PR give-back plan, with links to NImpeller#7 and Avalonia#22886.
- **Robustness-lane switches documented** (cross-lane request X-1): the
  environment table now lists `DASHSTUDIO_PERF_STATS` /
  `DASHSTUDIO_PERF_STATS_PATH` (frame statistics + report file),
  `DASHSTUDIO_IMPELLER_TEXTURE_CACHE_BUDGET` (512 MiB default) and
  `DASHSTUDIO_IMPELLER_MAX_DECODE_PIXELS` (128M-px default), and
  Troubleshooting gains three rows for the readback-failure retry semantics
  (R-3), the ~60 s device-loss fence hard cap with no in-process hot-switch
  to Skia (R-6), and the decode-cap rejection message (R-9).
- **`UpstreamAlignmentTests`** (new test file): pins the alias names and
  alias-first precedence, the attribution fix, the stable
  `UseImpeller`/`UseSkiaOrImpeller` signatures, the `ImpellerContextBackend`
  ↔ impeller.h context-kind mirror, the csproj ref-assembly guard
  (`ExcludeAssets="compile"` + lib HintPath), the English
  `ImpellerContextFactory.Probe` wording, and the NImpeller version readout.
  Written by the lane, run by the integrating session.

### Changed

- **`ImpellerContextFactory` diagnostics are English now** (XML docs
  included): the strings land in community bug reports and in the packed
  nupkg's XML documentation. Behavior and signatures unchanged; the report
  keywords (`Vulkan`/`OpenGLES`/`Metal`) kept, `可用/不可用` became
  `available/unavailable`.

## [Unreleased] — the 2026-11-21 render-parity lane

Skia-parity sweep against the decompiled Avalonia.Skia 12.1.1
`DrawingContextImpl` (11 items; the full matrix, the 12 declared boundaries
and the GPU-pixel verification list are in
`docs/audit/2026-11-21/impeller-lane-render-report.md` §1/§4/§5 — the §2
list, verbatim):

1. radial anisotropy corrected to Skia's `radius = RadiusX` + y-scale local
   matrix (the old `max(rx,ry)` circle mis-shaped every rx≠ry gradient);
2. **radial focal point (`GradientOrigin`) mapped** as a two-point conical
   `(focal,0)→(center,rx)` via `CreateConicalGradientNew` — the long-standing
   "C API has no focal entry" note was a misreading of NImpeller 3.50.0.1;
3. gradient opacity lands **exactly once** (all of `brush.Opacity ×
   accumulated` baked into the stop alphas, paint always fully-opaque
   white) — applied to the three assembly sites: fills, dashed gradient
   strokes, gradient text;
4. `GradientOrigin` joined the gradient content fingerprint (changed focal
   point ⇒ paragraph rebuild, no stale cache);
5. `DrawEllipse` empty/negative-rect early-out;
6. `DrawGlyphRun` with a null foreground draws nothing (was: black);
7. `PushTextOptions`/`PopTextOptions` `MergeWith` state machine (was a no-op);
8. `DrawGeometry` / `PushGeometryClip` / `FillContains` follow Skia's
   FillPath/StrokePath split (unfilled figures no longer filled/clipped/
   hit-tested);
9. deterministic handling of empty FillPath / fully-empty geometries (no
   native path built; empty clip = zero rect);
10. `ImpellerTransformedGeometryImpl` cross-backend geometry fails with an
    honest NSE (was: `InvalidCast` crashing the render loop);
11. color-font (emoji) fidelity explicitly declared as an engine delegation —
    one-time `color-font-boundary` ProbeLog note when the resolved face
    carries COLR/CBDT/sbix/SVG.

Tests: three new `RenderParity*` files (pure CPU; the native-assembly smoke
case skips honestly without a native library). `Media/EffectMapper.cs` was
audited and deliberately unchanged. GPU-pixel verdicts (anisotropy, focal
Pad behavior at the last stop, Opacity=0.5 single-landing) are queued on the
report's real-machine list, not claimed here.

## [Unreleased] — the 2026-11-20 four-lane batch

Task book: the 2026-11-20 Impeller assessment (four-lane implementation plan).
Each lane landed as its own change set; the per-lane reports live next to the
assessment in the developing repository (internal verification records).

### Lane A — drawing-semantics parity

- **A-1 `LoadWriteableBitmap(Stream/String/ToWidth/ToHeight)` now load PNGs**
  (decode → writable copy in the honest RGBA8888-premul layout;
  `ToWidth`/`ToHeight` keep aspect like their immutable siblings; PNG-only
  boundary identical to `LoadBitmap`). Previously all four members threw
  `NotSupportedException`.
- **A-2 ImageBrush full TileBrush semantics**: `Stretch`
  (None/Fill/Uniform/UniformToFill), `AlignmentX/Y`, `SourceRect` and
  `DestinationRect` are folded into the color-source matrix
  (`PaintMapper.CalculateTileBrushMatrix` — the Skia tile-brush tokenize
  math). The former "approximate as Fill" degradation is gone.
- **A-3 Dashed strokes with an ImageBrush paint per-segment** through the same
  image shader instead of being skipped whole.
- **A-4 ImageBrush text foregrounds** bake the image color source into the
  paragraph foreground exactly like gradient text **when a GPU context
  exists**; pure display-list recording paths (no window yet) degrade to
  black with a one-time `image-brush:text-no-context` diagnostic.
- **A-5 `Brush.TransformOrigin` mapped** as `T(-o)·M·T(o)` around the brush
  origin (Skia-conjugate); the default `(0,0)` is byte-identical to the old
  behavior. `RadialGradientBrush.GradientOrigin` (focal point) remains a
  C-API hard boundary (upstream feature request).
- Maintained boundaries (unchanged by design): `CreateCombinedGeometry`
  degrades to the first operand; `SupportsRegions = false`; sampling
  Medium/High → Linear; `FontFeatures`/glyph offsets/glyph outlines;
  `PushTextOptions` no-op — all C SDK surface limits, tracked upstream.
- Tests: `LaneADrawingSemanticsTests` (pure matrix math, CPU assembly +
  fingerprints, GPU pixel gates that skip honestly without EGL or when the
  offscreen share-group boundary makes ImageBrush readback invisible).

### Lane B — macOS via MoltenVK + self-attached CAMetalLayer (probe-gated)

- The macOS **Vulkan** matrix row moved from Unsupported (the 2026-11-19
  "three blocked paths" verdict) to **probe-gated Supported**: an ObjC
  runtime shim attaches a self-created `CAMetalLayer` to the window's
  `NSView`, `vkCreateMetalSurfaceEXT` (`VK_EXT_metal_surface`) builds the
  surface, and the whole existing Vulkan bridge (swapchain presentation,
  resize rebuild, ownership contract) is reused. MoltenVK is a runtime
  dependency (loader candidates: `libvulkan.1.dylib` / `libvulkan.dylib` /
  `libMoltenVK.dylib`).
- The deep probe now runs on macOS (bare offscreen `NSView` + 8×8 layer);
  any failure — MoltenVK loader missing, the Impeller `VkInstance` not
  enabling `VK_EXT_metal_surface`, layer attach refused — falls back to Skia
  with the machine-actionable reason first in `FallbackReason`.
- The old GL/Metal "three blocked paths" analysis is preserved as educational
  documentation in the GL matrix (`ImpellerPlatformMatrix.Describe`).
- **NEEDS REAL-MACHINE VERIFICATION**: nothing in this lane ran on macOS
  hardware. The ten-item verification checklist (instance-extension fact
  first, marshalling families, swapchain chain, resize, fallback wording,
  screenshot) and 16 `TODO(MAC-VERIFY)` markers are in the lane B report;
  until then treat macOS as "implemented, probe-gated, unverified".
- Tests: `MacMoltenVkLaneTests` + `VulkanSurfaceDispatchTests` additions —
  all headless (descriptor dispatch, attach-strategy decision table, OS gate
  before any P/Invoke, selector ladder with macOS facts, fallback wording).

### Lane C — community-release completeness (this change set)

- **`AVALONIA_IMPELLER_RENDERER`** community alias: the selector reads it
  FIRST; `DASHSTUDIO_RENDERER` remains fully supported (backward compatible —
  hosts that re-inject the legacy name are unaffected). Empty alias counts as
  unset. The default stays Skia either way.
- **README**: no repository-internal paths as link dependencies (perf numbers
  are self-contained; internal records are labeled as such); platform matrix
  synced with lane B; new **Troubleshooting** section (symptom →
  `ProbeLog`/`FallbackReason`/`Describe()` reading guide, three platforms);
  new **version policy and compatibility matrix** section.
- **CHANGELOG.md** added, packed into the nupkg; `PackageReleaseNotes`
  points here.
- **CI blueprint**: `.github/workflows/impeller.yml` — push/PR build + test
  of the Impeller projects on a Windows/Linux matrix, macOS as
  `continue-on-error` with its verification status spelled out; repo-internal
  mutation-check gates intentionally not exported.
- Deferred until a public remote exists (see README "Remote-ready
  checklist"): package icon, `RepositoryUrl`, SourceLink, published API-docs
  site.

### Lane D — offscreen readback and memory governance (parallel lane)

> Written from the task book at CHANGELOG-authoring time — the lane D
> implementation report had not landed in the working tree yet. Confirm this
> entry against the lane D report at integration before cutting a release.

- D-1: asynchronous PBO pixel readback for offscreen rendering
  (render → `glReadPixels` into a PBO → fence → deferred map), replacing the
  synchronous read+flip that dominated offscreen cost; pixel-identical
  fallback to the synchronous path when PBO/fence are unavailable.
- D-2: `RenderTargetBitmap` `Save`/`Lock`/`CopyPixels` pixel cache keyed by
  (display list, version) — repeated exports of unchanged content do zero
  readbacks.
- D-4: Vulkan resize debounce (same-frame/next-frames hysteresis before the
  surface+swapchain rebuild; a failed present still rebuilds immediately).
- D-5: texture-cache byte budget with insertion-order eviction (context-death
  eviction unaffected).

## [0.1.0] — 2026-11-20

Initial package form: an optional Impeller rendering backend for Avalonia
12.1.1 on NImpeller 3.50.0.1, independent of any DashStudio components
(Avalonia + NImpeller only). Milestones of the developing repository, in
order:

- **2026-11-17/18, initial integration batch** (`6fed9be`): the platform half
  — `ImpellerRenderBackendSelector` (env opt-in, probe ladder, honest Skia
  fallback with reasons), `ImpellerAppBuilderExtensions`
  (`UseImpeller`/`UseSkiaOrImpeller`), `ImpellerPlatformMatrix`,
  per-window GL presentation (wrapped-FBO via ANGLE/EGL, Win32 composition
  override, X11 rendering mode), offscreen render + `glReadPixels` readback
  for `RenderTargetBitmap` — plus the drawing core: geometry (managed shadow
  model + native paths), brushes (solid/linear/radial/conic), PNG-only
  dependency-free bitmap decode/encode, `WriteableBitmap`, effects
  (Blur/DropShadow/BoxShadows/opacity masks), the paragraph-stack text
  pipeline (font manager, shaper, glyph-run replay).
- **2026-11-18, release-readiness round** (`150f572`): R1 effect/draw contract
  tests; R2 presentation lifecycle fixes (empty-fallback-reason bug,
  frame-lease idempotency); R3 bitmap pixel boundaries + per-(bitmap,context)
  texture cache with lifetime eviction; typography module (I3); R4 packaging
  (nuspec metadata, embedded README/LICENSE, snupkg, consumer-project
  verification against the packed `.nupkg`); R5 API-contract tests pinning
  the `IPlatformRenderInterface`/`IDrawingContextImpl` member lists and the
  real-pixel offscreen readback verification. First-frame latency work:
  probe-context removal, 7-day probe PASS cache.
- **2026-11-19, Linux real-machine verification** (`58de345`): WSL2 end-to-end
  pass (EGL/GLX wrapped-FBO); two presentation defects fixed; Android bridge
  feasibility corrected (the surface handle already is an
  `ANativeWindow*`; GL is unavailable there, Vulkan only).
- **2026-11-19, Vulkan presentation bridge** (`6df69cb`): per-window Vulkan
  swapchain presentation on Windows (HWND) and Linux X11/XWayland (XID via
  own Xlib connection), real-machine PASS on both; deep Vulkan probe with
  kind-aware probe caching; two machine-verified swapchain ownership facts
  (swapchain consumes its `VkSurfaceKHR`; resize = rebuild both) folded into
  the design; a pre-existing frame-lease freeze bug found and fixed on the
  way.
- **2026-11-19, performance measurement** (`b1022de`, `1930241`):
  `ImpellerFrameStats` + perf harness; the offscreen three-stage breakdown
  (record 0.002 ms / GPU 0.015 ms / readback 2.894 ms at 1280×800 — 99.5 % of
  offscreen cost is our own readback, not the engine); the Windows idle-CPU
  finding (Vulkan fence_waiter spin, ~673 ms CPU/s idle) that made **GL the
  Windows default** with Vulkan as an explicit opt-in.
- **2026-11-19, macOS survey** (`a5a2a54`): all three then-conceivable paths
  (Metal, NSOpenGL, MoltenVK) verified blocked at the presentation layer
  against the Avalonia.Native 12.1.1 IL — documented honestly (superseded for
  Vulkan by lane B above, kept as educational documentation).
- **2026-11-20, gradient-filled text** (`0e39e03`, `04089d9`): linear/radial/
  conic foreground brushes bake an `ImpellerColorSource` into the cached
  paragraph's foreground paint, Skia-parity bounds and content-fingerprint
  cache, pixel-verified offscreen; GPU test serialization
  (`Impeller Gpu Serial` collection) after a observed concurrent readback
  flake.

### Compatibility (current)

- Avalonia `12.2.1` **exact** — the rendering contract is pinned
  member-by-member at 12.2.1 (ref-assembly sentinel workaround, see README);
  a version bump is a re-verification, never an assumption.
- NImpeller `[3.50.0.1, 3.51.0)` — Flutter 3.50 engine.
