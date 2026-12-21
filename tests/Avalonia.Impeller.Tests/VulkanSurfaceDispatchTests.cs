using System.Runtime.InteropServices;
using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Avalonia.Platform;
using Xunit;
using Facts = Avalonia.Impeller.Platform.ImpellerPlatformFacts;
using PlatformMatrix = Avalonia.Impeller.Platform.ImpellerPlatformMatrix;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Vulkan 呈现桥（2026-11-19 车道）——纯函数半边的门禁。全部 headless 可跑、
// 不碰 GPU/原生 Vulkan：句柄分发、描述符→函数映射、 VkSurfaceKHR 创建的
// 结构体编组（用**假原生函数指针**过真编组）、swapchain 重建策略、Vulkan
// 平台矩阵。选择器阶梯与 NImpeller 托管契约在另外两个文件里。
// ============================================================================

[CollectionDefinition("Vulkan Serial", DisableParallelization = true)]
public sealed class VulkanSerialCollectionDefinition { }

[Collection("Vulkan Serial")]
public sealed class VulkanSurfaceDispatchTests
{
    private const string Win32Function = "vkCreateWin32SurfaceKHR";
    private const string XlibFunction = "vkCreateXlibSurfaceKHR";
    private const string AndroidFunction = "vkCreateAndroidSurfaceKHR";
    private const string MetalFunction = "vkCreateMetalSurfaceEXT";

    private sealed class FakeHandle : IPlatformHandle
    {
        public FakeHandle(string descriptor, IntPtr handle) { HandleDescriptor = descriptor; Handle = handle; }
        public IntPtr Handle { get; }
        public string HandleDescriptor { get; }
    }

    private static readonly IntPtr SentinelWindow = new(0x12345678);
    private static readonly IntPtr SentinelDisplay = new(0x2468ACE0);
    private static readonly IntPtr SentinelSurface = new(0xBEEF00D5);

    // captured by the fake native functions, asserted after the call
    private static IntPtr _capturedInstance;
    private static IntPtr _capturedHInstance;
    private static IntPtr _capturedHwnd;
    private static IntPtr _capturedDisplay;
    private static IntPtr _capturedXWindow;
    private static IntPtr _capturedAndroidWindow;
    private static IntPtr _capturedPLayer;
    private static int _capturedMetalStype;
    private static int _fakeResult;
    private static bool _fakeCalled;

    private static void ResetCaptures(int fakeResult = 0)
    {
        _capturedInstance = _capturedHInstance = _capturedHwnd = IntPtr.Zero;
        _capturedDisplay = _capturedXWindow = _capturedAndroidWindow = IntPtr.Zero;
        _capturedPLayer = IntPtr.Zero;
        _capturedMetalStype = 0;
        _fakeResult = fakeResult;
        _fakeCalled = false;
    }

    // NOTE: the fakes are delegates OF THE PRODUCTION TYPES — a managed
    // delegate pointer can only round-trip through GetDelegateForFunctionPointer
    // back to the SAME delegate type it was created from, so declaring local
    // "fake" delegate types (identical signature) fails with InvalidCastException.

    private static IntPtr MakeWin32Thunk(out ImpellerVulkanNative.VkCreateWin32SurfaceKHRDelegate keepAlive)
    {
        keepAlive = (IntPtr instance, ref ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR info, IntPtr allocator, out IntPtr surface) =>
        {
            _fakeCalled = true;
            _capturedInstance = instance;
            _capturedHInstance = info.HInstance;
            _capturedHwnd = info.Hwnd;
            surface = _fakeResult == 0 ? SentinelSurface : IntPtr.Zero;
            return _fakeResult;
        };
        return Marshal.GetFunctionPointerForDelegate(keepAlive);
    }

    private static IntPtr MakeXlibThunk(out ImpellerVulkanNative.VkCreateXlibSurfaceKHRDelegate keepAlive)
    {
        keepAlive = (IntPtr instance, ref ImpellerVulkanNative.VkXlibSurfaceCreateInfoKHR info, IntPtr allocator, out IntPtr surface) =>
        {
            _fakeCalled = true;
            _capturedInstance = instance;
            _capturedDisplay = info.Display;
            _capturedXWindow = info.Window;
            surface = _fakeResult == 0 ? SentinelSurface : IntPtr.Zero;
            return _fakeResult;
        };
        return Marshal.GetFunctionPointerForDelegate(keepAlive);
    }

