using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Avalonia.Platform;

namespace Avalonia.Impeller;

/// <summary>
/// Windows 呈现前提（P0-2，2026-11-18）：Impeller 的窗口呈现包装的是窗口的
/// ANGLE GL 表面（wrapped FBO），而 Avalonia 12.1 默认的 WinUI 组合窗口只暴露
/// <c>WinUiCompositedWindowSurface</c> / <c>FramebufferManager</c>——那是 Skia 的
/// 私有 D3D 互操作面，**没有** <c>IGlPlatformSurface</c>。于是默认组合模式下
/// Impeller 拿不到可包装的表面，窗口一片空白（审计 P0-2 的"Quickstart 直抄会白屏"）。
///
/// 修法：把 <c>Win32PlatformOptions.CompositionMode</c> 覆盖成
/// <c>LowLatencyDxgiSwapChain → RedirectionSurface</c>（两条都基于 GDI/DXGI 交换链，
/// 会走 <c>IGlPlatformSurface</c> 路径），由库自己在
/// <see cref="ImpellerAppBuilderExtensions.UseImpeller(AppBuilder)"/> 里应用，
/// **用户无需任何手写反射代码**。
///
/// 为什么走反射：<c>Win32PlatformOptions</c> / <c>Win32CompositionMode</c> 在
/// Avalonia 12.x 里搬过命名空间（<c>Avalonia.Win32.*</c> 与 <c>Avalonia.*</c>
/// 两处都在历史版本出现过），且本库刻意**不引用** Avalonia.Win32 包——反射让
/// 编译期零依赖，也让非 Windows 目标（Linux/移动端）照常打包。
///
/// 诚实原则（"诊断不可失败"）：任何一步失败（不是 Windows / 程序集缺失 / 类型
/// 搬家 / 枚举成员缺失 / 反射绑定失败）都**安静降级**为"保持默认组合模式"，
/// 并把原因写进 <see cref="ImpellerBackendDiagnostics"/>——随后窗口呈现若仍失败，
/// 会以 "selected but window failed" 状态如实上报（P0-3），不会假装成功。
///
/// AOT/裁剪策略（跨车道 I4/X-2，2026-11-21；为 csproj 后续开
/// <c>IsAotCompatible</c> 铺路——开标志本身需一次构建验证，属 csproj 所在
/// 车道，不在本文件）：
/// <list type="bullet">
/// <item><b>为何不用 [DynamicDependency]</b>：该属性只能 root 编译期可见类型
/// 的成员，而本文件的**设计前提**就是对 Avalonia.Win32 零编译期依赖（见上）——
/// 反射目标对裁剪器天然不可见，rooting 无从下笔。</item>
/// <item><b>逐点行为（裁剪/AOT 下的既定降级，不是"安全"而是"失败得诚实"）</b>：
/// <c>Assembly.Load(string)</c> 照常（程序集随应用部署）；字符串型
/// <c>GetType</c>/<c>GetProperty</c>/<c>Enum.Parse</c> 对被裁剪目标返回
/// null/异常 → 既有 null 检查与 catch 落进 "skipped: …" 诊断；
/// <c>Activator.CreateInstance(Type)</c> 的无参构造可能被裁剪器移除 →
/// IL2077 已在 <see cref="TryCreateOptions"/> 显式压制并说明理由；
/// <c>MakeGenericMethod</c> 在 NativeAOT 下泛型实例可能未被预编译 →
/// Invoke 抛异常 → catch → applied=false + 诊断（IL2060/IL3050 已在
/// <see cref="ApplyOptions"/> 压制）。降级终点均为"保持默认组合模式"：
/// GL 窗口路径随后如实报 no IGlPlatformSurface（P0-3），Vulkan 呈现路径
/// 完全不经本文件。</item>
/// <item><b>压制的含义</b>：这两处是有意识的取舍记录——不是"已证安全"，
/// 而是"该反射点在裁剪/AOT 下按设计降级、且有诊断为证"。csproj 开
/// <c>IsAotCompatible</c> 后，分析器对本文件之外新增的反射危害会在构建期
/// 说真话；本文件内的危害已被这两条压制收编为文档化决策。</item>
/// </list>
/// </summary>
public static class ImpellerWin32Composition
{
    /// <summary>覆盖后优先尝试的组合模式名（EGL 窗口表面 = DXGI 交换链）。</summary>
    public const string PreferredCompositionMode = "LowLatencyDxgiSwapChain";

