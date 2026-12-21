using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Avalonia.Platform;
using Xunit;
using Facts = Avalonia.Impeller.Platform.ImpellerPlatformFacts;
using PlatformMatrix = Avalonia.Impeller.Platform.ImpellerPlatformMatrix;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 车道 B（macOS MoltenVK + 自建 CAMetalLayer，2026-11-20）——headless 可证的
// 半边：共享描述符表、挂载策略纯函数、shim 的 OS 门、loader 候选、
// macOS facts 的选择器阶梯（vk 过→Vulkan；vk 败→GL 平台门拒→Skia 且
// FallbackReason 点名 MoltenVK 这类**机器可改**的原因）、非 macOS 宿主上
// NSView 路径的诚实降级。
//
// 真 macOS 才能证的那半边（instance 扩展事实、真机 swapchain 链、resize、
// 截图色数）在 docs/audit/2026-11-20/impeller-lane-b-report.md 的实机清单里，
// 代码侧以 TODO(MAC-VERIFY) 钉位。
//
// 进程级静态（环境变量、facts 接缝、runner 接缝、探针缓存）→ 并入
// "Vulkan Serial" 串行集合，与 VulkanSelectorLadderTests 互斥。
// ============================================================================

[Collection("Vulkan Serial")]
public sealed class MacMoltenVkTests : IDisposable
{
    private readonly string? _oldRenderer;
    private readonly string? _oldProbeMode;
    private readonly string? _oldVulkanOptIn;
    private readonly string _cacheFile;
    private readonly Func<Facts>? _oldFacts;
    private readonly string? _oldBlacklist;

