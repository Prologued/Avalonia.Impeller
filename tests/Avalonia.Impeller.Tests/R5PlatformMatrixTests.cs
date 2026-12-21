using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R5 车道（平台矩阵与社区化）——2026-11-18。
//
// 这一组钉的是"平台支持矩阵只有一份答案"：
//   * ImpellerPlatformMatrix 是纯函数（facts 由调用方给），所以 headless CI
//     也能测 macOS / Android / Browser / Wayland 分支（真实 OS 无法翻转）。
//   * 选择器 ProbePlatform 与窗口表面 ImpellerWindowSurface 必须用同一个矩阵，
//     不能各写各的 if-chain（此前就是各写各的，谁改了都没人喊）。
//   * 不支持的平台要抛"点名平台 + 原因"的异常，绝不返回 stub 表面（0×0）。
//
// 进程级静态（FactsOverrideForTests）→ 串行集合。
// ============================================================================

[CollectionDefinition("R5 Serial", DisableParallelization = true)]
public sealed class R5SerialCollectionDefinition { }

[Collection("R5 Serial")]
public sealed class R5PlatformMatrixTests : IDisposable
{
    private static ImpellerPlatformFacts Facts(
        bool win = false, bool linux = false, bool mac = false, bool android = false, bool browser = false,
        string os = "TestOS", string session = "x11") =>
        new(win, linux, mac, android, browser, os, session);

