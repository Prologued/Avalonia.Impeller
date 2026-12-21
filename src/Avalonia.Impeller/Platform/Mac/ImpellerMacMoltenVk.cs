using NImpeller;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// MoltenVK 的 Vulkan context 工厂（车道 B）。
//
// 为什么不走 ImpellerContextFactory.TryCreateVulkan：那个方法在 macOS 上
// 有一条车道 B 之前的早退（"macOS 上 Vulkan 需 MoltenVK，不探测（走 Metal
// 路径）"）——本车道推翻的正是这条立场，但该工厂还服务 TryCreateDefault/
// Probe（诊断口径），改它的早退会波及车道外的调用方。所以 Vulkan 呈现链路
// 的两个消费点（ImpellerVulkanWindowSurface.TryCreateCore /
// ImpellerVulkanProbe.Run）按 WindowSystem==Cocoa 分流到本工厂：
//   loader = ImpellerVulkanLibrary（macOS 候选 = libvulkan.1.dylib /
//   libvulkan.dylib / libMoltenVK.dylib——SDK loader 以 MoltenVK 为 ICD，
//   或裸 ICD 兼 loader），context = ImpellerContext.CreateVulkanNew。
//
// MoltenVK 分发形态（任务书的决策项，代码侧两者都支持）：
//   * 用户装了 Vulkan SDK / 环境注入 → libvulkan.1.dylib 在，ICD 是 MoltenVK；
//   * 我们随包带 Apache-2.0 MoltenVK dylib → libMoltenVK.dylib 直接当 loader
//     （它导出 vkGetInstanceProcAddr）。打哪个 candidates 顺序都覆盖。
//
// ---- 上游迁移指路（跨车道 I1/X-2，2026-11-21；Avalonia#22886） -----------------
// 本文件是 issue #22886 的"备选 1"实现：Avalonia 12.1.1 的
// IMetalPlatformSurfaceRenderingSession 只给 MTLTexture 不给 CAMetalDrawable，
// 公开 API 无 layer 通道，于是自建 CAMetalLayer（ImpellerMacMetalLayer）+
// MoltenVK 呈现。**若上游正式接受 #22886**（把 Drawable 暴露到
// IMetalPlatformSurfaceRenderingSession 上），本车道整条 MoltenVK/自挂 layer
// 路径应向干净修法迁移：
//   * 呈现面换成 IMetalPlatformSurfaceRenderingSession.Drawable →
//     ImpellerSurfaceCreateWrappedMetalDrawableNew（NImpeller 3.50.0.1 已含
//     该 C 入口——ildasm 证实）；context 从 ImpellerMacMoltenVk/
//     CreateVulkanNew 换成 CreateMetalNew（引擎自建系统设备，无 loader 依赖）；
//   * 删除本文件与 ImpellerMacMetalLayer 的自挂 layer shim（连带
//     ImpellerVulkanNative 的 NSView/vkCreateMetalSurfaceEXT 分支与 M1-M4 真机
//     清单——它们只属于这条绕行路线）；
//   * 迁移点是一个函数级的换面（README "What's ours vs upstream's" 表
//     #22886 行同此口径），选择器矩阵/降级文案随之收窄为"Metal 直连"。
// 迁移前本路线仍是 macOS 的唯一呈现路径；详见
// docs/audit/2026-11-21/impeller-lane-upstream-report.md §3 X-2 与 README
// "Contributing upstream"。
// ============================================================================

/// <summary>macOS-only Impeller Vulkan context creation over a MoltenVK
/// loader. Non-macOS callers get an honest (null, reason) — same contract as
/// <see cref="ImpellerContextFactory"/>; the loader names come from
/// <see cref="ImpellerVulkanLibrary"/> so the deep probe, the window path and
/// the diagnostics all see ONE loader truth.</summary>
internal static class ImpellerMacMoltenVk
{
    /// <summary>Creates the Impeller Vulkan context through the macOS loader
    /// candidates. Never throws; every failure is a reason string that names
    /// which link of the MoltenVK chain was missing (loader / instance /
    /// device).</summary>
    public static (ImpellerContext? Context, string Diagnostics) TryCreateContext()
    {
        if (!ImpellerMacMetalLayer.IsRuntimeSupported)
            return (null, "MoltenVK context path is macOS-only (runtime gate)");

        if (!ImpellerVulkanLibrary.TryLoad(out var loaderReason))
            return (null,
                $"MoltenVK/Vulkan loader not loadable ({loaderReason}) — install MoltenVK/Vulkan SDK or ship libMoltenVK.dylib next to the app");

        try
        {
            // Same delegation shape as ImpellerContextFactory's Vulkan path:
            // the loader-level vkGetInstanceProcAddr (instance==NULL) already
            // lives inside ImpellerVulkanLibrary.GetProcAddress.
            // Validation is opt-in (DASHSTUDIO_IMPELLER_VK_VALIDATION=1): the
            // Enable_vulkan_validation field is the ONLY knob the C settings
            // struct exposes; when requested, the vkdeep probe cross-checks
            // that the loader actually lists VK_LAYER_KHRONOS_validation so a
            // request MoltenVK cannot honor is reported, not swallowed.
            var validation = ImpellerVulkanValidation.Requested;
            var context = ImpellerContext.CreateVulkanNew(
                (instance, name) => ImpellerVulkanLibrary.GetProcAddress(instance, name),
                enable_vulkan_validation: validation);
            return context is null
                ? (null,
                    "CreateVulkanNew returned null — loader loaded but the Impeller VkInstance/device failed " +
                    (validation
                        ? $"(validation was requested via {ImpellerVulkanValidation.EnvironmentVariable}=1 — " +
                          "check VK_LAYER_KHRONOS_validation is installed; "
                        : "") +
                    "MoltenVK too old, no Metal device, or 32/64 mismatch); process stderr has the native detail")
                : (context, $"MoltenVK loader '{ImpellerVulkanLibrary.LoadedName ?? "?"}' → Impeller Vulkan context created" +
                            (validation ? " (validation ON)" : ""));
        }
        catch (Exception ex)
        {
            return (null, $"CreateVulkanNew threw {ex.GetType().Name}: {ex.Message}");
        }
    }
}