    private static IntPtr MakeAndroidThunk(out ImpellerVulkanNative.VkCreateAndroidSurfaceKHRDelegate keepAlive)
    {
        keepAlive = (IntPtr instance, ref ImpellerVulkanNative.VkAndroidSurfaceCreateInfoKHR info, IntPtr allocator, out IntPtr surface) =>
        {
            _fakeCalled = true;
            _capturedInstance = instance;
            _capturedAndroidWindow = info.Window;
            surface = _fakeResult == 0 ? SentinelSurface : IntPtr.Zero;
            return _fakeResult;
        };
        return Marshal.GetFunctionPointerForDelegate(keepAlive);
    }

    private static IntPtr MakeMetalThunk(out ImpellerVulkanNative.VkCreateMetalSurfaceEXTDelegate keepAlive)
    {
        keepAlive = (IntPtr instance, ref ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT info, IntPtr allocator, out IntPtr surface) =>
        {
            _fakeCalled = true;
            _capturedInstance = instance;
            _capturedPLayer = info.PLayer;
            _capturedMetalStype = info.SType;
            surface = _fakeResult == 0 ? SentinelSurface : IntPtr.Zero;
            return _fakeResult;
        };
        return Marshal.GetFunctionPointerForDelegate(keepAlive);
    }

    /// <summary>Builds a resolve() whose function pointers are REAL marshaled
    /// thunks of the fakes — TryCreateSurfaceKHR goes through its actual
    /// delegate marshaling, so struct layout is exercised both ways.</summary>
    private static Func<string, IntPtr> MakeResolver()
    {
        _win32Thunk = MakeWin32Thunk(out var win32);
        _xlibThunk = MakeXlibThunk(out var xlib);
        _androidThunk = MakeAndroidThunk(out var android);
        _metalThunk = MakeMetalThunk(out var metal);
        _win32ThunkOwner = win32; _xlibThunkOwner = xlib; _androidThunkOwner = android;
        _metalThunkOwner = metal;
        return name => name switch
        {
            Win32Function => _win32Thunk,
            XlibFunction => _xlibThunk,
            AndroidFunction => _androidThunk,
            MetalFunction => _metalThunk,
            _ => IntPtr.Zero,
        };
    }

    private static IntPtr _win32Thunk, _xlibThunk, _androidThunk, _metalThunk;
    private static ImpellerVulkanNative.VkCreateWin32SurfaceKHRDelegate? _win32ThunkOwner;
    private static ImpellerVulkanNative.VkCreateXlibSurfaceKHRDelegate? _xlibThunkOwner;
    private static ImpellerVulkanNative.VkCreateAndroidSurfaceKHRDelegate? _androidThunkOwner;
    private static ImpellerVulkanNative.VkCreateMetalSurfaceEXTDelegate? _metalThunkOwner;

    // ---- descriptor → function mapping --------------------------------------

    [Theory]
    [InlineData("HWND", Win32Function)]
    [InlineData("XID", XlibFunction)]
    [InlineData("SurfaceView", AndroidFunction)]
    [InlineData("NSView", MetalFunction)]
    public void Descriptor_Maps_To_The_Platform_Surface_Function(string descriptor, string expected)
    {
        Assert.True(ImpellerVulkanNative.SurfaceFunctionForDescriptor(descriptor, out var function, out var reason));
        Assert.Equal(expected, function);
        Assert.Equal("", reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("WL_SURFACE")]
    [InlineData("NSVIEW")]
    public void Unknown_Descriptor_Fails_With_A_Reason_Not_A_Surface(string descriptor)
    {
        Assert.False(ImpellerVulkanNative.SurfaceFunctionForDescriptor(descriptor, out _, out var reason));
        Assert.True(reason.Contains("no Vulkan surface bridge", StringComparison.Ordinal));
        Assert.True(reason.Contains(descriptor, StringComparison.Ordinal));
    }

    // ---- native surface creation through fake function pointers -------------

    [Fact]
    public void Win32_Path_Marshals_HInstance_And_Hwnd_And_Returns_The_Surface()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Win32 surface dispatch requires Windows");
        ResetCaptures();
        var instance = new IntPtr(0xABCDEF);
        var ok = ImpellerVulkanNative.TryCreateSurfaceKHR(
            instance, "HWND", SentinelWindow, IntPtr.Zero, MakeResolver(), out var surface, out var reason);
        Assert.True(ok, reason);
        Assert.Equal("", reason);
        Assert.Equal(SentinelSurface, surface);
        Assert.True(_fakeCalled);
        Assert.Equal(instance, _capturedInstance);
        // hinstance filled from the process module handle, not zero
        Assert.NotEqual(IntPtr.Zero, _capturedHInstance);
        Assert.Equal(SentinelWindow, _capturedHwnd);
    }