    /// <summary>覆盖后兜底的组合模式名（经典 GDI 重定向面）。</summary>
    public const string FallbackCompositionMode = "RedirectionSurface";

    /// <summary>
    /// 测试接缝：替换 <c>Assembly.Load("Avalonia.Win32")</c>。null = 生产路径
    /// （真实加载）。存在理由：headsless 测试宿主里 Avalonia.Win32 可能根本没被
    /// 拷进来，"类型不存在时不抛"这条性质需要能构造出这种环境。
    /// </summary>
    internal static Func<string, Assembly?>? AssemblyLoaderForTests;

    /// <summary>
    /// 给 <paramref name="builder"/> 应用 Windows 组合模式覆盖。**永不抛异常**
    /// （诊断不可失败），返回值恒可继续链式调用；是否真的应用成功看
    /// <paramref name="applied"/> 与诊断日志。
    /// </summary>
    /// <returns>应用覆盖后的 builder（失败时是原 builder）。</returns>
    public static AppBuilder Apply(AppBuilder builder, out bool applied)
    {
        ArgumentNullException.ThrowIfNull(builder);
        applied = false;

        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows：组合模式这个概念不存在，安静跳过（不算失败）。
            ImpellerBackendDiagnostics.Note("win32-composition", "skipped (not Windows)");
            return builder;
        }

