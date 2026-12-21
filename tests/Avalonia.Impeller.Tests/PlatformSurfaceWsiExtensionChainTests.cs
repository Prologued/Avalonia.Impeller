using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 平台表面车道（2026-11-21）——VK_EXT_metal_surface 启用链的纯函数半边。
//
// 背景（ildasm 实证，NImpeller 3.50.0.1）：ImpellerContextCreateVulkanNew 的
// ImpellerContextVulkanSettings 只有 User_data / Proc_address_callback /
// Enable_vulkan_validation 三字段——**实例扩展清单没有请求面**，所以启用链
// 落在观测侧：描述符 → 需要的 WSI 实例扩展（请求表）→ loader 层枚举 →
// 实例启用判定（vkCreate<平台>Surface 经 Impeller 的 instance 解析非 NULL）。
// vkdeep 探针把这些打成一行 ProbeLog；这里的用例钉住请求表闭环与输出形状，
// 让"NSView 忘了挂扩展"变成红测试而不是真机上的静默 NULL。
//
// 无进程级接缝（不碰环境变量/FactsOverride/探针缓存），不需要 Vulkan Serial
// 串行集合；唯一例外是 ImpellerVulkanValidation 的 OverrideForTests——用例内
// finally 还原。
// ============================================================================

public class PlatformSurfaceWsiExtensionChainTests
{
    // ---- 请求表：每个已桥接描述符 ↔ 它需要的实例扩展 --------------------------

    [Theory]
    [InlineData("HWND", "VK_KHR_win32_surface")]
    [InlineData("XID", "VK_KHR_xlib_surface")]
    [InlineData("SurfaceView", "VK_KHR_android_surface")]
    [InlineData("NSView", "VK_EXT_metal_surface")] // 第一枪验证点：macOS 桥的启用门
    [InlineData("WaylandNative", "")] // 无桥描述符 → 空串（不假装有请求）
    [InlineData("", "")]
    public void RequiredWsiExtension_Maps_Every_Bridged_Descriptor(string descriptor, string expected)
    {
        Assert.Equal(expected, ImpellerVulkanNative.RequiredWsiExtensionForDescriptor(descriptor));
    }

    [Fact]
    public void DescriptorTable_And_WsiRequestTable_Close_The_Loop()
    {
        // 闭环：DescriptorFor 给出非空描述符 ⟺ SurfaceFunctionForDescriptor 有
        // 桥 ⟺ RequiredWsiExtensionForDescriptor 有请求。三个表漏掉任何一个
        // 平台，窗口路径与探针就在那里分家（2026-11-19 WSLg 教训的结构化收口）。
        foreach (var ws in Enum.GetValues<ImpellerWindowSystem>())
        {
            var descriptor = ImpellerVulkanNative.DescriptorFor(ws);
            var bridged = descriptor.Length > 0;
            Assert.Equal(bridged,
                ImpellerVulkanNative.SurfaceFunctionForDescriptor(descriptor, out var function, out _));
            Assert.Equal(bridged,
                ImpellerVulkanNative.RequiredWsiExtensionForDescriptor(descriptor).Length > 0);
            if (bridged)
            {
                // 每个桥的函数名与扩展名都得以 VK_ 开头的规范全名称出现——
                // vkdeep 输出（DescribeWsiExtensionReadiness）被机器清单逐行
                // 读，写错一个字符就是"永远匹配不上"。
                Assert.StartsWith("vkCreate", function, StringComparison.Ordinal);
                Assert.StartsWith("VK_", ImpellerVulkanNative.RequiredWsiExtensionForDescriptor(descriptor), StringComparison.Ordinal);
            }
        }
    }

    // ---- vkdeep 输出形状（机器清单逐行读的那一行） ----------------------------