    [Fact]
    public void Xlib_Path_Marshals_Display_And_Window()
    {
        ResetCaptures();
        var instance = new IntPtr(0xABCD01);
        var ok = ImpellerVulkanNative.TryCreateSurfaceKHR(
            instance, "XID", SentinelWindow, SentinelDisplay, MakeResolver(), out var surface, out var reason);
        Assert.True(ok);
        Assert.Equal(SentinelSurface, surface);
        Assert.Equal(instance, _capturedInstance);
        Assert.Equal(SentinelDisplay, _capturedDisplay);
        Assert.Equal(SentinelWindow, _capturedXWindow);
    }

    [Fact]
    public void Android_Path_Marshals_The_ANativeWindow_Pointer()
    {
        ResetCaptures();
        var instance = new IntPtr(0xABCD02);
        var ok = ImpellerVulkanNative.TryCreateSurfaceKHR(
            instance, "SurfaceView", SentinelWindow, IntPtr.Zero, MakeResolver(), out var surface, out var reason);
        Assert.True(ok);
        Assert.Equal(SentinelSurface, surface);
        Assert.Equal(SentinelWindow, _capturedAndroidWindow);
    }

    [Fact]
    public void Null_Proc_Pointer_Fails_Naming_The_Function_And_The_Extension()
    {
        ResetCaptures();
        var instance = new IntPtr(0xAB);
        var ok = ImpellerVulkanNative.TryCreateSurfaceKHR(
            instance, "HWND", SentinelWindow, IntPtr.Zero,
            _ => IntPtr.Zero, out var surface, out var reason);
        Assert.False(ok);
        Assert.Equal(IntPtr.Zero, surface);
        Assert.True(reason.Contains(Win32Function, StringComparison.Ordinal));
        Assert.True(reason.Contains("WSI extension", StringComparison.Ordinal));
        Assert.False(_fakeCalled);
    }

    [Fact]
    public void Null_Instance_And_Null_Handle_Fail_Before_Any_Native_Call()
    {
        ResetCaptures();
        Assert.False(ImpellerVulkanNative.TryCreateSurfaceKHR(
            IntPtr.Zero, "HWND", SentinelWindow, IntPtr.Zero, MakeResolver(), out _, out var nullInstanceReason));
        Assert.True(nullInstanceReason.Contains("VkInstance is null", StringComparison.Ordinal));

        Assert.False(ImpellerVulkanNative.TryCreateSurfaceKHR(
            new IntPtr(0x11), "HWND", IntPtr.Zero, IntPtr.Zero, MakeResolver(), out _, out var nullHandleReason));
        Assert.True(nullHandleReason.Contains("native window handle is null", StringComparison.Ordinal));

        Assert.False(ImpellerVulkanNative.TryCreateSurfaceKHR(
            new IntPtr(0x11), "WL_SURFACE", SentinelWindow, IntPtr.Zero, MakeResolver(), out _, out var unknownReason));
        // The unknown descriptor never resolves (mapping gate fires first) —
        // with the fake resolver every name resolves, so this also proves the
        // gate order: mapping before resolution.
        Assert.True(unknownReason.Contains("no Vulkan surface bridge", StringComparison.Ordinal));
        Assert.False(_fakeCalled);
    }

    [Fact]
    public void Xlib_Path_Without_A_Display_Fails_Before_Resolution()
    {
        ResetCaptures();
        Assert.False(ImpellerVulkanNative.TryCreateSurfaceKHR(
            new IntPtr(0x22), "XID", SentinelWindow, IntPtr.Zero, MakeResolver(), out _, out var reason));
        Assert.True(reason.Contains("requires a Display*", StringComparison.Ordinal));
        Assert.False(_fakeCalled);
    }