        try
        {
            var win32Assembly = LoadWin32Assembly();
            if (win32Assembly is null)
            {
                ImpellerBackendDiagnostics.Note("win32-composition",
                    "skipped: Avalonia.Win32 assembly not loadable (not a desktop Windows app?)");
                return builder;
            }

            if (!TryCreateOptions(win32Assembly, out var options, out var optionType, out var reason))
            {
                ImpellerBackendDiagnostics.Note("win32-composition", $"skipped: {reason}");
                return builder;
            }

            var updated = ApplyOptions(builder, options!, optionType!);
            if (updated is null)
            {
                ImpellerBackendDiagnostics.Note("win32-composition",
                    "failed: AppBuilder.With<T>(T) reflection invoke failed");
                return builder;
            }

            applied = true;
            ImpellerBackendDiagnostics.Note("win32-composition",
                $"applied ({PreferredCompositionMode}→{FallbackCompositionMode}); window GL surface becomes available");
            return updated;
        }
        catch (Exception ex)
        {
            // 诊断不可失败：失败即保持默认组合模式；窗口呈现随后会如实报 no IGlPlatformSurface。
            ImpellerBackendDiagnostics.Note("win32-composition",
                $"failed: {ex.GetType().Name}: {ex.Message}");
            return builder;
        }
    }

    /// <summary>便于调用的重载（成功与否只进诊断日志）。</summary>
    public static AppBuilder Apply(AppBuilder builder) => Apply(builder, out _);

    /// <summary>
    /// 纯函数部分（可单测，无需真正的 Win32 程序集）：从给定程序集里构造一份
    /// 已设置 <c>CompositionMode</c> 的 <c>Win32PlatformOptions</c> 实例。
    /// 返回 false 时 <paramref name="reason"/> 说明缺了什么（类型搬家/枚举缺成员）。
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2077:Activator.CreateInstance(Type) PublicParameterlessConstructor",
        Justification = "Deliberate by-design degradation, not a guarantee: the Win32PlatformOptions parameterless ctor " +
                         "may be trimmed/AOT-unavailable — instance==null (or a thrown exception caught by the caller's " +
                         "reason path) degrades to the 'skipped' diagnostic and stock composition mode, which the GL " +
                         "window path then reports honestly as no IGlPlatformSurface. Rooting via DynamicDependency is " +
                         "impossible here by design: this library has zero compile-time references to Avalonia.Win32.")]
    public static bool TryCreateOptions(
        Assembly? win32Assembly,
        out object? options,
        out Type? optionsType,
        out string reason)
    {
        options = null;
        optionsType = null;

        if (win32Assembly is null)
        {
            reason = "assembly is null";
            return false;
        }

        try
        {
            // 命名空间实测（12.1.1 IL）：这两个类型住在 Avalonia.* 而非
            // Avalonia.Win32.*——按简单名兜底，搬家常备。
            var optType = win32Assembly.GetType("Avalonia.Win32PlatformOptions")
                ?? win32Assembly.GetTypes().FirstOrDefault(t => t is { Name: "Win32PlatformOptions" });
            var modeType = win32Assembly.GetType("Avalonia.Win32CompositionMode")
                ?? win32Assembly.GetTypes().FirstOrDefault(t => t is { Name: "Win32CompositionMode" });

            if (optType is null || modeType is null)
            {
                reason = "Win32PlatformOptions / Win32CompositionMode not found in Avalonia.Win32";
                return false;
            }

            // 优先 LowLatencyDxgiSwapChain（DXGI 交换链 → IGlPlatformSurface），
            // RedirectionSurface 兜底（经典 GDI 重定向，同样有 GL 表面）。
            // 枚举缺失成员时 Parse 抛 → 调用方 catch → 保持默认（诊断不可失败）。
            var names = new[] { PreferredCompositionMode, FallbackCompositionMode };
            var modes = Array.CreateInstance(modeType, names.Length);
            for (var i = 0; i < names.Length; i++)
                modes.SetValue(Enum.Parse(modeType, names[i]), i);

            var instance = Activator.CreateInstance(optType);
            var compositionProperty = optType.GetProperty("CompositionMode");
            if (instance is null || compositionProperty is null || !compositionProperty.CanWrite)
            {
                reason = "Win32PlatformOptions.CompositionMode setter not found";
                return false;
            }

            compositionProperty.SetValue(instance, modes);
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
    /// 把已构造的 options 实例绑到 builder 上：走 <c>AppBuilder.With&lt;T&gt;(T)</c>
    /// 的反射调用。AOT 发布里 dynamic 会被禁（RuntimeBinderException 被 catch
    /// 吞掉就退化成"窗口无 GL 面"），所以显式构造泛型方法调用。
    /// <para>
    /// 2026-11-19 成功判定修正（真机 vkprobe 实证）：AppBuilder.With&lt;T&gt; **原地
    /// 修改并返回 this**——旧代码用 <c>ReferenceEquals(updated, builder)</c> 判
    /// "没找到"，结果对"成功"永远报 false（自库化以来恒谎报 failed，真正生效
    /// 的一直是宿主 App 的同形代码——imp-smoke-report.md §2 的两条矛盾日志即此）。
    /// 现在以 Invoke 不抛异常为成功（With 返回同一实例是正常语义）。
    /// </para></summary>
    [UnconditionalSuppressMessage("Trimming", "IL2060:MethodInfo.MakeGenericMethod",
        Justification = "Deliberate by-design degradation, not a guarantee: under trimming the Win32PlatformOptions-arg " +
                        "generic instantiation of AppBuilder.With<T> may not be rooted — Invoke throws, the catch in " +
                        "Apply turns it into 'failed: reflection invoke failed' diagnostics and stock composition mode.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:MakeGenericMethod RequiresDynamicCode",
        Justification = "Under NativeAOT the With<T> instantiation may not be precompiled — Invoke throws the same way " +
                        "and degrades through the identical catch/diagnostic path. GL windows then report no " +
                        "IGlPlatformSurface honestly (P0-3); the Vulkan presentation path never reaches this file.")]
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

    private static Assembly? LoadWin32Assembly()
    {
        var loader = AssemblyLoaderForTests;
        if (loader is not null)
            return loader("Avalonia.Win32");

        try
        {
            return Assembly.Load("Avalonia.Win32");
        }
        catch (Exception)
        {
            // 非 Win32 目标或未部署 Avalonia.Win32：安静降级。
            return null;
        }
    }
}