    [Fact]
    public void Windows_IsSupported_WithAngleWrappedFboPath()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(win: true, os: "Microsoft Windows 10.0.26300"));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.Equal(ImpellerWindowSystem.Win32, info.WindowSystem);
        Assert.Empty(info.Reason);
        Assert.True(info.Path.Contains("ANGLE", StringComparison.Ordinal));
        Assert.True(info.Path.Contains("wrapped window FBO", StringComparison.Ordinal));
    }

    [Fact]
    public void LinuxX11_IsSupported_AndSaysX11()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(linux: true, os: "Linux 6.8 x86_64", session: "x11"));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.Equal(ImpellerWindowSystem.X11, info.WindowSystem);
        Assert.Empty(info.Reason);
        Assert.True(info.Path.Contains("EGL", StringComparison.Ordinal));
    }

    [Fact]
    public void LinuxWaylandSession_IsSupported_ViaXWayland_AndSaysNativeWaylandIsNotWired()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(linux: true, os: "Linux 6.8 x86_64", session: "wayland"));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        // 会话是 Wayland，但矩阵记录的是"XWayland 客户端仍走 X11 表面"这一事实。
        Assert.True(info.Title.Contains("Wayland", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("原生 Wayland", StringComparison.Ordinal));
        Assert.True(info.Note.Contains("IGlPlatformSurface", StringComparison.Ordinal));
    }

    [Fact]
    public void MacOS_IsUnsupported_AndNamesTheMetalDrawableGap()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(mac: true, os: "Darwin 24.0.0"));
        Assert.Equal(ImpellerPlatformSupport.Unsupported, info.Support);
        Assert.Equal(ImpellerWindowSystem.Cocoa, info.WindowSystem);
        Assert.Equal("macOS", info.Title);
        Assert.True(info.Reason.Contains("MTLTexture", StringComparison.Ordinal));
        Assert.True(info.Reason.Contains("CAMetalDrawable", StringComparison.Ordinal));
    }

    [Fact]
    public void Android_IsSupported_Via_Gles_And_Carries_The_Device_Verification()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(android: true, os: "Android 14"));
        Assert.Equal(ImpellerPlatformSupport.Supported, info.Support);
        Assert.Equal(ImpellerWindowSystem.Android, info.WindowSystem);
        Assert.Contains("EglGlPlatformSurface", info.Path, StringComparison.Ordinal);
        Assert.Contains("device-verified 2026-12-20", info.Path, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(info.Reason)); // supported => no unsupported reason
        Assert.Equal(
            new[] { ImpellerBackendKind.Gl },
            ImpellerPlatformMatrix.DefaultLadder(Facts(android: true, os: "Android 14")));
    }

    [Fact]
    public void Browser_IsUnsupported()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(browser: true, os: "Browser (WebAssembly)"));
        Assert.Equal(ImpellerPlatformSupport.Unsupported, info.Support);
        Assert.Equal(ImpellerWindowSystem.Browser, info.WindowSystem);
        Assert.True(info.Reason.Contains("WebAssembly", StringComparison.Ordinal));
    }

    [Fact]
    public void UnknownPlatform_IsUnsupported_AndCarriesOsDescription()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(os: "FreeBSD 14.1"));
        Assert.Equal(ImpellerPlatformSupport.Unsupported, info.Support);
        Assert.Equal(ImpellerWindowSystem.Other, info.WindowSystem);
        Assert.True(info.Title.Contains("FreeBSD", StringComparison.Ordinal));
        Assert.True(info.Reason.Contains("Windows / Linux", StringComparison.Ordinal));
    }

    [Fact]
    public void UnsupportedException_CarriesPlatformAndReason_AndIsNotEmpty()
    {
        var info = ImpellerPlatformMatrix.Describe(Facts(mac: true, os: "Darwin"));
        var ex = new ImpellerPlatformUnsupportedException(info);
        Assert.Equal("macOS", ex.Platform);
        Assert.Equal(info.Reason, ex.Reason);
        Assert.True(ex.Message.Contains("macOS", StringComparison.Ordinal));
        Assert.True(ex.Message.Contains(info.Reason, StringComparison.Ordinal));
        Assert.IsAssignableFrom<NotSupportedException>(ex);
    }

    [Fact]
    public void WindowSurface_UsesTheMatrix_ForUnsupportedPlatforms()
    {
        ImpellerWindowSurface.FactsOverrideForTests = () => Facts(mac: true, os: "Darwin 24.0.0");
        try
        {
            var diagnostic = new List<string>();
            var surface = ImpellerWindowSurface.TryCreate(
                graphicsContext: null, surfaces: Array.Empty<object>(), diagnostic.Add);
            Assert.Null(surface);
            Assert.Contains(diagnostic, d => d.Contains("platform not wired", StringComparison.Ordinal));
            // 诊断里必须同时出现平台名与原因——只写"not wired"等于没说。
            Assert.Contains(diagnostic, d => d.Contains("macOS", StringComparison.Ordinal));
            Assert.Contains(diagnostic, d => d.Contains("CAMetalDrawable", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerWindowSurface.FactsOverrideForTests = null;
        }
    }

    [Fact]
    public void WindowSurface_WaylandSession_StillTakesTheGlPath_AndSaysNativeWaylandIsNotWired()
    {
        ImpellerWindowSurface.FactsOverrideForTests =
            () => Facts(linux: true, os: "Linux 6.8", session: "wayland");
        try
        {
            var surface = ImpellerWindowSurface.TryCreate(
                graphicsContext: null, surfaces: Array.Empty<object>());
            Assert.Null(surface);
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog, l =>
                l.StartsWith("surface-gl: no IGlContext", StringComparison.Ordinal) &&
                l.Contains("Linux (Wayland session", StringComparison.Ordinal) &&
                l.Contains("native-Wayland windows are not wired", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerWindowSurface.FactsOverrideForTests = null;
        }
    }

    [Fact]
    public void SelectorProbePlatform_AgreesWithTheMatrix()
    {
        // 同一条答案：选择器的平台门 = 矩阵（改动矩阵必须反映到选择器，反之亦然）。
        var expected = ImpellerPlatformMatrix.IsSupported();
        var actual = ImpellerRenderBackendSelector.ProbePlatform(out var reason);
        Assert.Equal(expected, actual);
        if (expected)
        {
            Assert.Equal("", reason);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(reason), "不支持的平台必须给出非空原因");
        }
    }

    [Fact]
    public void CurrentPlatform_HonoursTheOverrideSeams()
    {
        var oldWin = ImpellerWindowSurface.IsWindowsOverride;
        var oldLinux = ImpellerWindowSurface.IsLinuxOverride;
        ImpellerWindowSurface.IsWindowsOverride = () => true;
        ImpellerWindowSurface.IsLinuxOverride = () => false;
        try
        {
            var info = ImpellerWindowSurface.CurrentPlatform();
            Assert.Equal(ImpellerWindowSystem.Win32, info.WindowSystem);
            Assert.True(info.IsSupported);
        }
        finally
        {
            ImpellerWindowSurface.IsWindowsOverride = oldWin;
            ImpellerWindowSurface.IsLinuxOverride = oldLinux;
        }
    }

    public void Dispose()
    {
        ImpellerWindowSurface.FactsOverrideForTests = null;
    }
}