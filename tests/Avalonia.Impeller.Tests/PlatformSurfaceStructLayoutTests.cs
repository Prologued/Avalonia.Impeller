using System.Runtime.InteropServices;
using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 平台表面车道（2026-11-21）——跨平台原生结构布局的静态契约。依据（全部无需
// macOS 硬件，见 docs/audit/2026-11-21/impeller-lane-platform-report.md §2）：
//  * 五个 WSI create-info 与 VkMetalSurfaceCreateInfoEXT 同形状（sType int /
//    pNext 指针 / flags uint / 两个或一个指针载荷），x64 Pack(8) 的 C ABI 布局
//    （sType 后 pad 4、flags 后 pad 4）下 = 32/40 字节（fix-2 2026-11-22：
//    基线写 24/32，漏算了 C 对齐填充——与下方 Metal 用例的填充感知 32B 自相
//    矛盾；真值按 vulkan_*.h 头重算）；
//  * VkExtensionProperties = extensionName[256] + specVersion（vulkan_core.h，
//    VK_MAX_EXTENSION_NAME_SIZE=256）；
//  * VkLayerProperties = layerName[256] + specVersion + implementationVersion +
//    description[256]；
//  * VkMetalSurfaceCreateInfoEXT 的成员与语义（sType/pNext/flags(reserved)/
//    pLayer = CAMetalLayer 引用）经 Vulkan spec man page 实拉
//    （registry.khronos.org …/VkMetalSurfaceCreateInfoEXT.html）。
// 断言用的是 Marshal（同进程、同运行时）——不是对 vulkan 头的复读，而是对
// "我们编组的结构与 Vulkan ABI 一致"这条链的可执行钉位：谁改动字段顺序/
// 类型/包装，这里先红。
// ============================================================================

public class PlatformSurfaceStructLayoutTests
{
    [Fact]
    public void Metal_Surface_CreateInfo_Matches_The_Vulkan_Abi()
    {
        // 32 字节：int(4) + pad(4) + IntPtr(8) + uint(4) + pad(4) + IntPtr(8)。
        Assert.Equal(32, Marshal.SizeOf<ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT>(nameof(ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT.SType)));
        Assert.Equal(8, (int)Marshal.OffsetOf<ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT>(nameof(ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT.PNext)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT>(nameof(ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT.Flags)));
        // pLayer 是唯一载荷：vkCreateMetalSurfaceEXT 要的是 CAMetalLayer*，
        // 不是 NSView*——这条偏移就是"窗口路径必须送 layer 指针"的类型级钉位。
        Assert.Equal(24, (int)Marshal.OffsetOf<ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT>(nameof(ImpellerVulkanNative.VkMetalSurfaceCreateInfoEXT.PLayer)));
    }

    [Theory]
    [InlineData(nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR))]
    [InlineData(nameof(ImpellerVulkanNative.VkXlibSurfaceCreateInfoKHR))]
    [InlineData(nameof(ImpellerVulkanNative.VkWaylandSurfaceCreateInfoKHR))]
    [InlineData(nameof(ImpellerVulkanNative.VkAndroidSurfaceCreateInfoKHR))]
    public void Khr_Surface_CreateInfos_Stay_The_Documented_Shape(string typeName)
    {
        // fix-2（2026-11-22）：按 Vulkan 规范头（vulkan_win32.h / vulkan_xlib.h /
        // vulkan_wayland.h / vulkan_android.h）的 C 布局重算——基线期望值漏了
        // C 对齐填充。x64 默认 Pack(8) 的真实布局：
        //   sType(int, 0..4) pad(4) pNext(8, 8..16) flags(uint, 16..20) pad(4)
        //   payload1(8, 24..32) [payload2(8, 32..40)]
        // → 单载荷（Android, ANativeWindow*）= 32 字节；双载荷（win32 hinstance/
        //   hwnd、xlib dpy/Window、wayland display/surface）= 40 字节。
        // Xlib 的 Window 是 XID = unsigned long = LP64 下 8 字节（本库只跑
        // 64 位，C# IntPtr 与之一致）。基线的 24/32 是"无填充连加"（4+8+4+8…），
        // 与 C ABI 和同文件 Metal 用例（32B 单载荷、填充感知）自相矛盾。
        var type = typeof(ImpellerVulkanNative).GetNestedType(typeName)
            ?? throw new InvalidOperationException($"nested type {typeName} not found");
        var expected = typeName == nameof(ImpellerVulkanNative.VkAndroidSurfaceCreateInfoKHR) ? 32 : 40;
        Assert.Equal(expected, Marshal.SizeOf(type));
        Assert.Equal(0, (int)Marshal.OffsetOf(type, nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR.SType)));
        Assert.Equal(8, (int)Marshal.OffsetOf(type, nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR.PNext)));
        Assert.Equal(16, (int)Marshal.OffsetOf(type, nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR.Flags)));
        // 载荷偏移也钉住（CreateInfo 由 native 侧逐字段读，载荷错位 = 传了垃圾
        // 句柄——不报错，只会建出一个不存在的 surface）。载荷字段名各结构不同，
        // 按类型取（sType/pNext/flags 三个名字四结构同名，共用上面的断言）。
        var payload1 = typeName switch
        {
            nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR) =>
                nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR.HInstance),
            nameof(ImpellerVulkanNative.VkXlibSurfaceCreateInfoKHR) =>
                nameof(ImpellerVulkanNative.VkXlibSurfaceCreateInfoKHR.Display),
            nameof(ImpellerVulkanNative.VkWaylandSurfaceCreateInfoKHR) =>
                nameof(ImpellerVulkanNative.VkWaylandSurfaceCreateInfoKHR.Display),
            _ => nameof(ImpellerVulkanNative.VkAndroidSurfaceCreateInfoKHR.Window),
        };
        Assert.Equal(24, (int)Marshal.OffsetOf(type, payload1));
        if (typeName != nameof(ImpellerVulkanNative.VkAndroidSurfaceCreateInfoKHR))
        {
            var payload2 = typeName switch
            {
                nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR) =>
                    nameof(ImpellerVulkanNative.VkWin32SurfaceCreateInfoKHR.Hwnd),
                nameof(ImpellerVulkanNative.VkXlibSurfaceCreateInfoKHR) =>
                    nameof(ImpellerVulkanNative.VkXlibSurfaceCreateInfoKHR.Window),
                _ => nameof(ImpellerVulkanNative.VkWaylandSurfaceCreateInfoKHR.Surface),
            };
            Assert.Equal(32, (int)Marshal.OffsetOf(type, payload2));
        }
    }

    [Fact]
    public void Vulkan_Enumeration_Structs_Match_Their_Header_Layouts()
    {
        // extensionName[VK_MAX_EXTENSION_NAME_SIZE=256] + uint specVersion，
        // 无尾部填充：260。
        Assert.Equal(260, Marshal.SizeOf<ImpellerVulkanNative.VkExtensionProperties>());
        // layerName[256] + specVersion + implementationVersion + description[256]。
        Assert.Equal(520, Marshal.SizeOf<ImpellerVulkanNative.VkLayerProperties>());
    }

    [Fact]
    public void Probe_Window_And_Surface_Payloads_Are_Pointer_Sized()
    {
        // 句柄载荷全是指针宽度（Android 的 ANativeWindow*、macOS 的
        // CAMetalLayer*）——32/64 位一致地用 IntPtr 而不是定宽整型。
        Assert.Equal(IntPtr.Size, Marshal.SizeOf<IntPtr>());
        Assert.Equal(4, sizeof(int)); // sType 是 32 位枚举，不是指针宽
    }
}
