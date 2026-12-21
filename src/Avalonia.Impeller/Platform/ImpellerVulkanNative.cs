using System.Runtime.InteropServices;
using System.Text;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// Vulkan P/Invoke 面（零静态链接）——2026-11-19 Vulkan 统一呈现车道。
//
// 事实来源（全部实证，勿凭记忆改动）：
//  * 每个函数都经 vkGetInstanceProcAddr(instance, name) 动态解析（Vulkan 规范的
//    标准两段式：loader 导出的 vkGetInstanceProcAddr 先解析自身，Impeller
//    context 自建 VkInstance 之后，实例扩展函数（vkCreateWin32SurfaceKHR 等）
//    必须用 Impeller 的 Vk_instance 再解析一次——规范要求 instance 级扩展函数
//    只有在该 instance 创建时启用扩展才返回非 NULL。swapchain 表面必须用
//    Impeller 自己的 instance 建（GetVulkanInfo 返回 Vk_instance 的设计意图），
//    跨 instance 的 VkSurfaceKHR 是未定义行为。
//    实证 2026-11-19 win-x64（.vkrecon/vkdemo）：vkGetInstanceProcAddr
//    (Impeller_instance, "vkCreateWin32SurfaceKHR") 返回非 NULL、建表面
//    rc=VK_SUCCESS、VulkanSwapchainCreateNew/AcquireNextSurfaceNew 正常——
//    NImpeller 3.50.0.1 的 instance 启用了窗口系统扩展，且 swapchain 链路
//    在真机可用（R2 车道只审过 API 面，从未跑通过）。
//  * sType 值（Vulkan 头）：win32=1000009000 / xlib=1000004000 / xcb=1000005000
//    / wayland=1000002000 / android=1000008000。
//  * 句柄映射（Avalonia 12.1.1 IL 实证，各平台窗口把句柄放进 surfaces 枚举）：
//    - Win32：WindowImpl.WindowImplPlatformHandle（"HWND"，Handle=Hwnd）
//    - X11/XWayland：X11Window.SurfacePlatformHandle（"XID"，Handle=_renderHandle
//      ——与 EglGlPlatformSurface 用的同一个渲染子窗口）；Display* 不经公开面
//      给出，本文件用 XOpenDisplay(NULL) 另开一条到同一 X server 的连接
//      （窗口 ID 是 server 全局资源，跨连接引用合法；官方 VulkanSupport 也是
//      这种模式，只是复用了 Avalonia 自己的连接）。
//    - Android：InvalidationAwareSurfaceView（"SurfaceView"，Handle 是
//      ANativeWindow_fromSurface 的返回值——无需 JNI，Avalonia 已做转换并持有
//      引用；官方 AndroidVulkanSurface 直接把它塞进
//      VkAndroidSurfaceCreateInfoKHR.window）。
//    - macOS（车道 B，2026-11-20）：contentView 的 IPlatformHandle（描述符
//      "NSView"）。vkCreateMetalSurfaceEXT（VK_EXT_metal_surface，实例级扩展、
//      同一两段式解析）要的不是视图而是它上面的 CAMetalLayer——Avalonia 公开
//      API 不给 layer，Platform/Mac/ImpellerMacMetalLayer.cs 经 ObjC runtime
//      自建并挂载，窗口表面把 **layer 指针**（不是 NSView）送进
//      VkMetalSurfaceCreateInfoEXT.pLayer。loader 侧 macOS 候选 =
//      libvulkan.1.dylib / libvulkan.dylib / libMoltenVK.dylib（MoltenVK
//      以 ICD 或裸 loader 两种形态存在，ImpellerMacMoltenVk 负责建 context）。
// ============================================================================

/// <summary>Process-wide Vulkan loader handle. Loaded once (the loader library
/// is reference-counted by the OS loader; re-loading returns the same module),
/// then every function resolves through the instance's
/// <c>vkGetInstanceProcAddr</c>. Never freed — module lifetime == process
/// lifetime, same policy as the impeller native library probe.</summary>
public static class ImpellerVulkanLibrary
{
    /// <summary>Test seam: overrides the candidate loader names per platform
    /// (headless tests cannot flip OperatingSystem).</summary>
    internal static Func<string[]>? LoaderNamesOverrideForTests;

    private static readonly object Gate = new();
    private static IntPtr _loader;
    private static VkGetInstanceProcAddrDelegate? _getProcAddress;

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
    private delegate IntPtr VkGetInstanceProcAddrDelegate(IntPtr instance, string name);

    /// <summary>The loader candidate that actually loaded (null before a
    /// successful <see cref="TryLoad"/>). Diagnostics and the MoltenVK lane
    /// report this so "loader missing" names the concrete shape tried.</summary>
    internal static string? LoadedName { get; private set; }

    /// <summary>The platform's Vulkan loader candidates. Android ships
    /// <c>libvulkan.so</c> (no <c>.1</c>); Linux desktops ship
    /// <c>libvulkan.so.1</c> (ldconfig) and sometimes a plain <c>.so</c>;
    /// Windows ships <c>vulkan-1.dll</c> (system32 or the ICD loader).
    /// macOS (lane B, 2026-11-20): the SDK loader <c>libvulkan.1.dylib</c>
    /// with MoltenVK as ICD, or the bare ICD-as-loader
    /// <c>libMoltenVK.dylib</c> (it exports vkGetInstanceProcAddr itself).</summary>
    internal static string[] LoaderNames()
        => LoaderNamesOverrideForTests is { } names
            ? names()
            : LoaderNamesFor(
                OperatingSystem.IsWindows(),
                OperatingSystem.IsLinux() || OperatingSystem.IsAndroid(),
                OperatingSystem.IsMacOS());

