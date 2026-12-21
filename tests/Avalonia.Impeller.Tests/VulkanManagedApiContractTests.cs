using System.Reflection;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// NImpeller 托管 Vulkan 契约（2026-11-19 车道）——反射断言本桥依赖的每一个
// 托管成员存在且签名正确。上游升级漂移时点名缺失的成员，而不是让运行期
// MissingMethodException 去发现。事实来源：3.50.0.1 反射 dump + IL 反编译
// （GetVulkanInfo 的 Nullable 包装 = 原生返回 0 时 null；CreateVulkanNew 的
// 回调签名是 (vkInstance, name) → proc，即 vkGetInstanceProcAddr 两段式）。
// ============================================================================

public class VulkanManagedApiContractTests
{
    private static readonly Type ContextType = typeof(NImpeller.ImpellerContext);

    private static MethodInfo? Method(Type type, string name, Type[] parameters)
        => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .FirstOrDefault(m => m.Name == name
                && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters));

    private static PropertyInfo? Property(Type type, string name)
        => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);

    [Fact]
    public void ImpellerContext_Exposes_CreateVulkanNew_With_The_Instance_ProcAddress_Delegate()
    {
        // The (IntPtr instance, string name) → IntPtr shape IS
        // vkGetInstanceProcAddr — the two-phase resolution contract.
        var overload = Method(ContextType, "CreateVulkanNew",
            new[] { typeof(Func<IntPtr, string, IntPtr>), typeof(bool) });
        Assert.NotNull(overload);
        Assert.Same(ContextType, overload!.ReturnType);

        // The raw-pointer twin (string→IntPtr marshaling wrapper delegates to
        // it) must stay too — tests/generators pin both.
        Assert.NotNull(Method(ContextType, "CreateVulkanNew",
            new[] { typeof(Func<IntPtr, IntPtr, IntPtr>), typeof(bool) }));
    }

    [Fact]
    public void ImpellerContext_Exposes_GetVulkanInfo_With_All_Five_Fields()
    {
        var nullable = Method(ContextType, "GetVulkanInfo", Type.EmptyTypes);
        Assert.NotNull(nullable);
        Assert.Equal(typeof(NImpeller.ImpellerContextVulkanInfo?), nullable!.ReturnType);

        var infoType = typeof(NImpeller.ImpellerContextVulkanInfo);
        Assert.Equal(typeof(IntPtr), Property(infoType, "Vk_instance")?.PropertyType);
        Assert.Equal(typeof(IntPtr), Property(infoType, "Vk_physical_device")?.PropertyType);
        Assert.Equal(typeof(IntPtr), Property(infoType, "Vk_logical_device")?.PropertyType);
        Assert.Equal(typeof(uint), Property(infoType, "Graphics_queue_family_index")?.PropertyType);
        Assert.Equal(typeof(uint), Property(infoType, "Graphics_queue_index")?.PropertyType);
    }

    [Fact]
    public void ImpellerContext_Exposes_Swapchain_Creation_From_An_External_Surface()
    {
        var swapchain = Method(ContextType, "VulkanSwapchainCreateNew", new[] { typeof(IntPtr) });
        Assert.NotNull(swapchain);
        Assert.Equal(typeof(NImpeller.ImpellerVulkanSwapchain), swapchain!.ReturnType);
    }

    [Fact]
    public void ImpellerVulkanSwapchain_Exposes_AcquireNextSurfaceNew()
    {
        var acquire = Method(typeof(NImpeller.ImpellerVulkanSwapchain), "AcquireNextSurfaceNew", Type.EmptyTypes);
        Assert.NotNull(acquire);
        Assert.Equal(typeof(NImpeller.ImpellerSurface), acquire!.ReturnType);
        // and it is disposable (the frame lease releases it)
        Assert.Contains(typeof(IDisposable), typeof(NImpeller.ImpellerVulkanSwapchain).GetInterfaces());
    }

    [Fact]
    public void ImpellerSurface_DrawAndPresent_Return_Int_NonZero_Success()
    {
        var draw = Method(typeof(NImpeller.ImpellerSurface), "DrawDisplayList",
            new[] { typeof(NImpeller.ImpellerDisplayList) });
        Assert.NotNull(draw);
        Assert.Equal(typeof(int), draw!.ReturnType);

        var present = Method(typeof(NImpeller.ImpellerSurface), "Present", Type.EmptyTypes);
        Assert.NotNull(present);
        Assert.Equal(typeof(int), present!.ReturnType);
    }

    [Fact]
    public void CreateVulkanNew_Documents_The_Facts_The_Bridge_Rests_On()
    {
        // These three facts were machine-verified on win-x64 (2026-11-19,
        // .vkrecon/vkdemo) before anything was wired:
        //  1. Impeller's self-created VkInstance enables the platform WSI
        //     extensions — vkGetInstanceProcAddr(instance, "vkCreateWin32SurfaceKHR")
        //     resolves non-NULL;
        //  2. the external VkSurfaceKHR created with THAT instance is accepted
        //     by VulkanSwapchainCreateNew (same-instance rule);
        //  3. acquire → DrawDisplayList → Present → dispose round-trips clean.
        // If any of those regress upstream, the runtime probe (not this test)
        // is what fails honestly — this test only pins that the API the bridge
        // calls still exists with the same shape.
        Assert.NotNull(Method(ContextType, "Dispose", Type.EmptyTypes));
        var swapchainType = typeof(NImpeller.ImpellerVulkanSwapchain);
        Assert.NotNull(Method(swapchainType, "Dispose", Type.EmptyTypes));
        Assert.NotNull(Method(typeof(NImpeller.ImpellerSurface), "Dispose", Type.EmptyTypes));
    }
}
