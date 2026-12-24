# Proposal: an upstream Avalonia.Impeller experiment

Status: **posted 2026-12-24 as Avalonia Discussion
[#23334](https://github.com/AvaloniaUI/Avalonia/discussions/23334); waiting for a
maintainer answer on ownership.** Public source:
https://github.com/Prologued/Avalonia.Impeller

## What is ready

The public repository contains a complete, opt-in Avalonia 12.2.1 backend built
on NImpeller 3.50.0.5. It is independent of any host product, ships as a NuGet
package, and keeps Skia as the default. The pieces that are separable from the
drawing core are:

- `ImpellerRenderBackendSelector` — env-var request, per-platform ladder,
  probe cache, honest fallback and diagnostics;
- `ImpellerWindowSurface` / `ImpellerWindowRenderTarget` — window presentation
  over Avalonia's platform seams;
- `ImpellerBackendDiagnostics` — `ProbeLog`, `FallbackReason`, presentation
  kind, selected GPU facts;
- platform matrix and probe seams — pure managed, headless-testable;
- `UseImpeller()` / `UseSkiaOrImpeller()` AppBuilder wiring.

The drawing core (display-list recording, brush/geometry mapping, text
paragraphs, offscreen readback) is the larger, more experimental half.

## Why this is a separate experiment, not a default backend

- Skia remains the stock backend; Impeller is opt-in only.
- Windows keeps GL-first because NImpeller's Vulkan fence waiter spins while
  idle (upstream issue #7); the Vulkan ladder is available via opt-in.
- Android GLES is device-verified; Android Vulkan is opt-in and depends on a
  pinned NImpeller workaround for the 1×1 interop swapchain (upstream issue
  #29).
- macOS is MoltenVK/probe-gated and not real-machine verified.
- Linux desktop is verified on WSL2; bare-metal hardware is still pending.

These are documented in the README platform matrix, not hidden behind a
default-on switch.

## Suggested upstream shape (for discussion)

1. Keep the selector/probe/diagnostics layer as a small managed package or
   namespace that any Impeller backend can reuse.
2. Keep the drawing core in the community repository until the C SDK's
   readback/surface/path gaps close.
3. Make the platform matrix and evidence levels part of the upstream docs so
   users can see exactly what is verified on their platform.
4. Add a CI job that runs the managed contract suite on Windows and headless
   Linux; the native pixel suite runs on Mesa llvmpipe in the community
   repository today.

## What the maintainers would need to decide

- Whether an experimental Impeller backend belongs under `AvaloniaUI/*` or
  remains a community package linked from Avalonia docs.
- Ownership of the NImpeller version pin and the Windows/Android workarounds.
- Whether to expose the missing Metal seam first (Avalonia#22886) so the macOS
  half can be implemented without the current ObjC shim.

Until those decisions exist, this repository remains the working home and the
README's "ours vs the SDK's" table is the cut line.