    /// <summary>Pure per-platform candidate table (headless-testable — the
    /// production wrapper cannot flip OperatingSystem).</summary>
    internal static string[] LoaderNamesFor(bool isWindows, bool isLinuxLike, bool isMacOS)
    {
        if (isWindows)
            return new[] { "vulkan-1.dll" };
        if (isLinuxLike)
            return new[] { "libvulkan.so.1", "libvulkan.so" };
        if (isMacOS)
            return new[] { "libvulkan.1.dylib", "libvulkan.dylib", "libMoltenVK.dylib" };
        // Browser and anything else: no loader exists — the empty list feeds
        // the honest "not loadable (none for this platform)" diagnostic.
        return Array.Empty<string>();
    }

    /// <summary>Loads the Vulkan loader into the process and caches the
    /// <c>vkGetInstanceProcAddr</c> entry. Idempotent; best-effort never
    /// throws (every failure comes back as a reason string).</summary>
    public static bool TryLoad(out string reason)
    {
        lock (Gate)
        {
            if (_loader != IntPtr.Zero)
            {
                reason = "";
                return true;
            }

            var tried = new List<string>();
            foreach (var name in LoaderNames())
            {
                tried.Add(name);
                if (!NativeLibrary.TryLoad(name, out var handle))
                    continue;
                if (!NativeLibrary.TryGetExport(handle, "vkGetInstanceProcAddr", out var export))
                {
                    tried[^1] += " (loaded but vkGetInstanceProcAddr export missing)";
                    continue;
                }
                _loader = handle;
                _getProcAddress = Marshal.GetDelegateForFunctionPointer<VkGetInstanceProcAddrDelegate>(export);
                LoadedName = name;
                ImpellerBackendDiagnostics.Note("vk-loader",
                    $"loaded '{name}' (0x{handle:X}), vkGetInstanceProcAddr resolved");
                reason = "";
                return true;
            }

            reason = "Vulkan loader not loadable (tried: " +
                (tried.Count == 0 ? "(none for this platform)" : string.Join(" | ", tried)) +
                ") — driver/ICD loader missing";
            ImpellerBackendDiagnostics.Note("vk-loader", $"FAILED: {reason}");
            return false;
        }
    }

    /// <summary>Resolves a Vulkan function through
    /// <c>vkGetInstanceProcAddr(instance, name)</c>. The two-phase rule: pass
    /// <see cref="IntPtr.Zero"/> to look up loader-level functions, and the
    /// Impeller context's <c>Vk_instance</c> (from
    /// <see cref="NImpeller.ImpellerContext.GetVulkanInfo()"/>) for everything
    /// else — instance-extension functions return NULL unless that instance
    /// enabled the extension, which is exactly the honest gate we want.</summary>
    public static IntPtr GetProcAddress(IntPtr instance, string name)
    {
        lock (Gate)
        {
            if (_getProcAddress is null)
                return IntPtr.Zero;
            return _getProcAddress(instance, name);
        }
    }
}

/// <summary>The VkSurfaceKHR creation half: per-platform create-info structs,
/// the delegates resolved through the instance, and the window-handle dispatch.
/// Everything is pure enough to test with fake native function pointers
/// (delegates marshaled to pointers exercise the real struct marshaling).</summary>
public static class ImpellerVulkanNative
{
    // Vulkan constants (no headers in managed land — pinned to the 12.1.1-era
    // Vulkan 1.3 core / KHR surface values).
    internal const uint VkResultSuccess = 0;

    internal const int StypeWin32SurfaceCreateInfoKhr = 1000009000;
    internal const int StypeXlibSurfaceCreateInfoKhr = 1000004000;
    internal const int StypeXcbSurfaceCreateInfoKhr = 1000005000;
    // Wayland is 1000006000 in vulkan_core.h (VK_KHR_display=ext3 owns
    // 1000002000; the previous 1000002000 here was a dormant mispin — the
    // struct was never marshaled because Wayland windows dispatch to the XID
    // path. Corrected while pinning the metal constant, same header pass.)
    internal const int StypeWaylandSurfaceCreateInfoKhr = 1000006000;
    internal const int StypeAndroidSurfaceCreateInfoKhr = 1000008000;
    // VK_STRUCTURE_TYPE_METAL_SURFACE_CREATE_INFO_EXT (VK_EXT_metal_surface,
    // extension #122) = 1000217000 —— **注册表头文件真值，不是公式的推导值**。
    //   * fix-2（2026-11-22）勘误：下方原注释把 Vulkan 的"扩展枚举分配公式"
    //     （value = 1000000000 + 1000×(N−1) + offset）当成全局规律，算出
    //     "1000000000 + 1000×121 = 1000217000"——该算式本身就不成立（=1000121000）。
    //     真相：枚举块按注册时的块号带外分配，扩展号与块号**不全局线性**；
    //     线性公式只对本文件这五个第一批 KHR WSI 常量（同厂商连续段）成立，
    //     且 win32 值 1000009000 已于 2026-11-19 win-x64 真机实证
    //     （vkCreateWin32SurfaceKHR 以该 sType 返回 VK_SUCCESS——驱动会校验
    //     sType，错值不可能成功）：win32=ext#10→1000009000 ✓ xlib=ext#5→
    //     1000004000 ✓ xcb=ext#6→1000005000 ✓ wayland=ext#7→1000006000 ✓
    //     android=ext#9→1000008000 ✓。
    //   * metal 值的独立复核：KhronosGroup/Vulkan-Headers 的 vulkan_metal.h /
    //     vulkan_core.h 里 VK_STRUCTURE_TYPE_METAL_SURFACE_CREATE_INFO_EXT =
    //     1000217000（2026-11-22 核对）。VkMetalSurfaceCreateInfoEXT 的成员
    //     （sType/pNext/flags(reserved)/pLayer）经 spec man page 实拉确证。
    // 真机 vkCreateMetalSurfaceEXT 返回 VK_SUCCESS 即端到端确认（实机清单
    // 第 1 条的既有内容）。
    internal const int StypeMetalSurfaceCreateInfoExt = 1000217000;