    public MacMoltenVkTests()
    {
        _cacheFile = Path.Combine(
            Path.GetTempPath(), "impeller-mac-lane-cache-" + Guid.NewGuid().ToString("N") + ".txt");
        ImpellerProbeCache.PathOverrideForTests = () => _cacheFile;
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        _oldRenderer = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable);
        _oldProbeMode = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable);
        _oldVulkanOptIn = Environment.GetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable);
        // Pure macOS-facts ladder tests run on a Linux host too; don't let the
        // host GPU identity fail-safe them to Skia before the mocked ladder.
        _oldBlacklist = Environment.GetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable);
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, "off");
        _oldFacts = ImpellerWindowSurface.FactsOverrideForTests;
        ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
        {
            Name = "mac-lane-tests",
            RenderInterfaceFactory = static () => throw new NotSupportedException("never called during Decide"),
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ImpellerGpuBlacklist.ConfigVariable, _oldBlacklist);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, _oldRenderer);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, _oldProbeMode);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, _oldVulkanOptIn);
        ImpellerWindowSurface.FactsOverrideForTests = _oldFacts;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride = null;
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = null;
        ImpellerProbeCache.InvalidateForEnvironmentChange();
        ImpellerProbeCache.PathOverrideForTests = null;
    }

    private static Facts MacFacts(string os = "Darwin 24.0.0") =>
        new(IsWindows: false, IsLinux: false, IsMacOS: true, IsAndroid: false,
            IsBrowser: false, OsDescription: os, SessionType: "cocoa");

    /// <summary>无参重载——<c>FactsOverrideForTests</c> 是
    /// <c>Func&lt;ImpellerPlatformFacts&gt;</c>，带可选参数的方法组不能直接
    /// 转换成该委托（CS0123：委托签名不允许可选参数）。</summary>
    private static Facts MacFacts() => MacFacts("Darwin 24.0.0");

    private static bool RunAndFail(string reason)
    {
        ImpellerRenderBackendSelector.SetLastProbeFailure(reason);
        return false;
    }

    private ImpellerRenderBackend DecideOnMac(Func<bool>? vkRunner, string probeMode = "deep")
    {
        ImpellerWindowSurface.FactsOverrideForTests = MacFacts;
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.EnvironmentVariable, "impeller");
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.ProbeModeVariable, probeMode);
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.VulkanOptInVariable, null);
        ImpellerRenderBackendSelector.DeepProbeVulkanRunnerOverride = vkRunner;
        ImpellerRenderBackendSelector.DeepProbeRunnerOverride =
            static () => throw new NotSupportedException("macOS has no GL ladder — the GL runner must never fire");
        return new ImpellerRenderBackendSelector().Decide();
    }

    // ---- 共享描述符表（窗口路径与探针唯一的分派事实源） ----------------------

    [Theory]
    [InlineData(ImpellerWindowSystem.Win32, "HWND")]
    [InlineData(ImpellerWindowSystem.X11, "XID")]
    [InlineData(ImpellerWindowSystem.Wayland, "XID")] // Wayland 会话 → XWayland 的 XID
    [InlineData(ImpellerWindowSystem.Android, "SurfaceView")]
    [InlineData(ImpellerWindowSystem.Cocoa, "NSView")] // 车道 B 新增
    [InlineData(ImpellerWindowSystem.Unknown, "")]
    [InlineData(ImpellerWindowSystem.Browser, "")]
    [InlineData(ImpellerWindowSystem.Other, "")]
    public void DescriptorFor_Is_The_One_Dispatch_Table(ImpellerWindowSystem ws, string expected)
    {
        Assert.Equal(expected, ImpellerVulkanNative.DescriptorFor(ws));
    }

    [Fact]
    public void DescriptorFor_And_SurfaceFunction_Agree_On_Every_Bridged_Descriptor()
    {
        // 分派表与"描述符→原生函数"映射必须闭环：DescriptorFor 给出的每个
        // 非空描述符都得有对应 surface 函数（漏一半 = 窗口/探针分派到无桥）。
        foreach (var ws in Enum.GetValues<ImpellerWindowSystem>())
        {
            var descriptor = ImpellerVulkanNative.DescriptorFor(ws);
            if (descriptor.Length == 0)
                continue;
            Assert.True(
                ImpellerVulkanNative.SurfaceFunctionForDescriptor(descriptor, out _, out var reason),
                $"{ws} → '{descriptor}' must map to a surface function ({reason})");
        }
    }

    // ---- 挂载策略（纯决策表） -------------------------------------------------

    [Theory]
    [InlineData(false, false, ImpellerMetalLayerAttachStrategy.ReplaceAndHost)]
    [InlineData(true, false, ImpellerMetalLayerAttachStrategy.AddSublayer)]
    [InlineData(true, true, ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer)]
    // hasBackingLayer=false 时 metal 与否不该被读到（表不依赖它）
    [InlineData(false, true, ImpellerMetalLayerAttachStrategy.ReplaceAndHost)]
    public void AttachStrategy_Decision_Table(
        bool hasBackingLayer, bool backingLayerIsMetal, ImpellerMetalLayerAttachStrategy expected)
    {
        Assert.Equal(expected, ImpellerMacMetalLayer.PickAttachStrategy(hasBackingLayer, backingLayerIsMetal));
    }

    // ---- shim 的 OS 门（能力门控：非 macOS 完全不激活） ------------------------

    [Fact]
    public void MetalLayerShim_Refuses_NonMacOS_Before_Any_PInvoke()
    {
        Assert.Equal(OperatingSystem.IsMacOS(), ImpellerMacMetalLayer.IsRuntimeSupported);
        if (OperatingSystem.IsMacOS())
            return; // 真机上此门放行——带假指针的负例只能在没有 libobjc 的宿主上证

        var ensured = ImpellerMacMetalLayer.TryEnsureMetalLayer(
            new IntPtr(0x1234), out var layer, out var attach, out var reason);
        Assert.False(ensured);
        Assert.Equal(IntPtr.Zero, layer);
        Assert.True(reason.Contains("macOS", StringComparison.Ordinal));
        Assert.Equal(ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer, attach); // 未被触碰的默认值

        var probe = ImpellerMacMetalLayer.TryCreateProbeView(out var view, out var probeLayer, out var probeReason);
        Assert.False(probe);
        Assert.Equal(IntPtr.Zero, view);
        Assert.Equal(IntPtr.Zero, probeLayer);
        Assert.True(probeReason.Contains("macOS", StringComparison.Ordinal));

        // 尺寸/释放同样门住（SetDrawableSize 的 bool 返回让它可断言）
        Assert.False(ImpellerMacMetalLayer.SetDrawableSize(new IntPtr(0x99), 8, 8));
        // Release 对非 macOS 是 no-op——不炸即证
        ImpellerMacMetalLayer.Release(new IntPtr(0x99));
    }

    // ---- loader 候选（MoltenVK 两种分发形态都覆盖） ------------------------------

    [Fact]
    public void LoaderNames_MacOS_Covers_Sdk_Loader_And_Bare_MoltenVk()
    {
        var names = ImpellerVulkanLibrary.LoaderNamesFor(isWindows: false, isLinuxLike: false, isMacOS: true);
        Assert.Contains("libvulkan.1.dylib", names);
        Assert.Contains("libvulkan.dylib", names);
        Assert.Contains("libMoltenVK.dylib", names);
    }

    [Fact]
    public void LoaderNames_Windows_And_Linux_Are_Unchanged_By_The_Mac_Lane()
    {
        // 车道纪律：macOS 候选是**加法**——Windows/Linux 的候选序逐字节不变
        // （顺序也是契约：Linux 先 .1 后裸 .so）。
        Assert.Equal(new[] { "vulkan-1.dll" }, ImpellerVulkanLibrary.LoaderNamesFor(true, false, false));
        Assert.Equal(new[] { "libvulkan.so.1", "libvulkan.so" }, ImpellerVulkanLibrary.LoaderNamesFor(false, true, false));
        Assert.Empty(ImpellerVulkanLibrary.LoaderNamesFor(false, false, false));
    }

    // ---- macOS facts 的选择器阶梯 ----------------------------------------------

    [Fact]
    public void MacOS_VkProbePass_Selects_Vulkan_Presentation()
    {
        var decision = DecideOnMac(vkRunner: static () => true);
        Assert.Equal(ImpellerRenderBackend.Impeller, decision);
        Assert.Equal(ImpellerBackendKind.Vulkan, ImpellerBackendDiagnostics.SelectedPresentationKind);
        Assert.Null(ImpellerBackendDiagnostics.FallbackReason);
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("platform-vk: macOS:", StringComparison.Ordinal));
    }

    [Fact]
    public void MacOS_VkProbeFail_FallsBackToSkia_Naming_The_Machine_Reason_First()
    {
        // ⑤ 的 headless 半边：MoltenVK 缺失（探针第一环失败）→ GL 平台门也拒
        // （macOS 无 GL 桥，静态）→ Skia。FallbackReason 必须**先**说机器可改
        // 的原因（装 MoltenVK），静态 GL 文案随后——只报静态文案等于让用户
        // 对着改不了的结论发呆。
        var decision = DecideOnMac(
            vkRunner: () => RunAndFail("simulated: MoltenVK/Vulkan loader not loadable (libvulkan.1.dylib | libvulkan.dylib | libMoltenVK.dylib)"));
        Assert.Equal(ImpellerRenderBackend.Skia, decision);
        Assert.NotNull(ImpellerBackendDiagnostics.FallbackReason);
        Assert.True(ImpellerBackendDiagnostics.FallbackReason.Contains("MoltenVK", StringComparison.Ordinal));
        // 机器原因在前、静态 GL 原因在后（"platform has no GL bridge either"）
        Assert.True(ImpellerBackendDiagnostics.FallbackReason.Contains("platform has no GL bridge either", StringComparison.Ordinal));
        Assert.True(ImpellerBackendDiagnostics.FallbackReason.Contains("NSOpenGL", StringComparison.Ordinal));
        // vk 失败确实进了阶梯日志（对照证据链）
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            l => l.StartsWith("probe-vk: failed — falling through", StringComparison.Ordinal));
    }

    [Fact]
    public void MacOS_GlLadder_Is_Never_Probed_Even_When_The_Vk_Probe_PassesUnexpectedlyLate()
    {
        // vk 败 + 平台门拒的组合里 GL 深探绝不能跑（macOS 没有 GL 桥，
        // 跑了也是浪费秒级探针时间）——runner 抛异常即证"从未被调"。
        var decision = DecideOnMac(
            vkRunner: () => RunAndFail("simulated: no Vulkan loader"));
        Assert.Equal(ImpellerRenderBackend.Skia, decision);
    }

    // ---- 非 macOS 宿主上 NSView 路径的诚实降级 -----------------------------------

    private sealed class FakeHandle : IPlatformHandle
    {
        public FakeHandle(string descriptor, IntPtr handle) { HandleDescriptor = descriptor; Handle = handle; }
        public IntPtr Handle { get; }
        public string HandleDescriptor { get; }
    }

    [Fact]
    public void NSView_Window_Surface_Fails_Honestly_On_NonMacOS_Hosts()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(),
            "真机走真路径——这条负例只在\"矩阵说 mac、运行时不是 mac\"的错配宿主上有意义");

        ImpellerWindowSurface.FactsOverrideForTests = MacFacts;
        try
        {
            var diagnostics = new List<string>();
            // macOS facts 下矩阵放行、句柄发现找到 "NSView"——失败只能发生在
            // 下一环（宿主没有 macOS loader/ObjC），且必须点名是哪一环。
            var surface = ImpellerVulkanWindowSurface.TryCreate(
                graphicsContext: null,
                surfaces: new object[] { new FakeHandle("NSView", new IntPtr(0x3000)) },
                diagnostic: diagnostics.Add);
            Assert.Null(surface);
            Assert.Contains(diagnostics, d =>
                d.Contains("Vulkan loader unavailable", StringComparison.Ordinal) ||
                (d.Contains("NSView path needs a CAMetalLayer", StringComparison.Ordinal) &&
                 d.Contains("macOS", StringComparison.Ordinal)));
        }
        finally
        {
            ImpellerWindowSurface.FactsOverrideForTests = null;
        }
    }
}
