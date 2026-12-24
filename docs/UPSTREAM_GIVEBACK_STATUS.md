# Upstream give-back status (2026-12-24)

This is the working ledger for the five PR items in README.md
("Give-back plan (PR split)"). It records what is landed, what is blocked on an
upstream decision, and the exact next action so a later session does not
re-litigate it.

| Item | Status | Where | Next action |
| --- | --- | --- | --- |
| PR 1 — evidence, zero code | Posted, waiting on upstream | [Avalonia.NImpeller#7 status update](https://github.com/AvaloniaUI/Avalonia.NImpeller/issues/7#issuecomment-7948685651); Android evidence in [Avalonia.NImpeller#29](https://github.com/AvaloniaUI/Avalonia.NImpeller/issues/29) | Keep #7 updated if the fence waiter changes; flip the Windows ladder back to Vulkan-first in `ImpellerRenderBackendSelector` only after the idle-CPU fix is verified. |
| PR 2 — Avalonia Metal surface seam | Proposal open, implementation gated | [Avalonia#22886](https://github.com/AvaloniaUI/Avalonia/issues/22886) + [implementation note](https://github.com/AvaloniaUI/Avalonia/issues/22886#issuecomment-7948660813) | When `IMetalPlatformSurfaceRenderingSession.Drawable` (or an equivalent public seam) is accepted, replace `ImpellerMacMetalLayer`'s self-attached-layer shim and delete the ObjC shim. Do not fake the API in-tree. |
| PR 3 — llvmpipe CI path | **Landed 2026-12-22** | `.github/workflows/ci.yml` job `ubuntu-llvmpipe`; README CI section | Keep the job green; if GitHub runner Mesa packages move, update the apt package list. The separate `ubuntu-test` job remains the CPU/contract gate. |
| PR 4 — ref-assembly sentinel documentation | **Landed in this repo 2026-12-22** | [`docs/REF_ASSEMBLY_SENTINEL.md`](REF_ASSEMBLY_SENTINEL.md) | Use this document as the upstream proposal text once Avalonia opens an official backend-extension surface discussion; then submit it to Avalonia's docs. |
| PR 5 — backend as an upstream experiment | **Proposal posted 2026-12-24, waiting on maintainers** | [Avalonia Discussion #23334](https://github.com/AvaloniaUI/Avalonia/discussions/23334); [outline](UPSTREAM_EXPERIMENT_PROPOSAL.md); https://github.com/Prologued/Avalonia.Impeller | Watch the discussion. If maintainers accept a home/ownership, prepare the split (selector/probe/diagnostics as the separable managed part); if the answer is "community package only", link it from the docs and stop. Do not open a code PR before that answer. |

## Why PR 2 and PR 5 are not code changes here

- **PR 2** is an API gap, not a bug in this repo. Avalonia 12.2.1 has no public
  `Drawable` accessor on `IMetalPlatformSurfaceRenderingSession`; the current
  macOS path uses a self-attached `CAMetalLayer` shim. Coding against a
  non-existent API would not compile, and publishing a private reflection shim
  would silently break on the next Avalonia release. The correct sequence is:
  upstream API accepted -> this repo consumes it -> delete the shim.
- **PR 5** is a product/ownership question. The library is public and usable as
  an external package now, but adding it under `AvaloniaUI/*` requires a
  maintainer decision. The repo can prepare the split (selector/probe/
  diagnostics as a managed package, drawing core separate) but cannot open that
  PR on the maintainers' behalf.

## Verification anchors

- PR 3: `ubuntu-llvmpipe` runs with
  `YUANSTUDIO_IMPELLER_ALLOW_LINUX_GPU_TESTS=1`, `LIBGL_ALWAYS_SOFTWARE=1`,
  `EGL_PLATFORM=x11`, and Xvfb (Mesa's EGL X11 platform needs an X display even
  for software GL);
  reference local run 689 passed / 0 failed / 71 skipped.
- PR 4: `dotnet build src/Avalonia.Impeller/Avalonia.Impeller.csproj -c Release`
  with the `ExcludeAssets="compile"` + `HintPath` scheme; zero CS0535/CS9044.
