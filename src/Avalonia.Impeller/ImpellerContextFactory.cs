using System.Runtime.InteropServices;
using NImpeller;

namespace Avalonia.Impeller;

/// <summary>Context backends, mirroring the three context factories of the
/// Impeller C API (<c>ImpellerContextCreateVulkanNew</c> /
/// <c>…OpenGLESNew</c> / <c>…MetalNew</c>). This is NOT the presentation-kind
/// enum — see <see cref="ImpellerBackendKind"/> for how a selected backend
/// presents to a window.</summary>
public enum ImpellerContextBackend
{
    None,
    Vulkan,
    OpenGLES,
    Metal,
}

/// <summary>
/// Per-platform <see cref="ImpellerContext"/> creation and capability probing.
/// Honesty rule: every path reports failure with a readable diagnostic and the
/// probe methods never throw.
/// <para>
/// Measured findings (2026-11-17, win-x64 test host): the Vulkan path is
/// creatable through <c>vulkan-1.dll</c>'s <c>vkGetInstanceProcAddr</c> alone
/// (Impeller builds its own instance/device); OpenGLES fails in a desktop
/// process without EGL (Impeller's reactor needs to create a GL context, and
/// handing it the opengl32 export table is not enough). Vulkan is preferred
/// on Windows.
/// </para>
/// <para>
/// Threading (stated by impeller.h): a GLES context may only be created, used
/// and reclaimed on its creating thread; Vulkan/Metal carry no such
/// restriction — under Avalonia's render-thread model only the latter two
/// fit a window backend. (Diagnostics in English since the 2026-11-21
/// upstream-alignment pass: this class is part of the package's public
/// surface and its strings land in community bug reports.)
/// </para>
/// </summary>
public static class ImpellerContextFactory
{
    /// <summary>Tries the backends in Vulkan → OpenGLES (Metal on macOS)
    /// order. Returns the first context that could be created plus the full
    /// report; disposing the context is the caller's responsibility.</summary>
    public static (ImpellerContext? Context, string[] Report) TryCreateDefault()
    {
        var report = new List<string>();

        var (vk, vkDiag) = TryCreateVulkan();
        report.Add($"Vulkan   : {(vk is not null ? "OK" : "FAIL")} — {vkDiag}");
        if (vk is not null)
            return (vk, report.ToArray());

        var (es, esDiag) = TryCreateOpenGLES();
        report.Add($"OpenGLES : {(es is not null ? "OK" : "FAIL")} — {esDiag}");
        if (es is not null)
            return (es, report.ToArray());

        var (mt, mtDiag) = TryCreateMetal();
        report.Add($"Metal    : {(mt is not null ? "OK" : "FAIL")} — {mtDiag}");
        if (mt is not null)
            return (mt, report.ToArray());

        return (null, report.ToArray());
    }

