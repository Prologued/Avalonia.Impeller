# The Avalonia 12.x ref-assembly sentinel

## Why this document exists

Avalonia 12.x packages a **reference assembly** (`ref/net10.0/*.dll`) and a
**implementation assembly** (`lib/net10.0/*.dll`) for each Avalonia library.
The reference assemblies used to compile consumers hide the rendering-extension
surface: members of `IPlatformRenderInterface`, `IDrawingContextImpl`,
`IBitmapImpl`, the text/font interfaces, and related contracts are marked
`internal` in the metadata and a marker method is injected:

```text
(This interface or abstract class is -not- implementable by user code !)
```

A third-party rendering backend therefore cannot implement those interfaces
against a stock `PackageReference`:

```text
error CS0535: 'MyRenderInterface' does not implement interface member ...
error CS9044: cannot implement interface 'IPlatformRenderInterface' ...
```

This is not a missing API in the implementation assemblies. The same members
are clean `public` members in `lib/net10.0/*.dll`; the restriction exists only
in the reference surface. The workaround below has been used by
`Avalonia.Impeller` since 2026-11-17 (verified with `ilspycmd` against
`ref/net10.0/Avalonia.Base.dll`) and compiles with zero errors.

## The workaround (copy this only if you implement a backend)

In the backend project:

```xml
<ItemGroup>
  <!-- Do not take Avalonia's compile-time (ref) surface. -->
  <PackageReference Include="Avalonia" Version="12.2.1" ExcludeAssets="compile" />
  <PackageReference Include="NImpeller" Version="[3.50.0.5,3.51.0)" />
</ItemGroup>

<ItemGroup>
  <!-- Reference the implementation assemblies explicitly. The assembly
       identity is identical, so runtime binding is unchanged. -->
  <Reference Include="Avalonia.Base">
    <HintPath>$(NuGetPackageRoot)avalonia\12.2.1\lib\net10.0\Avalonia.Base.dll</HintPath>
  </Reference>
  <Reference Include="Avalonia.Controls">
    <HintPath>$(NuGetPackageRoot)avalonia\12.2.1\lib\net10.0\Avalonia.Controls.dll</HintPath>
  </Reference>
  <Reference Include="Avalonia.Markup.Xaml">
    <HintPath>$(NuGetPackageRoot)avalonia\12.2.1\lib\net10.0\Avalonia.Markup.Xaml.dll</HintPath>
  </Reference>
  <Reference Include="Avalonia.Metal">
    <HintPath>$(NuGetPackageRoot)avalonia\12.2.1\lib\net10.0\Avalonia.Metal.dll</HintPath>
  </Reference>
  <Reference Include="Avalonia.OpenGL">
    <HintPath>$(NuGetPackageRoot)avalonia\12.2.1\lib\net10.0\Avalonia.OpenGL.dll</HintPath>
  </Reference>
  <Reference Include="Avalonia.Vulkan">
    <HintPath>$(NuGetPackageRoot)avalonia\12.2.1\lib\net10.0\Avalonia.Vulkan.dll</HintPath>
  </Reference>
</ItemGroup>
```

Notes:

- `ExcludeAssets="compile"` removes only the **compile** asset. Runtime and
  native assets still flow through the package reference normally.
- The `HintPath` list must include every Avalonia assembly the backend
  implements or references at compile time. `Avalonia.Impeller` needs Base,
  Controls, Markup.Xaml, Metal, OpenGL, and Vulkan; a different backend may need
  a different subset.
- The paths are pinned to the exact Avalonia version on purpose. A version bump
  must update the `PackageReference` **and** every `HintPath` in the same
  change; otherwise assembly identity and resolved path disagree.
- This workaround is for **backend implementers**, not for applications that
  merely consume `Avalonia.Impeller`. Consumers use the normal package surface.

## Verification

```bash
dotnet restore src/Avalonia.Impeller/Avalonia.Impeller.csproj
dotnet build src/Avalonia.Impeller/Avalonia.Impeller.csproj -c Release
```

Expected: zero `CS0535`/`CS9044` errors. The `Avalonia.Impeller` contract tests
also pin the implementation members so an Avalonia version drift fails with the
member name instead of silently accepting a different interface.

## What upstream should provide

The clean fix is one of:

1. **Make the rendering-extension contracts implementable in the ref
   assemblies.** If the members are public in `lib`, the ref surface can expose
   them without changing runtime behavior.
2. **Ship a dedicated backend-extension contract assembly** (for example
   `Avalonia.Rendering.Contracts`) whose ref surface is explicitly public and
   implementable, while the stock app-facing surface stays sealed.
3. **Document the sentinel and the supported escape hatch** for the period
   before a contract assembly exists. This document is intended to be that
   upstream note.

The current `ExcludeAssets + HintPath` scheme is a community workaround, not a
stable public contract. Any official backend-extension surface should replace
it, at which point this repository will drop the HintPaths and compile against
the official contract package.

## Related upstream context

- Avalonia UI proposal/discussion: `AvaloniaUI/Avalonia#22886` (self-presenting
  Metal surfaces; same class of "third-party backend needs a public seam").
- `Avalonia.Impeller` implementation: `src/Avalonia.Impeller/Avalonia.Impeller.csproj`
  (the comments next to the package references are the source of truth for the
  current workaround).