    [Fact]
    public void Readiness_Line_Enabled_Shape_Is_Stable()
    {
        var line = ImpellerVulkanNative.DescribeWsiExtensionReadiness("NSView", true, true);
        Assert.StartsWith("VK_EXT_metal_surface: ", line, StringComparison.Ordinal);
        Assert.True(line.Contains("loader-listed=True", StringComparison.Ordinal));
        Assert.True(line.Contains("enabled-on-Impeller-VkInstance=True", StringComparison.Ordinal));
        Assert.False(line.Contains("route over", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, "did NOT enable it — route over on this engine build")]
    [InlineData(false, "does not even list it")]
    public void Readiness_Line_NotEnabled_Says_Which_Side_Failed(bool listed, string expectedFragment)
    {
        // enabled=False 时必须区分"loader 有但 Impeller 没启用"（路线终止，
        // 引擎构建问题）与"loader 根本没有"（装 SDK/换 loader 可改）——
        // 两种失败的处置完全不同，混在一起就是让用户对改不了的结论发呆。
        var line = ImpellerVulkanNative.DescribeWsiExtensionReadiness("NSView", listed, instanceEnabled: false);
        Assert.True(line.Contains("enabled-on-Impeller-VkInstance=False", StringComparison.Ordinal));
        Assert.True(line.Contains(expectedFragment, StringComparison.Ordinal));
    }

    [Fact]
    public void Readiness_Line_For_Unbridged_Descriptors_Says_Nothing_To_Request()
    {
        var line = ImpellerVulkanNative.DescribeWsiExtensionReadiness("Nope", true, true);
        Assert.True(line.Contains("no bridge", StringComparison.Ordinal));
    }

    // ---- sType 分配公式钉位（registry 规则的可执行化，可公式化段） ------------

    [Theory]
    // (常量值, 扩展注册号)：value = 1000000000 + 1000 × (number − 1) + 0
    [InlineData(ImpellerVulkanNative.StypeWin32SurfaceCreateInfoKhr, 10)]   // VK_KHR_win32_surface
    [InlineData(ImpellerVulkanNative.StypeXlibSurfaceCreateInfoKhr, 5)]     // VK_KHR_xlib_surface
    [InlineData(ImpellerVulkanNative.StypeXcbSurfaceCreateInfoKhr, 6)]      // VK_KHR_xcb_surface
    [InlineData(ImpellerVulkanNative.StypeWaylandSurfaceCreateInfoKhr, 7)]  // VK_KHR_wayland_surface
    [InlineData(ImpellerVulkanNative.StypeAndroidSurfaceCreateInfoKhr, 9)]  // VK_KHR_android_surface
    public void WsiStypes_Fit_The_Registry_Allocation_Formula(int constant, int extensionNumber)
    {
        // Vulkan 注册表扩展枚举分配公式（Vulkan Documentation and Extensions，
        // "Creating New Enums"）：1000000000 + 1000×(N−1) + offset。五个 KHR
        // WSI 常量（第一批同厂商连续注册段）全部落点；win32 值另有 2026-11-19
        // win-x64 真机实证（以该 sType vkCreateWin32SurfaceKHR 返回 VK_SUCCESS）。
        // 谁手滑改常量，这里按公式点名，而不是等真机 create 调用吐非 0 VkResult。
        //
        // fix-2（2026-11-22）：VK_EXT_metal_surface **不在**本公式覆盖内——
        // 它的 sType（1000217000）是注册表对 EXT 块的带外分配，扩展号与枚举块
        // 号并不全局线性（公式只适用于同厂商连续段；按公式算 ext#122 会得到
        // 1000121000，与注册表真值差 96000）。真值见
        // MetalStype_Is_The_Ext122_FirstValue。基线把它塞进本 Theory 是把
        // "可公式化段的规律"误当成全局规律——二轮修复移出，公式的覆盖范围
        // 反而变诚实了。
        Assert.Equal(1_000_000_000 + 1_000 * (extensionNumber - 1), constant);
    }

    [Fact]
    public void MetalStype_Is_The_Ext122_FirstValue()
    {
        // 1000217000：VK_EXT_metal_surface 只定义一个结构体（offset 0）。
        // **这不是线性公式的推导值**——注册表对 EXT 扩展的枚举块分配是带外的
        //（vulkan_core.h 的 VkStructureType 里 VK_STRUCTURE_TYPE_
        // METAL_SURFACE_CREATE_INFO_EXT = 1000217000 一字不差；独立复核：
        // KhronosGroup/Vulkan-Headers 的 vulkan_metal.h / vulkan_core.h）。
        // 它是 macOS 桥唯一的新常量（2026-11-21 静态确证，移除了原
        // TODO(MAC-VERIFY)）；fix-2 把"公式的变量"从这段注释里拿掉了——
        // 值是真值，理由换了。
        Assert.Equal(1_000_217_000, ImpellerVulkanNative.StypeMetalSurfaceCreateInfoExt);
    }

    // ---- 验证分层开关（MoltenVK 分层不静默的开关半边） ------------------------

    [Fact]
    public void ValidationSwitch_HonorsTheTestSeam()
    {
        var old = ImpellerVulkanValidation.OverrideForTests;
        try
        {
            ImpellerVulkanValidation.OverrideForTests = static () => true;
            Assert.True(ImpellerVulkanValidation.Requested);

            ImpellerVulkanValidation.OverrideForTests = static () => false;
            Assert.False(ImpellerVulkanValidation.Requested);
        }
        finally
        {
            ImpellerVulkanValidation.OverrideForTests = old;
        }
    }

    [Fact]
    public void ValidationLayerName_Is_The_KhronosLayer()
    {
        // 探针的"请求了但 loader 没有"诊断点名这个层名——写错即整条诊断失配。
        Assert.Equal("VK_LAYER_KHRONOS_validation", ImpellerVulkanNative.ValidationLayerName);
    }

    // ---- loader 未加载时的枚举降级（不吞错） ----------------------------------

    [Fact]
    public void ExtensionEnumeration_Fails_Loudly_When_NoLoader_Is_Loaded()
    {
        // 本测试进程没有加载真 loader 时（LoadedName 为 null——进程级事实，
        // 串行集合之外的用例都用假委托，不该碰它）：枚举必须以 reason 落地
        // 而不是抛异常或假装空列表。若某台 CI 宿主上别的用例真的加载了
        // loader（LoadedName 非 null），本条跳过——结论只属于无 loader 的进程。
        Assert.SkipWhen(ImpellerVulkanLibrary.LoadedName is not null,
            "别的用例已加载真 loader（进程级事实）——结论只属于无 loader 的进程");

        var names = ImpellerVulkanNative.TryEnumerateInstanceExtensions(out var reason);
        Assert.Empty(names);
        Assert.False(string.IsNullOrEmpty(reason));
        Assert.True(reason.Contains("NULL", StringComparison.Ordinal));
    }
}
