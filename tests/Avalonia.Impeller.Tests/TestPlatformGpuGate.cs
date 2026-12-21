using System.Runtime.CompilerServices;
using Avalonia.Impeller.Platform;

namespace Avalonia.Impeller.Tests;

/// <summary>Headless Linux CI runs the CPU/contract tests; native GLES tests
/// need a real display/GPU. The gate is opt-in for real Linux GPUs via
/// YUANSTUDIO_IMPELLER_ALLOW_LINUX_GPU_TESTS=1.</summary>
internal static class TestPlatformGpuGate
{
    private static bool _disabled;

    public static bool Disabled => _disabled;

    [ModuleInitializer]
    internal static void Initialize()
    {
        if (!OperatingSystem.IsLinux())
            return;
        if (Environment.GetEnvironmentVariable("YUANSTUDIO_IMPELLER_ALLOW_LINUX_GPU_TESTS") == "1")
            return;
        _disabled = true;
        ImpellerOffscreenRenderer.DisableAvailabilityForTests(
            "Linux headless CI: native GLES tests disabled. Set YUANSTUDIO_IMPELLER_ALLOW_LINUX_GPU_TESTS=1 on a real GPU host to run them.");
    }
}
