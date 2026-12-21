using System.Reflection;
using Avalonia;

namespace Avalonia.Impeller;

/// <summary>
/// Linux/X11 呈现前提（2026-11-18 WSL2 真机验证）：Avalonia.X11 只有在
/// <c>X11PlatformOptions.RenderingMode</c> 含 GL 模式时才初始化它自己的
/// <c>EglPlatformGraphics</c>（连接 X11 display）并绑 <c>IPlatformGraphics</c>。
/// Impeller 替换了 rendering subsystem，默认的 software-only 模式让每个窗口
/// <c>graphicsApiContext=null</c> → "no IGlPlatformSurface" → 黑窗（实测：
/// EGL 深探全过、窗口仍无法呈现）。
///
/// 修法：把 <c>X11PlatformOptions.RenderingMode</c> 覆盖成
/// <c>Egl → Glx</c>（Impeller 的 GLES reactor 吃 EGL；Glx 兜底），由库在
/// <see cref="ImpellerAppBuilderExtensions.UseImpeller(Avalonia.AppBuilder)"/>
/// 的**构建期**应用——X11Platform.Initialize 在 windowing init 执行时读取
/// options，所以必须赶在那之前（rendering initializer 里改就晚了）。
/// **用户无需任何手写反射代码**。
///
/// 为什么走反射：本库刻意不引用 Avalonia.X11 包（编译期零依赖，非 Linux
/// 目标照常打包）。为什么不能用自建 <c>EglPlatformGraphics</c>：它连的是
/// EGL 默认 display 而非 X11 display，永远建不出窗口表面——第一版修复
/// 在真机上试过这条路，<c>graphicsApiContext</c> 仍为 null。
///
/// 诚实原则（"诊断不可失败"）：任何失败（不是 Linux / 程序集缺失 / 类型
/// 搬家 / With 不可用）安静降级为"保持默认渲染模式"，原因进
/// <see cref="ImpellerBackendDiagnostics"/>；窗口呈现随后若仍失败，以
/// "selected but window failed" 如实上报，不会假装成功。
/// </summary>
public static class ImpellerX11GlRendering
{
    /// <summary>覆盖后优先的渲染模式（EGL：Impeller 的 GLES reactor 直吃）。</summary>
    public const string PreferredRenderingMode = "Egl";

    /// <summary>覆盖后兜底的渲染模式（GLX，驱动拒绝 EGL 时）。</summary>
    public const string FallbackRenderingMode = "Glx";

    /// <summary>测试接缝：替换 <c>Assembly.Load("Avalonia.X11")</c>。null =
    /// 生产路径（真实加载）。headless 测试宿主里 Avalonia.X11 可能没被拷进来，
    /// "类型不存在时不抛"这条性质需要能构造出这种环境。</summary>
    internal static Func<string, Assembly?>? AssemblyLoaderForTests;

    /// <summary>
    /// 给 <paramref name="builder"/> 应用 X11 渲染模式覆盖。**永不抛异常**
    /// （诊断不可失败），返回值恒可继续链式调用；是否真的应用看
    /// <paramref name="applied"/> 与诊断日志。
    /// </summary>
    /// <returns>应用覆盖后的 builder（失败时是原 builder）。</returns>
    public static AppBuilder Apply(AppBuilder builder, out bool applied)
    {
        ArgumentNullException.ThrowIfNull(builder);
        applied = false;

        if (!OperatingSystem.IsLinux())
        {
            // 非 Linux：这个概念不存在，安静跳过（不算失败）。
            ImpellerBackendDiagnostics.Note("x11-gl", "skipped (not Linux)");
            return builder;
        }

        try
        {
            var x11Assembly = LoadX11Assembly();
            if (x11Assembly is null)
            {
                ImpellerBackendDiagnostics.Note("x11-gl",
                    "skipped: Avalonia.X11 assembly not loadable (not a desktop Linux app?)");
                return builder;
            }

            if (!TryCreateOptions(x11Assembly, out var options, out var optionType, out var reason))
            {
                ImpellerBackendDiagnostics.Note("x11-gl", $"skipped: {reason}");
                return builder;
            }

            var updated = ApplyOptions(builder, options!, optionType!);
            if (updated is null)
            {
                ImpellerBackendDiagnostics.Note("x11-gl",
                    "failed: AppBuilder.With<T>(T) reflection invoke failed");
                return builder;
            }

            applied = true;
            ImpellerBackendDiagnostics.Note("x11-gl",
                $"applied ({PreferredRenderingMode}→{FallbackRenderingMode}); X11 binds its own display-connected EglPlatformGraphics");
            return updated;
        }
        catch (Exception ex)
        {
            // 诊断不可失败：失败即保持默认渲染模式；窗口呈现随后会如实报 no IGlContext。
            ImpellerBackendDiagnostics.Note("x11-gl",
                $"failed: {ex.GetType().Name}: {ex.Message}");
            return builder;
        }
    }

