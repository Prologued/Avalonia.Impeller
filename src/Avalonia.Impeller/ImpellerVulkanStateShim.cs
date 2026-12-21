using System.Runtime.InteropServices;

namespace Avalonia.Impeller;

/// <summary>
/// Android Vulkan draw-state diagnostics (opt-in via
/// <c>AVALONIA_IMPELLER_VK_STATE_TRACE=1</c>).
/// <para>
/// The 2026-12-21 probe used this shim to localize the missing geometry: the
/// window pass's dynamic viewport/scissor were <c>[0x1 1x-1]</c> and
/// <c>[0x0 1x1]</c> while the managed frame was 2400×3392, so geometry was
/// clipped and only the full-target clear survived. The actual 1×1 originates
/// in NImpeller's interop C API hardcoding <c>ISize::MakeWH(1,1)</c> and is
/// corrected by <see cref="Platform.ImpellerAndroidVulkanSwapchainSize"/>.
/// </para>
/// <para>
/// This shim is diagnostics only: it logs resolved device function names,
/// viewport/scissor calls, buffer binds and draw calls, and always forwards
/// the caller's arguments unchanged. Off unless the env switch is set.
/// </para>
/// </summary>
internal static unsafe class ImpellerVulkanStateShim
{
    private static readonly object LogGate = new();
    private static readonly HashSet<string> SeenNames = new(StringComparer.Ordinal);
    private static int _logCount;

    private static readonly bool Enabled =
        OperatingSystem.IsAndroid()
        && Environment.GetEnvironmentVariable("AVALONIA_IMPELLER_VK_STATE_TRACE") == "1";

    // Probe-only mode (default with STATE_TRACE): the vkGetDeviceProcAddr shim
    // is installed so every device function name is logged, but no state
    // command is wrapped and every lookup returns the real pointer. Set
    // AVALONIA_IMPELLER_VK_STATE_HOOKS=1 to enable the draw-state log shims.
    private static readonly bool HookCalls =
        Enabled
        && Environment.GetEnvironmentVariable("AVALONIA_IMPELLER_VK_STATE_HOOKS") == "1";

    private static readonly HashSet<string> SeenDeviceNames = new(StringComparer.Ordinal);

    private static int _expectedWidth;
    private static int _expectedHeight;

    private static IntPtr _realGetDeviceProcAddr;
    private static IntPtr _realCmdSetViewport;
    private static IntPtr _realCmdSetViewportWithCount;
    private static IntPtr _realCmdSetScissor;
    private static IntPtr _realCmdSetScissorWithCount;
    private static IntPtr _realCmdBindVertexBuffers;
    private static IntPtr _realCmdBindIndexBuffer;
    private static IntPtr _realCmdBindPipeline;
    private static IntPtr _realCmdDraw;
    private static IntPtr _realCmdDrawIndexed;

    private static readonly IntPtr HookDeviceProcAddr;
    private static readonly IntPtr HookCmdSetViewport;
    private static readonly IntPtr HookCmdSetViewportWithCount;
    private static readonly IntPtr HookCmdSetScissor;
    private static readonly IntPtr HookCmdSetScissorWithCount;
    private static readonly IntPtr HookCmdBindVertexBuffers;
    private static readonly IntPtr HookCmdBindIndexBuffer;
    private static readonly IntPtr HookCmdBindPipeline;
    private static readonly IntPtr HookCmdDraw;
    private static readonly IntPtr HookCmdDrawIndexed;

