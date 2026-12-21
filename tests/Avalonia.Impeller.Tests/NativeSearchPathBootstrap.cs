using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// 测试程序集启动引导：在任何 P/Invoke 之前把测试输出的
/// <c>runtimes/&lt;rid&gt;/native</c> 目录前置进 <c>PATH</c>。
///
/// <para><b>为什么需要</b>（2026-12-20 本地干跑实证）：NImpeller 的 ANGLE
/// （<c>av_libglesv2.dll</c>）随 NImpeller.Native 落在 <c>runtimes/win-x64/native/</c>
/// 子目录里，而 <c>NativeLibrary.TryLoad("av_libglesv2.dll")</c> 只搜应用目录
/// 与 PATH，不搜 deps.json 的 RID 子目录。结果：GL 测试回落到系统的
/// <c>libEGL.dll</c>/<c>opengl32.dll</c>，Impeller 建 GLES 上下文时
/// <c>Could not resolve glGetError</c> → "Could not create valid OpenGL ES
/// proc. table"，离屏回读要么返回全零像素、要么在 <c>glReadPixels</c> 上无
/// CPU 挂死（blame-hang 抓到 <c>R5OffscreenReadbackTests.Readback_ReturnsTheDrawnColor</c>
/// 与 <c>FixTests.RtbHeadless_DrawBitmap_ReadsBackRealPixels</c>）。
/// 把该目录前置后同一批 12 条 GPU 用例 12/12 通过、零挂死。</para>
///
/// <para><b>为什么是模块初始化器</b>：它必须早于任何测试类触碰 EGL；xUnit
/// 的 fixture/集合钩子都太晚。<c>[ModuleInitializer]</c> 在程序集装入时同步
/// 执行一次，先于 testhost 发现任何测试。</para>
///
/// <para><b>作用域</b>：只改本 testhost 进程的 <c>PATH</c>（进程级环境变量，
/// 已按 <see cref="ImpellerParallelAdmissionGuardTests"/> 的白名单登记理由）；
/// 不设置 <c>LD_LIBRARY_PATH</c>/<c>DYLD_LIBRARY_PATH</c>（Linux 用系统 EGL，
/// macOS 走 MoltenVK 装载器候选，均不需要改搜索链）。目录缺失时安静跳过
/// ——纯 CPU 测试不受影响。</para>
/// </summary>
internal static class NativeSearchPathBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        var rid = RuntimeInformation.RuntimeIdentifier;
        var nativeDir = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native");
        if (!Directory.Exists(nativeDir))
            return;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (path.Contains(nativeDir, StringComparison.OrdinalIgnoreCase))
            return;
        Environment.SetEnvironmentVariable(
            "PATH", nativeDir + Path.PathSeparator + path);
    }
}