    /// <summary>便于调用的重载（成功与否只进诊断日志）。</summary>
    public static AppBuilder Apply(AppBuilder builder) => Apply(builder, out _);

    /// <summary>
    /// 纯函数部分（可单测，无需真正的 X11 程序集）：从给定程序集里构造一份
    /// 已设置 <c>RenderingMode</c> 的 <c>X11PlatformOptions</c> 实例。
    /// 返回 false 时 <paramref name="reason"/> 说明缺了什么。
    /// </summary>
    public static bool TryCreateOptions(
        Assembly? x11Assembly,
        out object? options,
        out Type? optionsType,
        out string reason)
    {
        options = null;
        optionsType = null;

        if (x11Assembly is null)
        {
            reason = "assembly is null";
            return false;
        }

        try
        {
            // 命名空间实测（12.1.1 IL）：X11PlatformOptions 与 X11RenderingMode
            // 都住在 Avalonia.* 根命名空间（不是 Avalonia.X11.*）——按简单名兜底。
            var optType = x11Assembly.GetType("Avalonia.X11PlatformOptions")
                ?? x11Assembly.GetTypes().FirstOrDefault(t => t is { Name: "X11PlatformOptions" });
            var modeType = x11Assembly.GetType("Avalonia.X11RenderingMode")
                ?? x11Assembly.GetTypes().FirstOrDefault(t => t is { Name: "X11RenderingMode" });

            if (optType is null || modeType is null)
            {
                reason = "X11PlatformOptions / X11RenderingMode not found in Avalonia.X11";
                return false;
            }

            var names = new[] { PreferredRenderingMode, FallbackRenderingMode };
            var modes = Array.CreateInstance(modeType, names.Length);
            for (var i = 0; i < names.Length; i++)
                modes.SetValue(Enum.Parse(modeType, names[i]), i);

            var instance = Activator.CreateInstance(optType);
            var renderingProperty = optType.GetProperty("RenderingMode");
            if (instance is null || renderingProperty is null || !renderingProperty.CanWrite)
            {
                reason = "X11PlatformOptions.RenderingMode setter not found";
                return false;
            }

            renderingProperty.SetValue(instance, modes);
            options = instance;
            optionsType = optType;
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 把已构造的 options 绑到 builder 上：走 <c>AppBuilder.With&lt;T&gt;(T)</c>
    /// 的反射调用（AOT 下 dynamic 被禁，显式构造泛型方法——与 Win32 类同形）。
    /// 2026-11-19 成功判定修正同 ImpellerWin32Composition：With&lt;T&gt; 原地修改并
    /// 返回 this，以 Invoke 不抛异常为成功（旧 ReferenceEquals 判定恒谎报失败）。
    /// </summary>
    private static AppBuilder? ApplyOptions(AppBuilder builder, object options, Type optionsType)
    {
        var withMethod = typeof(AppBuilder)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "With"
                                 && m.IsGenericMethodDefinition
                                 && m.ReturnType == typeof(AppBuilder)
                                 && m.GetParameters() is { Length: 1 } parameters
                                 && !(parameters[0].ParameterType.IsGenericType
                                      && parameters[0].ParameterType.GetGenericTypeDefinition() == typeof(Func<>)));
        if (withMethod is null)
            return null;

        var bound = withMethod.MakeGenericMethod(optionsType);
        return bound.Invoke(withMethod.IsStatic ? null : builder, withMethod.IsStatic
            ? new[] { builder, options }
            : new[] { options }) as AppBuilder;
    }

    private static Assembly? LoadX11Assembly()
    {
        var loader = AssemblyLoaderForTests;
        if (loader is not null)
            return loader("Avalonia.X11");

        try
        {
            return Assembly.Load("Avalonia.X11");
        }
        catch (Exception)
        {
            // 非 Linux 桌面目标或未部署 Avalonia.X11：安静降级。
            return null;
        }
    }
}
