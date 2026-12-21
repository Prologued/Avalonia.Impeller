using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace Avalonia.Impeller.Platform;

/// <summary>
/// Android ANativeWindow buffer-geometry bridge (2026-12-21).
/// <para>
/// The Vulkan WSI can derive its default extent from the ANativeWindow's
/// buffer geometry, so this best-effort call aligns the native window with
/// the extent Avalonia's compositor will draw against before the
/// VkSurfaceKHR and swapchain are created. On the 2026-12-21 probe the
/// SurfaceView already reported 2400×3392 both before and after the call
/// (<c>setBuffersGeometry rc=0</c>); the actual 1×1 swapchain came from
/// NImpeller's interop C API hardcoding <c>ISize::MakeWH(1,1)</c> (fixed by
/// <see cref="ImpellerAndroidVulkanSwapchainSize"/>). Keeping the geometry
/// aligned is defensive for devices whose SurfaceView reports a placeholder
/// extent until its first layout.
/// </para>
/// <para>
/// The call is best-effort: a driver that refuses the geometry change leaves
/// the old behavior and a diagnostic line, never a thrown exception.
/// Android-only; desktop callers skip it entirely.
/// </para>
/// </summary>
internal static class ImpellerAndroidNativeWindow
{
    private const int WindowFormatRgba8888 = 1;

    [DllImport("libandroid.so", EntryPoint = "ANativeWindow_getWidth", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetWidth(IntPtr window);

    [DllImport("libandroid.so", EntryPoint = "ANativeWindow_getHeight", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetHeight(IntPtr window);

    [DllImport("libandroid.so", EntryPoint = "ANativeWindow_setBuffersGeometry", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetBuffersGeometry(IntPtr window, int width, int height, int format);

    /// <summary>Applies the compositor size to an Android SurfaceView handle.
    /// Returns the diagnostic text (also printed live) or null when the
    /// platform/handle is not Android.</summary>
    internal static string? TryApplyBuffersGeometry(IPlatformHandle handle, PixelSize size)
    {
        if (!OperatingSystem.IsAndroid()
            || handle.HandleDescriptor != "SurfaceView"
            || handle.Handle == IntPtr.Zero
            || size.Width <= 0
            || size.Height <= 0)
        {
            return null;
        }

        try
        {
            var beforeWidth = GetWidth(handle.Handle);
            var beforeHeight = GetHeight(handle.Handle);
            var rc = SetBuffersGeometry(handle.Handle, size.Width, size.Height, WindowFormatRgba8888);
            var afterWidth = GetWidth(handle.Handle);
            var afterHeight = GetHeight(handle.Handle);
            var message =
                $"android window geometry {beforeWidth}x{beforeHeight} → {afterWidth}x{afterHeight} " +
                $"(requested {size.Width}x{size.Height}, setBuffersGeometry rc={rc})";
            return message;
        }
        catch (Exception ex)
        {
            return $"android window geometry bridge threw {ex.GetType().Name}: {ex.Message}";
        }
    }
}