    static ImpellerVulkanStateShim()
    {
        if (!Enabled)
            return;

        HookDeviceProcAddr = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr>)&GetDeviceProcAddrHook;
        HookCmdSetViewport = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, uint, IntPtr, void>)&CmdSetViewportHook;
        HookCmdSetViewportWithCount = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, IntPtr, void>)&CmdSetViewportWithCountHook;
        HookCmdSetScissor = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, uint, IntPtr, void>)&CmdSetScissorHook;
        HookCmdSetScissorWithCount = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, IntPtr, void>)&CmdSetScissorWithCountHook;
        HookCmdBindVertexBuffers = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, uint, IntPtr, IntPtr, void>)&CmdBindVertexBuffersHook;
        HookCmdBindIndexBuffer = (IntPtr)(delegate* unmanaged<
            IntPtr, IntPtr, ulong, uint, void>)&CmdBindIndexBufferHook;
        HookCmdBindPipeline = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, IntPtr, void>)&CmdBindPipelineHook;
        HookCmdDraw = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, uint, uint, uint, void>)&CmdDrawHook;
        HookCmdDrawIndexed = (IntPtr)(delegate* unmanaged<
            IntPtr, uint, uint, uint, int, uint, void>)&CmdDrawIndexedHook;

        Log("Android Vulkan draw-state trace shims active (read-only; arguments are forwarded unchanged)");
    }

    /// <summary>Window extent supplied by <see cref="Platform.ImpellerVulkanWindowSurface"/> before
    /// the swapchain is created.</summary>
    public static void SetExpectedExtent(int width, int height)
    {
        if (!Enabled || width <= 0 || height <= 0)
            return;
        Volatile.Write(ref _expectedWidth, width);
        Volatile.Write(ref _expectedHeight, height);
        Log($"expected window extent set to {width}x{height}");
    }

    /// <summary>Called from the managed vkGetInstanceProcAddr delegate for every resolved
    /// name (trace only).</summary>
    public static void NoteResolved(string name, IntPtr realPtr)
    {
        if (!Enabled)
            return;
        lock (LogGate)
        {
            if (!SeenNames.Add(name))
                return;
        }
        Log($"resolved {name} → 0x{realPtr:X}");
    }

    /// <summary>Returns a state shim for names this class traces. The caller keeps the
    /// real pointer in its own fields.</summary>
    public static bool TryWrap(string name, IntPtr realPtr, out IntPtr hook)
    {
        hook = IntPtr.Zero;
        if (!Enabled || realPtr == IntPtr.Zero)
            return false;

        if (name == "vkGetDeviceProcAddr")
        {
            _realGetDeviceProcAddr = realPtr;
            hook = HookDeviceProcAddr;
            Log("wrapping vkGetDeviceProcAddr");
            return true;
        }

        if (!HookCalls)
            return false;

        switch (name)
        {
            case "vkCmdSetViewport":
                _realCmdSetViewport = realPtr;
                hook = HookCmdSetViewport;
                Log("wrapping vkCmdSetViewport");
                return true;
            case "vkCmdSetViewportWithCount":
            case "vkCmdSetViewportWithCountEXT":
                _realCmdSetViewportWithCount = realPtr;
                hook = HookCmdSetViewportWithCount;
                Log($"wrapping {name}");
                return true;
            case "vkCmdSetScissor":
                _realCmdSetScissor = realPtr;
                hook = HookCmdSetScissor;
                Log("wrapping vkCmdSetScissor");
                return true;
            case "vkCmdSetScissorWithCount":
            case "vkCmdSetScissorWithCountEXT":
                _realCmdSetScissorWithCount = realPtr;
                hook = HookCmdSetScissorWithCount;
                Log($"wrapping {name}");
                return true;
            case "vkCmdBindVertexBuffers":
                _realCmdBindVertexBuffers = realPtr;
                hook = HookCmdBindVertexBuffers;
                Log("wrapping vkCmdBindVertexBuffers");
                return true;
            case "vkCmdBindIndexBuffer":
                _realCmdBindIndexBuffer = realPtr;
                hook = HookCmdBindIndexBuffer;
                Log("wrapping vkCmdBindIndexBuffer");
                return true;
            case "vkCmdBindPipeline":
                _realCmdBindPipeline = realPtr;
                hook = HookCmdBindPipeline;
                Log("wrapping vkCmdBindPipeline");
                return true;
            case "vkCmdDraw":
                _realCmdDraw = realPtr;
                hook = HookCmdDraw;
                Log("wrapping vkCmdDraw");
                return true;
            case "vkCmdDrawIndexed":
                _realCmdDrawIndexed = realPtr;
                hook = HookCmdDrawIndexed;
                Log("wrapping vkCmdDrawIndexed");
                return true;
            default:
                return false;
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr GetDeviceProcAddrHook(IntPtr device, IntPtr pName)
    {
        var real = Volatile.Read(ref _realGetDeviceProcAddr);
        if (real == IntPtr.Zero)
            return IntPtr.Zero;
        var name = Marshal.PtrToStringAnsi(pName) ?? "";
        var ptr = ((delegate* unmanaged<IntPtr, IntPtr, IntPtr>)real)(device, pName);
        if (name.Length != 0)
            LogDeviceName(name, ptr);
        if (HookCalls && TryWrap(name, ptr, out var hook))
        {
            Log($"vkGetDeviceProcAddr({name}) → shim");
            return hook;
        }
        return ptr;
    }

    private static void LogDeviceName(string name, IntPtr ptr)
    {
        lock (LogGate)
        {
            if (!SeenDeviceNames.Add(name))
                return;
        }
        Log($"device-proc {name} → 0x{ptr:X}");
    }

    // ------------------------------------------------------------------
    // Draw-state logging (arguments are never modified)
    // ------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static void CmdSetViewportHook(IntPtr commandBuffer, uint firstViewport, uint viewportCount,
        IntPtr pViewports)
    {
        var real = Volatile.Read(ref _realCmdSetViewport);
        if (real == IntPtr.Zero)
            return;
        LogViewports("vkCmdSetViewport", firstViewport, viewportCount, pViewports);
        ((delegate* unmanaged<IntPtr, uint, uint, IntPtr, void>)real)
            (commandBuffer, firstViewport, viewportCount, pViewports);
    }

    [UnmanagedCallersOnly]
    private static void CmdSetViewportWithCountHook(IntPtr commandBuffer, uint viewportCount,
        IntPtr pViewports)
    {
        var real = Volatile.Read(ref _realCmdSetViewportWithCount);
        if (real == IntPtr.Zero)
            return;
        LogViewports("vkCmdSetViewportWithCount", 0, viewportCount, pViewports);
        ((delegate* unmanaged<IntPtr, uint, IntPtr, void>)real)
            (commandBuffer, viewportCount, pViewports);
    }

    [UnmanagedCallersOnly]
    private static void CmdSetScissorHook(IntPtr commandBuffer, uint firstScissor, uint scissorCount,
        IntPtr pScissors)
    {
        var real = Volatile.Read(ref _realCmdSetScissor);
        if (real == IntPtr.Zero)
            return;
        LogScissors("vkCmdSetScissor", firstScissor, scissorCount, pScissors);
        ((delegate* unmanaged<IntPtr, uint, uint, IntPtr, void>)real)
            (commandBuffer, firstScissor, scissorCount, pScissors);
    }

    [UnmanagedCallersOnly]
    private static void CmdSetScissorWithCountHook(IntPtr commandBuffer, uint scissorCount,
        IntPtr pScissors)
    {
        var real = Volatile.Read(ref _realCmdSetScissorWithCount);
        if (real == IntPtr.Zero)
            return;
        LogScissors("vkCmdSetScissorWithCount", 0, scissorCount, pScissors);
        ((delegate* unmanaged<IntPtr, uint, IntPtr, void>)real)
            (commandBuffer, scissorCount, pScissors);
    }

    // ------------------------------------------------------------------
    // Vertex / draw calls
    // ------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static void CmdBindVertexBuffersHook(IntPtr commandBuffer, uint firstBinding,
        uint bindingCount, IntPtr pBuffers, IntPtr pOffsets)
    {
        var real = Volatile.Read(ref _realCmdBindVertexBuffers);
        if (real == IntPtr.Zero)
            return;
        if (pBuffers != IntPtr.Zero && pOffsets != IntPtr.Zero)
        {
            var buffers = (IntPtr*)pBuffers;
            var offsets = (ulong*)pOffsets;
            var n = (int)Math.Min(bindingCount, 4u);
            var parts = new List<string>(n);
            for (var i = 0; i < n; i++)
                parts.Add($"b{firstBinding + (uint)i}=0x{buffers[i]:X}@0x{offsets[i]:X}");
            Log($"vkCmdBindVertexBuffers count={bindingCount} [{string.Join(",", parts)}]");
        }
        ((delegate* unmanaged<IntPtr, uint, uint, IntPtr, IntPtr, void>)real)
            (commandBuffer, firstBinding, bindingCount, pBuffers, pOffsets);
    }

    [UnmanagedCallersOnly]
    private static void CmdBindIndexBufferHook(IntPtr commandBuffer, IntPtr buffer, ulong offset,
        uint indexType)
    {
        var real = Volatile.Read(ref _realCmdBindIndexBuffer);
        if (real == IntPtr.Zero)
            return;
        Log($"vkCmdBindIndexBuffer buffer=0x{buffer:X} offset=0x{offset:X} type={indexType}");
        ((delegate* unmanaged<IntPtr, IntPtr, ulong, uint, void>)real)
            (commandBuffer, buffer, offset, indexType);
    }

    [UnmanagedCallersOnly]
    private static void CmdBindPipelineHook(IntPtr commandBuffer, uint bindPoint, IntPtr pipeline)
    {
        var real = Volatile.Read(ref _realCmdBindPipeline);
        if (real == IntPtr.Zero)
            return;
        Log($"vkCmdBindPipeline bindPoint={bindPoint} pipeline=0x{pipeline:X}");
        ((delegate* unmanaged<IntPtr, uint, IntPtr, void>)real)(commandBuffer, bindPoint, pipeline);
    }

    [UnmanagedCallersOnly]
    private static void CmdDrawHook(IntPtr commandBuffer, uint vertexCount, uint instanceCount,
        uint firstVertex, uint firstInstance)
    {
        var real = Volatile.Read(ref _realCmdDraw);
        if (real == IntPtr.Zero)
            return;
        Log($"vkCmdDraw vertices={vertexCount} instances={instanceCount} firstVertex={firstVertex} firstInstance={firstInstance}");
        ((delegate* unmanaged<IntPtr, uint, uint, uint, uint, void>)real)
            (commandBuffer, vertexCount, instanceCount, firstVertex, firstInstance);
    }

    [UnmanagedCallersOnly]
    private static void CmdDrawIndexedHook(IntPtr commandBuffer, uint indexCount, uint instanceCount,
        uint firstIndex, int vertexOffset, uint firstInstance)
    {
        var real = Volatile.Read(ref _realCmdDrawIndexed);
        if (real == IntPtr.Zero)
            return;
        Log($"vkCmdDrawIndexed indices={indexCount} instances={instanceCount} firstIndex={firstIndex} vertexOffset={vertexOffset} firstInstance={firstInstance}");
        ((delegate* unmanaged<IntPtr, uint, uint, uint, int, uint, void>)real)
            (commandBuffer, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
    }

    // ------------------------------------------------------------------
    // Helpers / struct projections
    // ------------------------------------------------------------------

    private static void LogViewports(string call, uint first, uint count, IntPtr pViewports)
    {
        if (pViewports == IntPtr.Zero)
        {
            Log($"{call} first={first} count={count} (null viewports)");
            return;
        }
        var p = (Viewport*)pViewports;
        var n = (int)Math.Min(count, 4u);
        var parts = new List<string>(n);
        for (var i = 0; i < n; i++)
            parts.Add($"{p[i].X}x{p[i].Y} {p[i].Width}x{p[i].Height}");
        Log($"{call} first={first} count={count} [{string.Join(",", parts)}] expected={Expected()}");
    }

    private static void LogScissors(string call, uint first, uint count, IntPtr pScissors)
    {
        if (pScissors == IntPtr.Zero)
        {
            Log($"{call} first={first} count={count} (null scissors)");
            return;
        }
        var p = (Rect2D*)pScissors;
        var n = (int)Math.Min(count, 4u);
        var parts = new List<string>(n);
        for (var i = 0; i < n; i++)
            parts.Add($"{p[i].Offset.X}x{p[i].Offset.Y} {p[i].Extent.Width}x{p[i].Extent.Height}");
        Log($"{call} first={first} count={count} [{string.Join(",", parts)}] expected={Expected()}");
    }

    private static string Expected()
        => $"{Volatile.Read(ref _expectedWidth)}x{Volatile.Read(ref _expectedHeight)}";

    private static void Log(string message)
    {
        if (Interlocked.Increment(ref _logCount) > 2000)
            return;
        try
        {
            lock (LogGate)
            {
                Console.WriteLine("[ImpellerVkState] " + message);
                Console.Out.Flush();
            }
        }
        catch
        {
            // Diagnostics must never turn a draw failure into a crash.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Offset2D
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Extent2D
    {
        public uint Width;
        public uint Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect2D
    {
        public Offset2D Offset;
        public Extent2D Extent;
    }
}
