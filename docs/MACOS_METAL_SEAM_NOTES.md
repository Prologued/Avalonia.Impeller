# macOS Metal seam: implementation notes for Avalonia#22886

Status: **proposal open, code intentionally not landed in this repository**.
Upstream issue: https://github.com/AvaloniaUI/Avalonia/issues/22886

## The gap

`Avalonia.Metal` exposes a `MTLTexture` through
`IMetalPlatformSurfaceRenderingSession.Texture`, but not the `CAMetalDrawable`
that produced it, and not the `CAMetalLayer` on the `NSView`. A self-presenting
renderer cannot use either half:

- NImpeller's `ImpellerSurfaceCreateWrappedMetalDrawableNew` needs an
  `MTLTexture` **obtained from a drawable** and presents through that drawable;
- MoltenVK's `VK_KHR_metal_surface` needs a `CAMetalLayer*` attached to the
  `NSView`.

Testing metadata from Avalonia 12.1.1 through 12.1.6 found no
`CAMetalDrawable` / `nextDrawable` / `CAMetalLayer` literal in
`Avalonia.Metal.dll`, `Avalonia.Base.dll`, or `Avalonia.Native.dll`. This is a
public-contract gap, not a version drift.

## Requested API (source-compatible)

```csharp
public interface IMetalPlatformSurfaceRenderingSession : IDisposable
{
    IntPtr Texture { get; }

    /// <summary>The drawable this session's Texture was obtained from, or
    /// IntPtr.Zero for texture-only/offscreen sessions.</summary>
    IntPtr Drawable => IntPtr.Zero;

    PixelSize Size { get; }
    double Scaling { get; }
    bool IsYFlipped { get; }
}
```

The Cocoa implementation already holds the drawable when it creates the
drawable's texture (`[drawable texture]`), so returning it is local. A default
interface member keeps existing third-party implementers source-compatible.

## What this repository does today (the shim)

`src/Avalonia.Impeller/Platform/Mac/ImpellerMacMetalLayer.cs` obtains the
`NSView` from Avalonia's window handle and attaches a `CAMetalLayer` through the
Objective-C runtime. It is runtime-adaptive and honest:

| View state | Strategy | Ownership |
| --- | --- | --- |
| existing backing layer is a `CAMetalLayer` | `ReuseHostMetalLayer` | not ours |
| existing non-Metal backing layer | `AddSublayer` | we hold the `[CAMetalLayer new]` retain |
| bare view | `ReplaceAndHost` (`setLayer` + `setWantsLayer:YES`) | we hold the retain |

Every entry is `OperatingSystem.IsMacOS()`-gated; on non-macOS it returns
`false` with a reason and never touches `libobjc.dylib`. The layer's
`drawableSize` is set from the scene's physical pixels before swapchain
creation; frame synchronization is best effort.

The shim is deliberately **not** presented as a permanent API. It is a bridge
until Avalonia exposes the drawable/layer seam. When #22886 (or an equivalent
public surface) lands, the plan is:

1. consume `session.Drawable` for the Impeller Metal path;
2. use the exposed layer for the MoltenVK path if Avalonia chooses to expose it;
3. delete `ImpellerMacMetalLayer` and its ObjC interop, or reduce it to a
   compatibility fallback for older Avalonia versions;
4. keep the macOS probe-gated ladder and honest Skia fallback unchanged.

## Verification we can offer upstream

- A managed probe that attaches a `CAMetalLayer` to a bare `NSView`, creates a
  MoltenVK surface, and presents a known frame.
- A `ProbeLog` line naming the attach strategy and layer pointer, plus a
  diagnostic when the view has a non-Metal backing layer.
- A contract test for the attach-strategy decision (headless, no macOS
  required) and a macOS-only real-machine smoke script.

The macOS real-machine half is not yet verified; the repository labels it
`TODO(MAC-VERIFY)` rather than claiming parity with Windows/Linux.