    [Fact]
    public void Metal_Path_Marshals_The_CametalLayer_Pointer_And_The_Metal_Stype()
    {
        // 车道 B：descriptor "NSView" 的原生指针在 Vulkan 边界是 **CAMetalLayer**
        // （上游由 ImpellerMacMetalLayer 派生），create-info 只有 pLayer 一个载荷。
        // 断言编组到原生侧的 PLayer 逐指针等于传入值、sType 是 metal 常量——
        // sType 错值在真机上表现为 VkResult != 0，这条测试先把"编组层改坏"
        // 这一类挡掉。
        ResetCaptures();
        var instance = new IntPtr(0xABCD03);
        var layer = new IntPtr(0xCAFEF00D);
        var ok = ImpellerVulkanNative.TryCreateSurfaceKHR(
            instance, "NSView", layer, IntPtr.Zero, MakeResolver(), out var surface, out var reason);
        Assert.True(ok, reason);
        Assert.Equal(SentinelSurface, surface);
        Assert.True(_fakeCalled);
        Assert.Equal(instance, _capturedInstance);
        Assert.Equal(layer, _capturedPLayer);
        Assert.Equal(ImpellerVulkanNative.StypeMetalSurfaceCreateInfoExt, _capturedMetalStype);
    }

    [Fact]
    public void Metal_Path_Null_Proc_Pointer_Fails_Naming_VkExtMetalSurface()
    {
        // 前置事实第一枪的可观测面：Impeller 的 VkInstance 未启用
        // VK_EXT_metal_surface 时 vkGetInstanceProcAddr 返回 NULL——报告必须
        // 点名函数与扩展，让真机一跑就知道路线成不成立。
        ResetCaptures();
        var ok = ImpellerVulkanNative.TryCreateSurfaceKHR(
            new IntPtr(0xABCD04), "NSView", new IntPtr(0xCAFEF00D), IntPtr.Zero,
            _ => IntPtr.Zero, out var surface, out var reason);
        Assert.False(ok);
        Assert.Equal(IntPtr.Zero, surface);
        Assert.True(reason.Contains(MetalFunction, StringComparison.Ordinal));
        Assert.True(reason.Contains("WSI extension", StringComparison.Ordinal));
        Assert.False(_fakeCalled);
    }

