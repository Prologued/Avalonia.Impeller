using System.Runtime.InteropServices;

namespace Avalonia.Impeller;

/// <summary>
/// Android Vulkan pipeline-creation gate (2026-12-21).
/// <para>
/// Evidence: on the OnePlus Pad 2 Pro (Adreno 830 / Android 16) Impeller's
/// Vulkan context creates its default pipeline set on several worker threads.
/// Creating every pipeline alone, or 32 identical pipelines concurrently,
/// always compiles; the mixed default set intermittently failed with
/// <c>AdrenoVK: Shader compilation failed for shaderType: 0</c> followed by
/// SIGABRT/SIGSEGV in a worker thread. <c>VkPipelineCache</c> is a
/// host-synchronized object, and Impeller's <c>PipelineVK::Create</c> calls
/// <c>vkCreateGraphicsPipelines</c> on that shared cache from the compile
/// queue without serialization. Serializing the call in the managed
/// <c>vkGetInstanceProcAddr</c> delegate eliminated every pipeline failure on
/// that device (probe: zero failures across fresh installs; frames then
/// presented).
/// </para>
/// <para>
/// This is Android-only and forwards to the real loader pointer. Default on
/// for Android (pipeline creation is one-time, so the serialization cost is
/// negligible); <c>AVALONIA_IMPELLER_VK_PIPELINE_GATE=0</c> restores the old
/// behavior. The gate does not change shaders, descriptors or presentation.
/// </para>
/// <para>
/// Android Vulkan swapchain extent (same device): NImpeller's interop C API
/// creates the KHR swapchain with <c>ISize::MakeWH(1, 1)</c>, and Android
/// compiles out the later surface-size recovery. The managed
/// <see cref="Platform.ImpellerAndroidVulkanSwapchainSize"/> bridge writes the
/// compositor extent into the version-pinned <c>KHRSwapchainVK</c>; the next
/// acquire recreates the chain at 2400×3392. With that correction the probe
/// renders the full scene (background, rectangle, ellipse, Latin/CJK text).
/// Vulkan stays opt-in until NImpeller exposes a surface-size C API; GLES
/// remains the verified default.
/// </para>
/// </summary>
internal static unsafe class ImpellerVulkanPipelineGate
{
    private static readonly object CallGate = new();
    private static IntPtr _realCreateGraphicsPipelines;
    private static int _gateCalls;

    private static readonly bool Enabled =
        OperatingSystem.IsAndroid() && EnvFlag("AVALONIA_IMPELLER_VK_PIPELINE_GATE", defaultOn: true);

    private static readonly IntPtr HookCreateGraphicsPipelines;

    static ImpellerVulkanPipelineGate()
    {
        if (!Enabled)
            return;

        HookCreateGraphicsPipelines = (IntPtr)(delegate* unmanaged<
            IntPtr, IntPtr, uint, IntPtr, IntPtr, IntPtr, int>)&CreateGraphicsPipelinesHook;
        Console.WriteLine("[ImpellerVk] Android Vulkan pipeline-creation gate active (serialized vkCreateGraphicsPipelines)");
    }

    /// <summary>Called from the managed <c>vkGetInstanceProcAddr</c> delegate
    /// NImpeller uses for its Vulkan context. Returns the real loader pointer,
    /// or the serializing shim for <c>vkCreateGraphicsPipelines</c>.</summary>
    public static IntPtr GetProcAddress(IntPtr instance, string name, Func<IntPtr> real)
    {
        var realPtr = real();

        // Draw-state diagnosis is independent of the gate (it has its own env
        // switch and is off by default). It must see every resolved name before
        // the pipeline gate's early return.
        if (OperatingSystem.IsAndroid())
        {
            ImpellerVulkanStateShim.NoteResolved(name, realPtr);
            if (ImpellerVulkanStateShim.TryWrap(name, realPtr, out var stateHook))
                return stateHook;
        }

        if (!Enabled || name != "vkCreateGraphicsPipelines")
            return realPtr;

        _realCreateGraphicsPipelines = realPtr;
        return HookCreateGraphicsPipelines;
    }

    [UnmanagedCallersOnly]
    private static int CreateGraphicsPipelinesHook(
        IntPtr device,
        IntPtr pipelineCache,
        uint createInfoCount,
        IntPtr pCreateInfos,
        IntPtr pAllocator,
        IntPtr pPipelines)
    {
        var real = Volatile.Read(ref _realCreateGraphicsPipelines);
        if (real == IntPtr.Zero)
            return -3; // VK_ERROR_INITIALIZATION_FAILED

        int result;
        lock (CallGate)
        {
            result = ((delegate* unmanaged<IntPtr, IntPtr, uint, IntPtr, IntPtr, IntPtr, int>)
                real)(device, pipelineCache, createInfoCount, pCreateInfos, pAllocator, pPipelines);
            if (Interlocked.Increment(ref _gateCalls) <= 3)
                Console.WriteLine($"[ImpellerVk] serialized vkCreateGraphicsPipelines({createInfoCount}) → {result}");
        }
        return result;
    }

    /// <summary>Opt-in surface-path step log (env
    /// <c>AVALONIA_IMPELLER_VK_SURFACE_TRACE=1</c>). Kept separate from the
    /// pipeline gate so normal runs stay quiet.</summary>
    internal static void Diag(string message)
    {
        if (Environment.GetEnvironmentVariable("AVALONIA_IMPELLER_VK_SURFACE_TRACE") == "1")
            Console.WriteLine("[ImpellerVk] " + message);
    }

    private static bool EnvFlag(string name, bool defaultOn)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultOn;
        return value.Trim() switch
        {
            "0" or "false" or "off" => false,
            "1" or "true" or "on" => true,
            _ => defaultOn,
        };
    }
}