    /// <summary>The create-info struct every KHR window-system surface shares
    /// by shape (sType int, pNext, flags uint, two pointers) — x64 layout with
    /// the default Pack(8) matches the native structs field for field.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VkWin32SurfaceCreateInfoKHR
    {
        public int SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr HInstance;
        public IntPtr Hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VkXlibSurfaceCreateInfoKHR
    {
        public int SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr Display;
        public IntPtr Window;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VkWaylandSurfaceCreateInfoKHR
    {
        public int SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr Display;
        public IntPtr Surface;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VkAndroidSurfaceCreateInfoKHR
    {
        public int SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr Window; // ANativeWindow*
    }

    /// <summary>VkMetalSurfaceCreateInfoEXT (VK_EXT_metal_surface): the only
    /// payload is the CAMetalLayer pointer. Same shape as the KHR
    /// create-infos above (sType int, pNext, flags, one pointer) — x64 Pack(8)
    /// matches field for field.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VkMetalSurfaceCreateInfoEXT
    {
        public int SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr PLayer; // const CAMetalLayer* — NOT an NSView
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkCreateWin32SurfaceKHRDelegate(
        IntPtr instance, ref VkWin32SurfaceCreateInfoKHR info, IntPtr allocator, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkCreateXlibSurfaceKHRDelegate(
        IntPtr instance, ref VkXlibSurfaceCreateInfoKHR info, IntPtr allocator, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkCreateWaylandSurfaceKHRDelegate(
        IntPtr instance, ref VkWaylandSurfaceCreateInfoKHR info, IntPtr allocator, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkCreateAndroidSurfaceKHRDelegate(
        IntPtr instance, ref VkAndroidSurfaceCreateInfoKHR info, IntPtr allocator, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkCreateMetalSurfaceEXTDelegate(
        IntPtr instance, ref VkMetalSurfaceCreateInfoEXT info, IntPtr allocator, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void VkDestroySurfaceKHRDelegate(IntPtr instance, IntPtr surface, IntPtr allocator);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkEnumeratePhysicalDevicesDelegate(IntPtr instance, ref uint count, IntPtr devices);

    /// <summary>Header view of VkPhysicalDeviceProperties. CRITICAL: the
    /// native function writes the WHOLE struct (deviceName[256] +
    /// pipelineCacheUUID[16] + the ~500-byte limits block + sparseProperties ≈
    /// 560 bytes total) — the managed struct must allocate room for ALL of it
    /// or the native write overruns the marshaling stub's stack slot and the
    /// GS cookie kill-fasts the process (coreclr 0xC0000409, no managed
    /// exception — 2026-11-19 real crash, found via Event Viewer's faulting
    /// module). The tail is read-only padding.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct VkPhysicalDevicePropertiesHeader
    {
        public uint ApiVersion;
        public uint DriverVersion;
        public uint VendorId;
        public uint DeviceId;
        public uint DeviceType;
        public fixed byte DeviceName[256];
        public fixed byte NativeTail[1024]; // absorbs limits + sparseProperties writes
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void VkGetPhysicalDevicePropertiesDelegate(
        IntPtr physicalDevice, ref VkPhysicalDevicePropertiesHeader properties);

    /// <summary>Which window-system handle descriptor a
    /// <see cref="ImpellerWindowSystem"/> maps to. The ONE dispatch table —
    /// <see cref="ImpellerVulkanWindowSurface.TryFindNativeHandle"/> and the
    /// deep probe both route through it so the window path and the probe can
    /// never disagree (the 2026-11-19 WSLg lesson, lifted into a shared
    /// function). Empty string = no bridge.</summary>
    public static string DescriptorFor(ImpellerWindowSystem windowSystem) => windowSystem switch
    {
        ImpellerWindowSystem.Win32 => "HWND",
        // X11 window AND a Wayland session (XWayland client): the window is
        // X11 either way — Avalonia 12.1.1 has no native-Wayland window backend.
        ImpellerWindowSystem.X11 => "XID",
        ImpellerWindowSystem.Wayland => "XID",
        ImpellerWindowSystem.Android => "SurfaceView",
        // Lane B: Avalonia.Native exposes the contentView as "NSView"; the
        // pointer handed to the Vulkan boundary is the DERIVED CAMetalLayer
        // (see ImpellerMacMetalLayer), not the view itself.
        ImpellerWindowSystem.Cocoa => "NSView",
        _ => "",
    };

    /// <summary>Which vkCreate…Surface function a handle descriptor maps to.
    /// Pure; testable without any loader. Returns false for descriptors this
    /// bridge does not speak (with the reason saying so).
    /// <para>"NSView" maps to <c>vkCreateMetalSurfaceEXT</c> (VK_EXT_metal_surface
    /// — lane B). The native handle for that descriptor must be the
    /// CAMetalLayer*, derived upstream by
    /// <see cref="ImpellerMacMetalLayer.TryEnsureMetalLayer"/> from the NSView
    /// the window actually exposed.</para></summary>
    public static bool SurfaceFunctionForDescriptor(string descriptor, out string function, out string reason)
    {
        switch (descriptor)
        {
            case "HWND":
                function = "vkCreateWin32SurfaceKHR";
                reason = "";
                return true;
            case "XID":
                function = "vkCreateXlibSurfaceKHR";
                reason = "";
                return true;
            case "SurfaceView":
                function = "vkCreateAndroidSurfaceKHR";
                reason = "";
                return true;
            case "NSView":
                function = "vkCreateMetalSurfaceEXT";
                reason = "";
                return true;
            default:
                function = "";
                reason = $"handle descriptor '{descriptor}' has no Vulkan surface bridge " +
                         "(bridged descriptors: HWND, XID, SurfaceView, NSView)";
                return false;
        }
    }

    /// <summary>Creates a VkSurfaceKHR from the window's native handle using
    /// the given <paramref name="resolve"/> (production: the Impeller
    /// instance's vkGetInstanceProcAddr via
    /// <see cref="ImpellerVulkanLibrary.GetProcAddress"/>; tests: fake
    /// delegates marshaled to pointers). <paramref name="display"/> carries
    /// the X11 <c>Display*</c> for the XID path (Win32/Android/NSView ignore
    /// it). For "NSView" the <paramref name="nativeHandle"/> is the derived
    /// CAMetalLayer* (see <see cref="SurfaceFunctionForDescriptor"/>).
    /// Returns false with a plain-English reason on every failure — a NULL
    /// function pointer means the instance did not enable the platform's WSI
    /// extension, which is reported verbatim.</summary>
    public static bool TryCreateSurfaceKHR(
        IntPtr instance,
        string descriptor,
        IntPtr nativeHandle,
        IntPtr display,
        Func<string, IntPtr> resolve,
        out IntPtr surfaceKhr,
        out string reason)
    {
        surfaceKhr = IntPtr.Zero;
        ArgumentNullException.ThrowIfNull(resolve);

        if (instance == IntPtr.Zero)
        {
            reason = "VkInstance is null (Impeller context did not report Vulkan info)";
            return false;
        }
        if (nativeHandle == IntPtr.Zero)
        {
            reason = $"native window handle is null (descriptor '{descriptor}')";
            return false;
        }
        if (!SurfaceFunctionForDescriptor(descriptor, out var function, out reason))
            return false;

        var proc = resolve(function);
        if (proc == IntPtr.Zero)
        {
            reason = $"vkGetInstanceProcAddr(instance, \"{function}\") returned NULL — " +
                     $"the VkInstance does not have the platform WSI extension enabled";
            return false;
        }

        try
        {
            int rc;
            switch (descriptor)
            {
                case "HWND":
                {
                    var fn = Marshal.GetDelegateForFunctionPointer<VkCreateWin32SurfaceKHRDelegate>(proc);
                    var info = new VkWin32SurfaceCreateInfoKHR
                    {
                        SType = StypeWin32SurfaceCreateInfoKhr,
                        HInstance = GetModuleHandleW(null),
                        Hwnd = nativeHandle,
                    };
                    rc = fn(instance, ref info, IntPtr.Zero, out surfaceKhr);
                    break;
                }
                case "XID":
                {
                    if (display == IntPtr.Zero)
                    {
                        reason = "XID path requires a Display* (XOpenDisplay failed or was not passed)";
                        return false;
                    }
                    var fn = Marshal.GetDelegateForFunctionPointer<VkCreateXlibSurfaceKHRDelegate>(proc);
                    var info = new VkXlibSurfaceCreateInfoKHR
                    {
                        SType = StypeXlibSurfaceCreateInfoKhr,
                        Display = display,
                        Window = nativeHandle,
                    };
                    rc = fn(instance, ref info, IntPtr.Zero, out surfaceKhr);
                    break;
                }
                case "SurfaceView":
                {
                    var fn = Marshal.GetDelegateForFunctionPointer<VkCreateAndroidSurfaceKHRDelegate>(proc);
                    var info = new VkAndroidSurfaceCreateInfoKHR
                    {
                        SType = StypeAndroidSurfaceCreateInfoKhr,
                        Window = nativeHandle, // ANativeWindow* — Avalonia's handle already IS one
                    };
                    rc = fn(instance, ref info, IntPtr.Zero, out surfaceKhr);
                    break;
                }
                case "NSView":
                {
                    // The descriptor names what the WINDOW exposed; the pointer
                    // at this boundary is the CAMetalLayer derived from it
                    // (ImpellerMacMetalLayer). MoltenVK sizes the swapchain
                    // from the layer's drawableSize — the callers keep that in
                    // lockstep before VulkanSwapchainCreateNew.
                    var fn = Marshal.GetDelegateForFunctionPointer<VkCreateMetalSurfaceEXTDelegate>(proc);
                    var info = new VkMetalSurfaceCreateInfoEXT
                    {
                        SType = StypeMetalSurfaceCreateInfoExt,
                        PLayer = nativeHandle,
                    };
                    rc = fn(instance, ref info, IntPtr.Zero, out surfaceKhr);
                    break;
                }
                default:
                    reason = $"descriptor '{descriptor}' unreachable after the mapping gate";
                    return false;
            }

            if (rc != (int)VkResultSuccess || surfaceKhr == IntPtr.Zero)
            {
                reason = $"{function} returned VkResult={rc} (0=VK_SUCCESS), surface=0x{surfaceKhr:X}";
                return false;
            }
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"{function} marshaling/call failed: {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Destroys a VkSurfaceKHR created by
    /// <see cref="TryCreateSurfaceKHR"/>. <b>Ownership warning</b> (verified
    /// 2026-11-19): once a surface has been handed to
    /// <c>ImpellerContext.VulkanSwapchainCreateNew</c>, the resulting
    /// swapchain's Dispose CONSUMES it — calling this afterwards is a double
    /// destroy (heap corruption → coreclr 0xC0000409 fail-fast, no managed
    /// exception). Only call this for surfaces NOT handed to a swapchain (or
    /// on a creation failure where the interop wrapper never materialized).
    /// Best effort — a failing destroy is noted, never thrown.</summary>
    public static void DestroySurfaceKHR(IntPtr instance, IntPtr surfaceKhr)
    {
        if (instance == IntPtr.Zero || surfaceKhr == IntPtr.Zero)
            return;
        try
        {
            var proc = ImpellerVulkanLibrary.GetProcAddress(instance, "vkDestroySurfaceKHR");
            if (proc == IntPtr.Zero)
            {
                ImpellerBackendDiagnostics.Note("vk-surface",
                    "vkDestroySurfaceKHR unavailable — surface handle leaked (loader gone?)");
                return;
            }
            var fn = Marshal.GetDelegateForFunctionPointer<VkDestroySurfaceKHRDelegate>(proc);
            fn(instance, surfaceKhr, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("vk-surface",
                $"destroy failed ({ex.GetType().Name}: {ex.Message}) — surface handle leaked");
        }
    }

    /// <summary>Probe diagnostics: how many physical devices does the instance
    /// see, and what is the first one called (core functions, count-only
    /// query). Never throws; every failure degrades to "(unavailable)".</summary>
    public static string DescribePhysicalDevices(IntPtr instance)
    {
        try
        {
            if (instance == IntPtr.Zero)
                return "(no instance)";
            var enumProc = ImpellerVulkanLibrary.GetProcAddress(instance, "vkEnumeratePhysicalDevices");
            if (enumProc == IntPtr.Zero)
                return "(vkEnumeratePhysicalDevices unavailable)";
            var enumDevices = Marshal.GetDelegateForFunctionPointer<VkEnumeratePhysicalDevicesDelegate>(enumProc);

            uint count = 0;
            if (enumDevices(instance, ref count, IntPtr.Zero) != (int)VkResultSuccess || count == 0)
                return "(0 devices)";

            var devices = new IntPtr[count];
            var pinned = GCHandle.Alloc(devices, GCHandleType.Pinned);
            try
            {
                if (enumDevices(instance, ref count, pinned.AddrOfPinnedObject()) != (int)VkResultSuccess)
                    return "(device enumeration failed)";
            }
            finally
            {
                pinned.Free();
            }

            var propsProc = ImpellerVulkanLibrary.GetProcAddress(instance, "vkGetPhysicalDeviceProperties");
            if (propsProc == IntPtr.Zero || devices[0] == IntPtr.Zero)
                return $"{count} device(s)";
            var getProps = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDevicePropertiesDelegate>(propsProc);
            var props = new VkPhysicalDevicePropertiesHeader();
            getProps(devices[0], ref props);
            // A fixed-size buffer member of a stack local is already pinned —
            // dereference it directly (CS0213 forbids the redundant fixed).
            unsafe
            {
                var deviceName = Encoding.UTF8.GetString(props.DeviceName, 256).TrimEnd('\0');
                return $"{count} device(s), first: '{deviceName}' (api={props.ApiVersion >> 22}.{(props.ApiVersion >> 12) & 0x3FF}.{props.ApiVersion & 0xFFF})";
            }
        }
        catch (Exception ex)
        {
            return $"(physical device query failed: {ex.GetType().Name})";
        }
    }

    // ---- 实例扩展/分层枚举（启用链，2026-11-21 平台+macOS 车道） -----------
    //
    // 背景：NImpeller 3.50.0.1 的 ImpellerContext.CreateVulkanNew 只有
    // (getProcAddress, enableValidation) 两个重载；底层
    // ImpellerContextCreateVulkanNew(version, ImpellerContextVulkanSettings*)
    // 的 settings 结构（ildasm 实证，docs/audit/2026-11-21 平台车道报告）只有
    // User_data / Proc_address_callback / Enable_vulkan_validation 三个字段——
    // **引擎自建 VkInstance 的扩展清单不经任何参数外露**，也就没有"把
    // VK_EXT_metal_surface 加进请求"的 C 面。启用链因此落在观测侧：请求表
    // （每个描述符需要哪个实例扩展）+ loader 层枚举
    // （vkEnumerateInstanceExtensionProperties，instance=NULL 可解析）+
    // 实例启用判定（该扩展的 vkCreate<平台>Surface 函数经 Impeller 自己的
    // instance 解析是否非 NULL——规范要求启用实例扩展后其实例级函数才可
    // 解析）。vkdeep 探针把两者打进同一行 ProbeLog（ImpellerVulkanProbe）。

    /// <summary>VkExtensionProperties：extensionName[VK_MAX_EXTENSION_NAME_SIZE=256]
    /// + specVersion（uint）。布局见 vulkan_core.h；260 字节无尾部填充。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct VkExtensionProperties
    {
        public fixed byte ExtensionName[256];
        public uint SpecVersion;
    }

    /// <summary>VkLayerProperties：layerName[256] + specVersion +
    /// implementationVersion + description[256]，共 520 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct VkLayerProperties
    {
        public fixed byte LayerName[256];
        public uint SpecVersion;
        public uint ImplementationVersion;
        public fixed byte Description[256];
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkEnumerateInstanceExtensionPropertiesDelegate(
        IntPtr layerName, ref uint count, IntPtr properties);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int VkEnumerateInstanceLayerPropertiesDelegate(ref uint count, IntPtr properties);

    /// <summary>Which instance extension a handle descriptor's
    /// vkCreate&lt;platform&gt;Surface function requires the VkInstance to have
    /// enabled — the ONE per-platform request table of the enablement chain.
    /// Pure; empty string for descriptors without a bridge.</summary>
    public static string RequiredWsiExtensionForDescriptor(string descriptor) => descriptor switch
    {
        "HWND" => "VK_KHR_win32_surface",
        "XID" => "VK_KHR_xlib_surface",
        "SurfaceView" => "VK_KHR_android_surface",
        // VK_EXT_metal_surface（ext 122）：vkCreateMetalSurfaceEXT 的启用门。
        "NSView" => "VK_EXT_metal_surface",
        _ => "",
    };

    /// <summary>The layer Impeller's enableValidation path asks the loader for
    /// (MoltenVK/Vulkan SDK distribute it; a machine without it must not
    /// swallow the request silently — the probe names it).</summary>
    public const string ValidationLayerName = "VK_LAYER_KHRONOS_validation";

    /// <summary>Composes the one-line WSI-extension readiness diagnostic the
    /// vkdeep probe prints per platform. Pure so tests pin the exact shape
    /// the machine checklist reads.</summary>
    public static string DescribeWsiExtensionReadiness(
        string descriptor, bool loaderListsExtension, bool instanceEnabled)
    {
        var extension = RequiredWsiExtensionForDescriptor(descriptor);
        if (extension.Length == 0)
            return $"wsi-extension: descriptor '{descriptor}' has no bridge — nothing to request";
        return $"{extension}: loader-listed={(loaderListsExtension ? "True" : "False")}, " +
               $"enabled-on-Impeller-VkInstance={(instanceEnabled ? "True" : "False")}" +
               (instanceEnabled
                   ? ""
                   : loaderListsExtension
                       ? " (loader offers it but Impeller's VkInstance did NOT enable it — route over on this engine build)"
                       : " (loader does not even list it — driver/loader too old or wrong ICD)");
    }

    /// <summary>Loader-level instance-extension enumeration
    /// (vkEnumerateInstanceExtensionProperties with pLayerName=NULL — a
    /// loader export, resolvable with instance=NULL). Never throws; on any
    /// failure the reason names the step (a broken loader is reported, not
    /// swallowed).</summary>
    public static string[] TryEnumerateInstanceExtensions(out string reason)
    {
        reason = "";
        try
        {
            var proc = ImpellerVulkanLibrary.GetProcAddress(IntPtr.Zero, "vkEnumerateInstanceExtensionProperties");
            if (proc == IntPtr.Zero)
            {
                reason = "vkEnumerateInstanceExtensionProperties resolves to NULL at loader level";
                return Array.Empty<string>();
            }
            var fn = Marshal.GetDelegateForFunctionPointer<VkEnumerateInstanceExtensionPropertiesDelegate>(proc);

            uint count = 0;
            var rc = fn(IntPtr.Zero, ref count, IntPtr.Zero);
            if (rc != (int)VkResultSuccess)
            {
                reason = $"vkEnumerateInstanceExtensionProperties(count query) returned VkResult={rc}";
                return Array.Empty<string>();
            }
            if (count == 0)
                return Array.Empty<string>();

            // VkExtensionProperties = 256 name bytes + 4 specVersion, no
            // padding (260/element); the byte view avoids sizeof on a fixed-
            // buffer struct outside unsafe code.
            var buffer = new byte[count * 260];
            var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                rc = fn(IntPtr.Zero, ref count, pinned.AddrOfPinnedObject());
                if (rc != (int)VkResultSuccess)
                {
                    reason = $"vkEnumerateInstanceExtensionProperties(fill) returned VkResult={rc}";
                    return Array.Empty<string>();
                }
                unsafe
                {
                    var names = new string[count];
                    var basePtr = (byte*)pinned.AddrOfPinnedObject();
                    const int elementSize = 260;
                    for (uint i = 0; i < count; i++)
                    {
                        var p = basePtr + (long)i * elementSize;
                        var len = 0;
                        while (len < 256 && p[len] != 0) len++;
                        names[i] = Encoding.UTF8.GetString(p, len);
                    }
                    return names;
                }
            }
            finally
            {
                pinned.Free();
            }
        }
        catch (Exception ex)
        {
            reason = $"extension enumeration threw {ex.GetType().Name}: {ex.Message}";
            return Array.Empty<string>();
        }
    }

    /// <summary>Loader-level instance-layer enumeration
    /// (vkEnumerateInstanceLayerProperties). Same contract as
    /// <see cref="TryEnumerateInstanceExtensions"/> — never throws, failures
    /// come back as the reason (a validation layer that vanished must be
    /// named, not swallowed).</summary>
    public static string[] TryEnumerateInstanceLayers(out string reason)
    {
        reason = "";
        try
        {
            var proc = ImpellerVulkanLibrary.GetProcAddress(IntPtr.Zero, "vkEnumerateInstanceLayerProperties");
            if (proc == IntPtr.Zero)
            {
                reason = "vkEnumerateInstanceLayerProperties resolves to NULL at loader level";
                return Array.Empty<string>();
            }
            var fn = Marshal.GetDelegateForFunctionPointer<VkEnumerateInstanceLayerPropertiesDelegate>(proc);

            uint count = 0;
            var rc = fn(ref count, IntPtr.Zero);
            if (rc != (int)VkResultSuccess)
            {
                reason = $"vkEnumerateInstanceLayerProperties(count query) returned VkResult={rc}";
                return Array.Empty<string>();
            }
            if (count == 0)
                return Array.Empty<string>();

            var buffer = new byte[count * 520]; // VkLayerProperties element size
            var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                rc = fn(ref count, pinned.AddrOfPinnedObject());
                if (rc != (int)VkResultSuccess)
                {
                    reason = $"vkEnumerateInstanceLayerProperties(fill) returned VkResult={rc}";
                    return Array.Empty<string>();
                }
                unsafe
                {
                    var names = new string[count];
                    var basePtr = (byte*)pinned.AddrOfPinnedObject();
                    const int elementSize = 520;
                    for (uint i = 0; i < count; i++)
                    {
                        var p = basePtr + (long)i * elementSize;
                        var len = 0;
                        while (len < 256 && p[len] != 0) len++;
                        names[i] = Encoding.UTF8.GetString(p, len);
                    }
                    return names;
                }
            }
            finally
            {
                pinned.Free();
            }
        }
        catch (Exception ex)
        {
            reason = $"layer enumeration threw {ex.GetType().Name}: {ex.Message}";
            return Array.Empty<string>();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}

/// <summary>Opt-in switch for Impeller's Vulkan validation layer
/// (<c>Enable_vulkan_validation</c> in the C settings struct — the one knob
/// NImpeller's CreateVulkanNew does expose, and the only layer request the
/// engine forwards). Off by default: the validation layer costs real frame
/// time and MoltenVK machines without the SDK would fail instance creation.
/// When the flag IS set, the vkdeep probe cross-checks that
/// <see cref="ImpellerVulkanNative.ValidationLayerName"/> is actually listed
/// by the loader, so a request the loader cannot honor is REPORTED instead of
/// silently dropped.</summary>
internal static class ImpellerVulkanValidation
{
    internal const string EnvironmentVariable = "DASHSTUDIO_IMPELLER_VK_VALIDATION";

    /// <summary>Test seam for the env read.</summary>
    internal static Func<bool>? OverrideForTests;

    public static bool Requested =>
        OverrideForTests?.Invoke()
        ?? string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal);
}

/// <summary>Throwaway windows the Vulkan deep probe renders into (one per
/// platform, created and destroyed inside the probe). Kept beside the native
/// surface helpers so the probe and the real window path share the same
/// handle shapes.</summary>
internal static class ImpellerVulkanProbeWindow
{
    /// <summary>Win32: a hidden 1×1 WS_POPUP window with a minimal class —
    /// exactly enough HWND for VkSurfaceKHR + swapchain. Returns
    /// (hwnd, cleanup) so the probe cannot leak either half.</summary>
    public static (IntPtr Hwnd, Action Cleanup)? TryCreateWin32()
    {
        try
        {
            var hInstance = GetModuleHandleW(null);
            var className = "AvaloniaImpellerVkProbe";
            var wc = new WNDCLASSEXW
            {
                CbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                HInstance = hInstance,
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProcThunk.Value),
                LpszClassName = className,
            };
            if (RegisterClassExW(ref wc) == 0)
            {
                ImpellerBackendDiagnostics.Note("probe-vk", "RegisterClassExW failed for the probe window");
                return null;
            }
            // WS_POPUP without WS_VISIBLE: the window never shows.
            const uint WsPopup = 0x80000000;
            var hwnd = CreateWindowExW(0, className, "", WsPopup, 0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                ImpellerBackendDiagnostics.Note("probe-vk", "CreateWindowExW failed for the probe window");
                UnregisterClassW(className, hInstance);
                return null;
            }
            return (hwnd, () =>
            {
                DestroyWindow(hwnd);
                UnregisterClassW(className, hInstance);
            });
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("probe-vk",
                $"probe window creation threw {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static readonly Lazy<WndProcDelegate> WndProcThunk =
        new(() => DefWindowProcShim);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static IntPtr DefWindowProcShim(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProcW(hWnd, msg, wParam, lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint CbSize;
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LpszClassName;
        public IntPtr HIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int w, int h, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}

/// <summary>The X11 half of the Vulkan bridge: an OWN connection to the same
/// X server (XOpenDisplay(NULL)). Window IDs are server-global resources, so
/// an Avalonia window's XID is addressable from this connection; the official
/// Avalonia Vulkan support does the same thing with Avalonia's own connection.
/// Loaded from libX11 lazily, Linux-only callers.</summary>
public static class ImpellerVulkanX11
{
    private static IntPtr _libX11;
    private static IntPtr _xOpenDisplay;
    private static IntPtr _xDefaultRootWindow;
    private static IntPtr _xCreateSimpleWindow;
    private static IntPtr _xDestroyWindow;
    private static IntPtr _xCloseDisplay;

    /// <summary>Resolves the five Xlib entry points this bridge needs from
    /// libX11 (name candidates cover glibc-loader layouts). Never throws.</summary>
    private static bool TryResolve(out string reason)
    {
        if (_libX11 != IntPtr.Zero)
        {
            reason = "";
            return true;
        }
        foreach (var name in new[] { "libX11.so.6", "libX11.so" })
        {
            if (!NativeLibrary.TryLoad(name, out var lib))
                continue;
            bool ok = NativeLibrary.TryGetExport(lib, "XOpenDisplay", out _xOpenDisplay)
                && NativeLibrary.TryGetExport(lib, "XDefaultRootWindow", out _xDefaultRootWindow)
                && NativeLibrary.TryGetExport(lib, "XCreateSimpleWindow", out _xCreateSimpleWindow)
                && NativeLibrary.TryGetExport(lib, "XDestroyWindow", out _xDestroyWindow)
                && NativeLibrary.TryGetExport(lib, "XCloseDisplay", out _xCloseDisplay);
            if (ok)
            {
                _libX11 = lib;
                reason = "";
                return true;
            }
        }
        reason = "libX11 not loadable (libX11.so.6 / libX11.so) — an X11/XWayland session is required for the XID path";
        return false;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate IntPtr XOpenDisplayDelegate(string? displayName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr XDefaultRootWindowDelegate(IntPtr display);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr XCreateSimpleWindowDelegate(
        IntPtr display, IntPtr parent, int x, int y, uint width, uint height,
        uint borderWidth, ulong border, ulong background);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void XDestroyWindowDelegate(IntPtr display, IntPtr window);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XCloseDisplayDelegate(IntPtr display);

    /// <summary>Opens our own X connection for Vulkan surface creation.
    /// Returns <c>IntPtr.Zero</c> (with the reason) when Xlib is unavailable
    /// or the connection fails.</summary>
    public static IntPtr TryOpenDisplay(out string reason)
    {
        if (!TryResolve(out reason))
            return IntPtr.Zero;
        var open = Marshal.GetDelegateForFunctionPointer<XOpenDisplayDelegate>(_xOpenDisplay);
        var display = open(null); // NULL = $DISPLAY
        if (display == IntPtr.Zero)
        {
            reason = "XOpenDisplay(NULL) returned null — no reachable X server in $DISPLAY";
            return IntPtr.Zero;
        }
        reason = "";
        return display;
    }

    public static void CloseDisplay(IntPtr display)
    {
        if (display == IntPtr.Zero || _xCloseDisplay == IntPtr.Zero)
            return;
        try
        {
            Marshal.GetDelegateForFunctionPointer<XCloseDisplayDelegate>(_xCloseDisplay)(display);
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("vk-x11", $"XCloseDisplay failed ({ex.GetType().Name})");
        }
    }

    /// <summary>Creates a throwaway 1×1 window on the probe's own connection
    /// (the same pattern Avalonia's official X11 VulkanSupport uses for its
    /// device-check dummy surface). Returns zero on failure.</summary>
    public static IntPtr CreateProbeWindow(IntPtr display)
    {
        if (display == IntPtr.Zero || _xCreateSimpleWindow == IntPtr.Zero)
            return IntPtr.Zero;
        var root = Marshal.GetDelegateForFunctionPointer<XDefaultRootWindowDelegate>(_xDefaultRootWindow)(display);
        if (root == IntPtr.Zero)
            return IntPtr.Zero;
        var create = Marshal.GetDelegateForFunctionPointer<XCreateSimpleWindowDelegate>(_xCreateSimpleWindow);
        return create(display, root, 0, 0, 1, 1, 0, 0, 0);
    }

    public static void DestroyWindow(IntPtr display, IntPtr window)
    {
        if (display == IntPtr.Zero || window == IntPtr.Zero || _xDestroyWindow == IntPtr.Zero)
            return;
        Marshal.GetDelegateForFunctionPointer<XDestroyWindowDelegate>(_xDestroyWindow)(display, window);
    }
}
