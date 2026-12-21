using System;
using Xunit;

namespace Avalonia.Impeller.Tests;

/// <summary>
///     typography 族测试的**宿主条件门**（2026-11-19）。
///
///     <para><b>为什么需要</b>：Linux headless（WSL2 无 X、无 fontconfig 服务）里
///     只要是第一个真正进入 NImpeller 原生文本栈的用例，进程就会**挂死**
///     （xUnit 直跑 rc=124）——不是断言失败、不是异常，是原生侧在"内置字体路径 +
///     字体目录不可用"的组合上阻塞。BACKLOG 末节（Vulkan 批次"测试宿主已知问题
///     （Linux）"）记录了这次实测，并把"typography 族加 Linux 条件跳过"列为下批
///     动作。挂死不产生任何失败行，所以在 Linux headless 上整条文本矩阵**看起来
///     什么都没跑过**，而 CI 只会看到一个超时。</para>
///
///     <para><b>跳过条件</b>：Linux 且未显式设 <c>IMPELLER_ALLOW_TYPO_ON_LINUX=1</c>。
///     有 fontconfig 的 Linux（真机桌面/带字体的容器）设这个环境变量即可让全部
///     用例照常跑——跳过按"环境能力"而不是"操作系统"一刀切，正是为了不把真机
///     Linux 的文本回归永久蒙住。</para>
///
///     <para><b>只保护会进原生的用例</b>：纯托管面（sfnt 表读取、家族索引、
///     cmap 覆盖扫描、<see cref="Text.ImpellerPlatformTypeface"/> 构造）在 Linux
///     headless 上照常跑——把它们一并跳过就等于用一次环境问题换一片永久盲区。
///     判据是"这一步会不会走到 <c>ImpellerTypographyContextCache</c>"：
///     整形（ShapeText）、段落构建（ParagraphBuilderNew）、字体注册
///     （TryRegisterFont）、上下文获取（Context）四条。</para>
/// </summary>
internal static class TypographyGuard
{
    private const string LinuxHeadlessReason =
        "Linux headless: NImpeller 内置字体路径原生侧挂起（BACKLOG 2026-11-19）；" +
        "设置 IMPELLER_ALLOW_TYPO_ON_LINUX=1 在有 fontconfig 的环境可跑";

    /// <summary>用例进入原生文本栈之前调用。不满足条件时抛 xUnit 的 skip
    /// （<see cref="Assert.SkipUnless"/> → <c>SkipException</c>），测试报告里
    /// 显示为 Skipped 而不是 Passed/Rc=124。</summary>
    internal static void RequireNativeTypography() =>
        Assert.SkipUnless(
            !OperatingSystem.IsLinux()
            || Environment.GetEnvironmentVariable("IMPELLER_ALLOW_TYPO_ON_LINUX") == "1",
            LinuxHeadlessReason);
}