    [Fact]
    public void Non_Success_VkResult_Fails_With_The_Code_In_The_Reason()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the HWND thunk path requires Windows");
        ResetCaptures(fakeResult: unchecked(-1000000001)); // VK_ERROR_OUT_OF_HOST_MEMORY-ish
        Assert.False(ImpellerVulkanNative.TryCreateSurfaceKHR(
            new IntPtr(0x33), "HWND", SentinelWindow, IntPtr.Zero, MakeResolver(), out var surface, out var reason));
        Assert.Equal(IntPtr.Zero, surface);
        Assert.True(reason.Contains("VkResult=", StringComparison.Ordinal));
    }

    // ---- handle discovery ---------------------------------------------------

    [Fact]
    public void Handle_Dispatch_Finds_The_Descriptor_Per_Window_System()
    {
        var win = ImpellerPlatformMatrix.DescribeVulkan(FactsOf(win: true));
        Assert.True(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            new object[] { new FakeHandle("HWND", SentinelWindow) }, win, out var hwnd, out var winReason));
        Assert.Equal(SentinelWindow, hwnd.Handle);

        var x11 = ImpellerPlatformMatrix.DescribeVulkan(FactsOf(linux: true));
        Assert.True(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            new object[] { new FakeHandle("IGL_SURFACE", IntPtr.Zero), new FakeHandle("XID", SentinelWindow) },
            x11, out var xid, out var x11Reason));
        Assert.Equal(SentinelWindow, xid.Handle);

        var android = ImpellerPlatformMatrix.DescribeVulkan(FactsOf(android: true));
        Assert.True(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            new object[] { new FakeHandle("SurfaceView", SentinelWindow) }, android, out _, out var androidReason));
        Assert.Equal("", androidReason);

        // 车道 B：macOS 窗口暴露的是 "NSView" 描述符——句柄发现按同一张
        // 分派表找到它（派生 CAMetalLayer 是随后窗口表面自己的事）。
        var mac = ImpellerPlatformMatrix.DescribeVulkan(FactsOf(mac: true));
        Assert.True(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            new object[] { new FakeHandle("NSView", SentinelWindow) }, mac, out var nsView, out var macReason));
        Assert.Equal("NSView", nsView.HandleDescriptor);
        Assert.Equal(SentinelWindow, nsView.Handle);
        Assert.Equal("", macReason);
    }

    [Fact]
    public void Wayland_Session_Window_Dispatches_To_The_Xid_Descriptor()
    {
        // WSL2 真机回归（2026-11-19）：Wayland **会话**（WSLg 默认）下窗口仍是
        // X11/XWayland 窗口，句柄描述符同是 "XID"（X11Window.SurfacePlatformHandle
        // —12.1.1 唯一的 X11 IPlatformHandle 实现，反射实证）。旧代码按会话分派到
        // "无桥"，窗口级创建失败而探针（Wayland→XID）同机全过——窗口路径必须与
        // 探针同一张分派表。
        var waylandSession = ImpellerPlatformMatrix.DescribeVulkan(FactsOf(linux: true, session: "wayland"));
        Assert.Equal(ImpellerPlatformSupport.Supported, waylandSession.Support);
        Assert.True(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            new object[] { new FakeHandle("X11FramebufferSurface", IntPtr.Zero), new FakeHandle("XID", SentinelWindow) },
            waylandSession, out var handle, out var reason));
        Assert.Equal(SentinelWindow, handle.Handle);
        Assert.Equal("", reason);
    }

    [Fact]
    public void Handle_Dispatch_Fails_With_What_It_Saw_When_The_Descriptor_Is_Missing()
    {
        var win = ImpellerPlatformMatrix.DescribeVulkan(FactsOf(win: true));
        Assert.False(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            new object[] { new FakeHandle("D3D_SURFACE", SentinelWindow) }, win, out _, out var reason));
        Assert.True(reason.Contains("'HWND'", StringComparison.Ordinal));
        Assert.True(reason.Contains("D3D_SURFACE", StringComparison.Ordinal));

        Assert.False(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            Array.Empty<object>(), win, out _, out var emptyReason));
        Assert.True(emptyReason.Contains("no IPlatformHandle", StringComparison.Ordinal));
    }

    [Fact]
    public void Handle_Dispatch_Rejects_A_Null_Handle_Value()
    {
        var win = ImpellerPlatformMatrix.DescribeVulkan(FactsOf(win: true));
        Assert.False(ImpellerVulkanWindowSurface.TryFindNativeHandle(
            new object[] { new FakeHandle("HWND", IntPtr.Zero) }, win, out _, out var reason));
        Assert.True(reason.Contains("is null", StringComparison.Ordinal));
    }

    // ---- swapchain rebuild policy ------------------------------------------

    [Fact]
    public void Rebuild_Fires_On_Size_Change_And_Never_On_Zero_Sizes()
    {
        Assert.False(ImpellerVulkanWindowSurface.NeedsSwapchainRebuild(new(800, 600), new(800, 600)));
        Assert.True(ImpellerVulkanWindowSurface.NeedsSwapchainRebuild(new(800, 600), new(1024, 768)));
        // DPI-scale rounding differences count as a change too
        Assert.True(ImpellerVulkanWindowSurface.NeedsSwapchainRebuild(new(800, 600), new(800, 601)));
        // zero size = nothing to draw into — never rebuild on it
        Assert.False(ImpellerVulkanWindowSurface.NeedsSwapchainRebuild(new(800, 600), new(0, 0)));
        Assert.False(ImpellerVulkanWindowSurface.NeedsSwapchainRebuild(default, new(0, 0)));
    }

    // ---- thread-affinity contrast with the GL surface -----------------------

    [Fact]
    public void Vulkan_Context_Has_No_Gl_Style_Thread_Affinity()
    {
        // impeller.h binds only the GLES context to its creation thread; the
        // Vulkan dispose policy never leaks (contrast: the GL surface leaks
        // deliberately on cross-thread dispose).
        Assert.False(ImpellerVulkanWindowSurface.ShouldLeakContextOnDispose(1, 1));
        Assert.False(ImpellerVulkanWindowSurface.ShouldLeakContextOnDispose(42, 43));
    }

    // ---- Vulkan platform matrix ---------------------------------------------

    [Fact]
    public void Vulkan_Matrix_Windows_Is_Supported_Via_Hwnd()
    {
        var info = PlatformMatrix.DescribeVulkan(FactsOf(win: true, os: "Microsoft Windows 10.0.26300"));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.Equal(ImpellerWindowSystem.Win32, info.WindowSystem);
        Assert.True(info.Path.Contains("HWND", StringComparison.Ordinal));
    }

    [Fact]
    public void Vulkan_Matrix_Linux_Is_Supported_Via_Xid_And_Says_Own_Xlib_Connection()
    {
        var info = PlatformMatrix.DescribeVulkan(FactsOf(linux: true, session: "x11"));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.Equal(ImpellerWindowSystem.X11, info.WindowSystem);
        Assert.True(info.Path.Contains("XID", StringComparison.Ordinal));
        Assert.True(info.Path.Contains("own Xlib connection", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("未在真机", StringComparison.Ordinal));
    }

    [Fact]
    public void Vulkan_Matrix_Wayland_Session_Is_Served_By_XWayland_Xid()
    {
        // Avalonia 12.1.1 has no native-Wayland window backend (IL checked);
        // a Wayland SESSION still hands the X11 window an XID.
        var info = PlatformMatrix.DescribeVulkan(FactsOf(linux: true, session: "wayland"));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.True(info.Title.Contains("XWayland", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("没有原生 Wayland", StringComparison.Ordinal));
    }

    [Fact]
    public void Vulkan_Matrix_MacOS_Is_Supported_With_An_Honest_Unverified_Note()
    {
        // 车道 B（2026-11-20）：macOS 从"三断/Unsupported"改为"按探针实况"——
        // 自建 CAMetalLayer 桥接 VK_EXT_metal_surface，整条 Vulkan 桥复用。
        // 支持是有条件的（MoltenVK loader + Impeller instance 启用扩展），
        // Note 必须说出这两个条件与"未真机验证"，绝不冒充无条件可用。
        var info = PlatformMatrix.DescribeVulkan(FactsOf(mac: true));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.Equal(ImpellerWindowSystem.Cocoa, info.WindowSystem);
        Assert.Equal("macOS", info.Title);
        Assert.Empty(info.Reason);
        Assert.True(info.Path.Contains("vkCreateMetalSurfaceEXT", StringComparison.Ordinal));
        Assert.True(info.Path.Contains("CAMetalLayer", StringComparison.Ordinal));
        Assert.True(info.Path.Contains("MoltenVK", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("未真机验证", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("VK_EXT_metal_surface", StringComparison.Ordinal));
    }

    [Fact]
    public void Vulkan_Matrix_Android_Is_Supported_With_The_Device_Tested_Geometry_Fix_Note()
    {
        var info = PlatformMatrix.DescribeVulkan(FactsOf(android: true));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.True(info.Path.Contains("ANativeWindow", StringComparison.Ordinal));
        // The JNI question is settled: Avalonia's handle already IS an
        // ANativeWindow* (12.1.1 IL). The 2026-12-21 real-device run proved the
        // pipeline gate, then found the NImpeller interop 1×1 swapchain extent
        // and confirmed the managed size correction renders the full scene.
        Assert.True(info.Note.Contains("无需 JNI", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("真机验证 2026-12-21", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("几何/字形/文本完整上屏", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("ISize(1×1)", StringComparison.Ordinal));
    }

    [Fact]
    public void Vulkan_Matrix_Browser_Is_Unsupported()
    {
        var info = PlatformMatrix.DescribeVulkan(FactsOf(browser: true));
        Assert.Equal(ImpellerPlatformSupport.Unsupported, info.Support);
        Assert.True(info.Reason.Contains("Vulkan loader", StringComparison.Ordinal));
    }

    private static Facts FactsOf(bool win = false, bool linux = false, bool mac = false,
        bool android = false, bool browser = false, string os = "TestOS", string session = "x11")
        => new(win, linux, mac, android, browser, os, session);
}
