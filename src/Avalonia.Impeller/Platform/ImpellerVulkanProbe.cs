using NImpeller;

namespace Avalonia.Impeller.Platform;

/// <summary>The deep Vulkan probe, kept separate so its disposals stay
/// obvious (same discipline as <see cref="ImpellerGlProbe"/> for GL): the
/// Impeller Vulkan context, a REAL throwaway window, the VkSurfaceKHR, the
/// NImpeller swapchain, one display list, present — all created and torn down
/// on the calling thread, in reverse order, in one method. Everything below
/// was machine-verified end to end on win-x64 before being wired (2026-11-19,
/// .vkrecon/vkdemo): vkGetInstanceProcAddr(Impeller's instance) resolves the
/// platform WSI extension, the surface succeeds, and the swapchain chain
/// (create → acquire → draw → present → dispose) runs clean — the R2 lane
/// had only audited the API surface, never executed it.
///
/// Failure semantics mirror the GL probe: every failing path sets the
/// selector's last-probe-failure text and returns false. The selector treats
/// a Vulkan failure as NON-terminal (the GL ladder decides next); the probe
/// cache pass/fail bookkeeping lives in
/// <see cref="ImpellerRenderBackendSelector.DeepProbeVulkan"/>.</summary>
internal static class ImpellerVulkanProbe
{
    public static bool Run()
    {
        // Loader (vkGetInstanceProcAddr) — the only static surface we need.
        if (!ImpellerVulkanLibrary.TryLoad(out var loaderReason))
        {
            FailWith($"Vulkan loader not loadable ({loaderReason})");
            return false;
        }

        // Platform dispatch: which descriptor + which throwaway window. The
        // matrix has already gated the platform before this runs (Windows /
        // Linux-X11 / macOS-Cocoa; Android has no pre-window probe and never
        // reaches here). The descriptor comes from the ONE shared table so the
        // probe and the window path cannot disagree (2026-11-19 WSLg lesson).
        var facts = ImpellerWindowSurface.FactsOverrideForTests is { } factsFn
            ? factsFn()
            : ImpellerPlatformMatrix.CurrentFacts();
        var platform = ImpellerPlatformMatrix.DescribeVulkan(facts);
        var descriptor = ImpellerVulkanNative.DescriptorFor(platform.WindowSystem);
        if (descriptor.Length == 0)
        {
            FailWith($"no Vulkan surface bridge for {platform.Title}");
            return false;
        }

        IntPtr probeWindow = IntPtr.Zero;
        Action cleanupWindow = static () => { };
        IntPtr x11Display = IntPtr.Zero;
        IntPtr surfaceKhr = IntPtr.Zero;
        ImpellerContext? imp = null;
        ImpellerVulkanSwapchain? swapchain = null;
        ImpellerSurface? surface = null;
        ImpellerDisplayList? dl = null;
        ImpellerDisplayListBuilder? builder = null;
        try
        {
            if (descriptor == "HWND")
            {
                if (ImpellerVulkanProbeWindow.TryCreateWin32() is not { } win)
                {
                    FailWith("probe window creation failed (hidden 1x1 HWND)");
                    return false;
                }
                (probeWindow, cleanupWindow) = (win.Hwnd, win.Cleanup);
            }
            else if (descriptor == "XID")
            {
                x11Display = ImpellerVulkanX11.TryOpenDisplay(out var xReason);
                if (x11Display == IntPtr.Zero)
                {
                    FailWith($"X11 connection unavailable ({xReason})");
                    return false;
                }
                probeWindow = ImpellerVulkanX11.CreateProbeWindow(x11Display);
                if (probeWindow == IntPtr.Zero)
                {
                    FailWith("X probe window creation failed (1x1 XCreateSimpleWindow)");
                    return false;
                }
            }
            else if (descriptor == "NSView")
            {
                // macOS (lane B): a bare offscreen NSView hosting a CAMetalLayer
                // at 8×8 — no NSWindow needed for a create→acquire→draw→present
                // round trip IF an unparented CAMetalLayer presents cleanly
                // (TODO(MAC-VERIFY) M3 — canonical in
                // ImpellerMacMetalLayer.TryCreateProbeView; escalation to a real
                // NSWindow is the documented fallback).
                if (!ImpellerMacMetalLayer.TryCreateProbeView(out var probeView, out var probeLayer, out var ownsLayer, out var macReason))
                {
                    FailWith($"macOS probe view/CAMetalLayer unavailable ({macReason})");
                    return false;
                }
                // The Vulkan boundary for "NSView" is the LAYER, not the view;
                // the view is only the ObjC owner. ownsLayer = the +1 retain
                // from [CAMetalLayer new] is OURS — release it too (2026-11-21
                // audit: the host layer's retain does not cover our +1).
                probeWindow = probeLayer;
                cleanupWindow = () =>
                {
                    if (ownsLayer)
                        ImpellerMacMetalLayer.Release(probeLayer);
                    ImpellerMacMetalLayer.Release(probeView);
                };
            }
            else
            {
                FailWith($"probe platform {descriptor} cannot create an offscreen window");
                return false;
            }

            // macOS routes to the MoltenVK loader candidates — the generic
            // factory refuses macOS (its message predates this lane).
            // Validation: opt-in via DASHSTUDIO_IMPELLER_VK_VALIDATION=1; the
            // readiness/layer diagnostics below name an unsatisfiable request
            // instead of letting the loader drop it silently.
            var (context, contextDiag) = platform.WindowSystem == ImpellerWindowSystem.Cocoa
                ? ImpellerMacMoltenVk.TryCreateContext()
                : ImpellerContextFactory.TryCreateVulkan(ImpellerVulkanValidation.Requested);
            imp = context;
            if (imp is null)
            {
                FailWith($"Impeller Vulkan context creation failed ({contextDiag})");
                return false;
            }

            var info = imp.GetVulkanInfo();
            if (info is null)
            {
                FailWith("Impeller context reports no Vulkan instance/device (GetVulkanInfo null)");
                return false;
            }
            var vkInstance = info.Value.Vk_instance;

            var devices = ImpellerVulkanNative.DescribePhysicalDevices(vkInstance);
            ImpellerBackendDiagnostics.Note("probe-vk", $"context OK ({devices})");

            // 启用链观测（2026-11-21，任务②）：请求表 → loader 层枚举 → 实例
            // 启用判定，一行进 ProbeLog。第一枪验证点（macOS：Impeller 的
            // VkInstance 是否启用 VK_EXT_metal_surface）就是这行的
            // enabled-on-Impeller-VkInstance 字段——vkdeep 强制重跑时必出。
            // ImpellerContextCreateVulkanNew 的 settings 结构没有扩展请求面
            // （ildasm 实证），所以"请求路径"以请求表 + 观测落实，不假装能
            // 下传清单。
            ImpellerVulkanNative.SurfaceFunctionForDescriptor(descriptor, out var surfaceFunction, out _);
            var requiredExtension = ImpellerVulkanNative.RequiredWsiExtensionForDescriptor(descriptor);
            var extensions = ImpellerVulkanNative.TryEnumerateInstanceExtensions(out var extReason);
            var listed = requiredExtension.Length > 0 && extensions.Contains(requiredExtension);
            var enabled = ImpellerVulkanLibrary.GetProcAddress(vkInstance, surfaceFunction) != IntPtr.Zero;
            ImpellerBackendDiagnostics.Note("probe-vk",
                ImpellerVulkanNative.DescribeWsiExtensionReadiness(descriptor, listed, enabled)
                + (extReason.Length == 0 ? "" : $" (enumeration degraded: {extReason})"));

            // 分层不静默（任务②）：验证层被显式请求（DASHSTUDIO_IMPELLER_VK_VALIDATION=1）
            // 而 loader 不提供时点名——MoltenVK 机器没装 SDK 验证层时,
            // enableValidation 的请求会失败或被 loader 静默丢弃，这里把
            // "请求了但没有"变成一行可读证据。未请求时不枚举（省探针时间）。
            if (ImpellerVulkanValidation.Requested)
            {
                var layers = ImpellerVulkanNative.TryEnumerateInstanceLayers(out var layerReason);
                var hasValidation = layers.Contains(ImpellerVulkanNative.ValidationLayerName);
                ImpellerBackendDiagnostics.Note("probe-vk",
                    hasValidation
                        ? $"validation: {ImpellerVulkanNative.ValidationLayerName} listed by the loader — request is satisfiable"
                        : $"validation: {ImpellerVulkanNative.ValidationLayerName} NOT listed by the loader — the " +
                          $"{ImpellerVulkanValidation.EnvironmentVariable}=1 request cannot be honored " +
                          "(install the Vulkan SDK validation layer or unset the flag)" +
                          (layerReason.Length == 0 ? "" : $" (enumeration degraded: {layerReason})"));
            }

            if (!ImpellerVulkanNative.TryCreateSurfaceKHR(
                    vkInstance, descriptor, probeWindow, x11Display,
                    name => ImpellerVulkanLibrary.GetProcAddress(vkInstance, name),
                    out surfaceKhr, out var surfaceReason))
            {
                FailWith($"VkSurfaceKHR({descriptor}) failed: {surfaceReason}");
                return false;
            }

            swapchain = imp.VulkanSwapchainCreateNew(surfaceKhr);
            if (swapchain is null)
            {
                FailWith("NImpeller swapchain creation failed from the probe surface");
                return false;
            }

            surface = swapchain.AcquireNextSurfaceNew();
            if (surface is null)
            {
                FailWith("AcquireNextSurfaceNew returned null on the fresh swapchain");
                return false;
            }

            builder = ImpellerDisplayListBuilder.New(null)
                ?? throw new InvalidOperationException("ImpellerDisplayListBuilder.New returned null during the Vulkan probe");
            var paint = ImpellerPaint.New();
            if (paint is null)
            {
                FailWith("ImpellerPaint.New returned null");
                return false;
            }
            using (paint)
            {
                paint.SetColor(ImpellerColor.FromArgb(255, 32, 40, 32));
                builder.DrawRect(new ImpellerRect(0, 0, 8, 8), paint);
            }
            dl = builder.CreateDisplayListNew();
            if (dl is null)
            {
                FailWith("display list build failed");
                return false;
            }
            // The C SDK's draw/present return bool-as-int: non-zero = success
            // (same convention the GL probe pins).
            var drew = surface.DrawDisplayList(dl) != 0;
            var presented = surface.Present() != 0;
            ImpellerBackendDiagnostics.Note("probe-vk",
                $"context OK, surface OK, swapchain OK, draw={drew}, present={presented}");
            if (!drew || !presented)
            {
                FailWith($"Impeller draw/present failed (draw={drew}, present={presented})");
                return false;
            }
            return true;
        }
        finally
        {
            dl?.Dispose();
            builder?.Dispose();
            surface?.Dispose();
            swapchain?.Dispose();
            // Ownership (verified 2026-11-19, .vkrecon/vkprobe): the swapchain
            // Dispose CONSUMES the VkSurfaceKHR — destroying it here would be
            // a double destroy (heap corruption → coreclr 0xC0000409). The
            // probe window (HWND / X window) is a different object and still
            // needs its own teardown.
            if (imp is not null)
                imp.Dispose();
            cleanupWindow();
            if (x11Display != IntPtr.Zero)
                ImpellerVulkanX11.CloseDisplay(x11Display);
        }
    }

    private static void FailWith(string reason)
    {
        ImpellerRenderBackendSelector.SetLastProbeFailure(reason);
        ImpellerBackendDiagnostics.Note("probe-vk", $"FAILED: {reason}");
    }
}
