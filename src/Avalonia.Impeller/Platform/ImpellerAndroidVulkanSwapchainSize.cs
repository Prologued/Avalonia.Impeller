using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NImpeller;

namespace Avalonia.Impeller.Platform;

/// <summary>
/// Android Vulkan swapchain extent workaround (2026-12-21).
/// <para>
/// Root cause found in NImpeller 3.50.0.5 / Flutter 3.50.0: the interop C API
/// <c>ImpellerVulkanSwapchainCreateNew</c> constructs the internal swapchain
/// with <c>ISize::MakeWH(1, 1)</c> (<c>toolkit/interop/backend/vulkan/
/// swapchain_vk.cc</c>). On Windows/Linux <c>KHRSwapchainVK::AcquireNextDrawable
/// </c> later recovers the real surface size and recreates the swapchain;
/// that recovery is compiled out on Android (<c>#if !FML_OS_ANDROID</c>
/// in <c>khr_swapchain_vk.cc</c>) because Android surface size can be stale.
/// The C API exposes no size setter, so Android always gets a 1×1 swapchain:
/// the native draw pass sets a 1×1 viewport/scissor, geometry collapses, and
/// only a uniform fill reaches the SurfaceView.
/// </para>
/// <para>
/// The C++ base class has a public virtual <c>UpdateSurfaceSize(const ISize&amp;)
/// </c>; the interop wrapper keeps the underlying <c>KHRSwapchainVK</c> in a
/// <c>std::shared_ptr</c>. Until NImpeller grows a C size parameter/setter,
/// this bridge writes the <c>ISize</c> (<c>ISize64</c>, two int64s at offset
/// 24 after the vtable + shared_ptr impl_) to the compositor size. The next
/// <c>AcquireNextDrawable</c> sees the requested size differ from the 1×1
/// implementation and recreates the swapchain at the real extent; the
/// recursive acquire then matches and returns a full-size surface.
/// </para>
/// <para>
/// Safety: Android-only, 64-bit process only, version-pinned layout, and the
/// write is skipped unless the two size lanes currently read exactly 1 and 1.
/// If a future NImpeller changes the layout, the pre-write check fails and the
/// old behavior is kept with a diagnostic line.
/// <c>DASHSTUDIO_IMPELLER_VULKAN_SWAPCHAIN_SIZE_FIX=0</c> disables it.
/// </para>
/// </summary>
internal static unsafe class ImpellerAndroidVulkanSwapchainSize
{
    // impeller::interop::SwapchainVK layout (arm64, libstdc++/libc++ Itanium ABI):
    //   ObjectBase: vtable (8) + atomic refcount (8)
    //   ScopedObject<Context> context_ (8)                 -> offset 16
    //   std::shared_ptr<SwapchainVK> swapchain_ (16)       -> offset 24
    private const int InteropSwapchainPointerOffset = 24;

    // impeller::KHRSwapchainVK layout:
    //   vtable (8) + std::shared_ptr<KHRSwapchainImplVK> impl_ (16)
    //   ISize size_ = ISize64 { int64 width; int64 height; } -> offset 24
    private const int KhSizeFieldOffset = 24;

    private static readonly bool Enabled =
        OperatingSystem.IsAndroid()
        && Environment.Is64BitProcess
        && (Environment.GetEnvironmentVariable("DASHSTUDIO_IMPELLER_VULKAN_SWAPCHAIN_SIZE_FIX") is not ("0" or "false" or "off"));

    internal static bool TryApply(ImpellerVulkanSwapchain? swapchain, PixelSize size)
    {
        if (!Enabled || swapchain is null || size.Width <= 0 || size.Height <= 0)
            return false;

        var native = TryGetNativeHandle(swapchain);
        if (native == IntPtr.Zero)
        {
            Log("swapchain safe handle not reachable — 1×1 extent kept");
            return false;
        }

        var inner = *(IntPtr*)((byte*)native + InteropSwapchainPointerOffset);
        if (inner == IntPtr.Zero)
        {
            Log($"native swapchain 0x{native:X} has no inner KHRSwapchainVK — 1×1 extent kept");
            return false;
        }

        var sizeLane = (long*)((byte*)inner + KhSizeFieldOffset);
        if (sizeLane[0] != 1 || sizeLane[1] != 1)
        {
            Log($"inner swapchain 0x{inner:X} size lanes {sizeLane[0]}x{sizeLane[1]} are not the expected 1x1 — layout changed, not patched");
            return false;
        }

        sizeLane[0] = size.Width;
        sizeLane[1] = size.Height;
        Log($"extent 1x1 → {size.Width}x{size.Height} (NImpeller interop size workaround); next acquire recreates the KHR chain");
        return true;
    }

    private static IntPtr TryGetNativeHandle(ImpellerVulkanSwapchain swapchain)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var field = typeof(ImpellerVulkanSwapchain).GetField("_handle", F);
        if (field?.GetValue(swapchain) is SafeHandle fieldHandle)
            return fieldHandle.DangerousGetHandle();
        var property = typeof(ImpellerVulkanSwapchain).GetProperty("Handle", F);
        if (property?.GetValue(swapchain) is SafeHandle propertyHandle)
            return propertyHandle.DangerousGetHandle();
        return IntPtr.Zero;
    }

    private static void Log(string message)
        => ImpellerBackendDiagnostics.Note("surface-vk", "android swapchain: " + message);
}