    /// <summary>Windows/Linux: loads the Vulkan loader and wraps
    /// <c>vkGetInstanceProcAddr</c> into the delegate NImpeller expects.
    /// Vulkan is the only backend in the Impeller C API that builds its own
    /// instance/device.</summary>
    public static (ImpellerContext? Context, string Diagnostics) TryCreateVulkan(bool enableValidation = false)
    {
        if (OperatingSystem.IsMacOS())
            return (null, "Vulkan on macOS requires MoltenVK; not probed here (use the Metal path).");

        var candidates = OperatingSystem.IsWindows()
            ? new[] { "vulkan-1.dll" }
            : new[] { "libvulkan.so.1", "libvulkan.so" };
        foreach (var lib in candidates)
        {
            if (!NativeLibrary.TryLoad(lib, out var handle))
                continue;
            try
            {
                var proc = NativeLibrary.GetExport(handle, "vkGetInstanceProcAddr");
                var fn = Marshal.GetDelegateForFunctionPointer<VkGetInstanceProcAddr>(proc);
                var context = ImpellerContext.CreateVulkanNew(
                    (instance, name) => ImpellerVulkanPipelineGate.GetProcAddress(
                        instance, name, () => fn(instance, name)),
                    enableValidation);
                return context is null
                    ? (null, $"{lib}: CreateVulkanNew returned null (loader loaded but context creation failed; see process stderr for details).")
                    : (context, $"{lib}: vkGetInstanceProcAddr → context created.");
            }
            catch (Exception ex)
            {
                return (null, $"{lib}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return (null, "No Vulkan loader found (" + string.Join("/", candidates) + ") — this machine's drivers do not provide Vulkan.");
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
    private delegate IntPtr VkGetInstanceProcAddr(IntPtr instance, string name);

    /// <summary>OpenGLES: requires the process to provide EGL
    /// (libEGL/ANGLE). A desktop-native opengl32 export table only carries
    /// GL 1.1, and Impeller's reactor usually fails to build an ES context
    /// with it — reported honestly.</summary>
    public static (ImpellerContext? Context, string Diagnostics) TryCreateOpenGLES()
    {
        if (OperatingSystem.IsMacOS())
            return (null, "No OpenGLES backend on macOS (use Metal).");

        var candidates = OperatingSystem.IsWindows()
            ? new[] { "libEGL.dll", "opengl32.dll" }
            : new[] { "libEGL.so.1", "libEGL.so" };
        foreach (var lib in candidates)
        {
            if (!NativeLibrary.TryLoad(lib, out var handle))
                continue;
            try
            {
                if (!NativeLibrary.TryGetExport(handle, "eglGetProcAddress", out var export) &&
                    !NativeLibrary.TryGetExport(handle, "wglGetProcAddress", out export) &&
                    !NativeLibrary.TryGetExport(handle, "glXGetProcAddress", out export))
                {
                    return (null, $"{lib}: library loaded but has no egl/wgl/glX GetProcAddress export.");
                }

                var fn = Marshal.GetDelegateForFunctionPointer<ProcAddressByName>(export);
                var context = ImpellerContext.CreateOpenGLESNew(name => fn(name));
                return context is null
                    ? (null, $"{lib}: CreateOpenGLESNew returned null (the reactor could not create an ES context — usually missing EGL/ANGLE or an export table that is too thin).")
                    : (context, $"{lib}: context created.");
            }
            catch (Exception ex)
            {
                return (null, $"{lib}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return (null, "No EGL/GLES loader found (" + string.Join("/", candidates) + ").");
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
    private delegate IntPtr ProcAddressByName(string name);

    /// <summary>macOS Metal (own system device); other platforms say so
    /// honestly.</summary>
    public static (ImpellerContext? Context, string Diagnostics) TryCreateMetal()
    {
        if (!OperatingSystem.IsMacOS())
            return (null, "Metal is macOS-only.");
        try
        {
            var context = ImpellerContext.CreateMetalNew();
            return context is null
                ? (null, "CreateMetalNew returned null.")
                : (context, "Metal context created.");
        }
        catch (Exception ex)
        {
            return (null, $"CreateMetalNew threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Capability report for all backends (multi-line, for
    /// diagnostics output / test logs; the probe contexts are created and
    /// disposed immediately).</summary>
    public static string Probe()
    {
        var (vk, vkDiag) = TryCreateVulkan();
        vk?.Dispose();
        var (es, esDiag) = TryCreateOpenGLES();
        es?.Dispose();
        var (mt, mtDiag) = TryCreateMetal();
        mt?.Dispose();
        return string.Join(Environment.NewLine, new[]
        {
            $"Vulkan   : {(vk is not null ? "available" : "unavailable")} — {vkDiag}",
            $"OpenGLES : {(es is not null ? "available" : "unavailable")} — {esDiag}",
            $"Metal    : {(mt is not null ? "available" : "unavailable")} — {mtDiag}",
            "GLES threading: impeller.h states GLES contexts are usable only on their creating thread (Vulkan/Metal have no such restriction)",
        });
    }
}
