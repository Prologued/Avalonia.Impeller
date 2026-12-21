using System;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Impeller;

namespace Impeller.Android.Probe;

[global::Android.App.Application(Label = "Impeller Probe")]
public sealed class ProbeApplication : AvaloniaAndroidApplication<ProbeApp>
{
    public ProbeApplication(nint handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();
        ProbeDiagnostics.Dump("after-oncreate");
        ProbeDiagnostics.Schedule();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        ImpellerBackendDiagnostics.RegisterIntegration(new ImpellerRenderIntegration
        {
            Name = "Impeller.Android.Probe",
            RenderInterfaceFactory = static () =>
            {
                var ri = new ImpellerRenderInterface();
                ri.TextHooks = ImpellerTextServices.CreateDefaultTextHooks();
                ri.BitmapHooks = Avalonia.Impeller.Media.ImpellerBitmapWiring.CreateDefaultHooks(ri.Context);
                return ri;
            },
        });

        // 探针固定请求 Impeller + Vulkan（真机验证目标；GLES 对照可删这一行）。
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasEnvironmentVariable, "impeller");
        // 诊断轮：恢复 Vulkan 请求。
        Environment.SetEnvironmentVariable(ImpellerRenderBackendSelector.AliasVulkanOptInVariable, "1");
        Environment.SetEnvironmentVariable("DASHSTUDIO_PERF_STATS", "1");
        // 诊断轮：串行化 Vulkan 管线创建；trace 默认关，可用 intent extra 打开。
        Environment.SetEnvironmentVariable("AVALONIA_IMPELLER_VK_PIPELINE_GATE", "1");
        Environment.SetEnvironmentVariable("AVALONIA_IMPELLER_VK_STATE_TRACE", "1");
        Environment.SetEnvironmentVariable("AVALONIA_IMPELLER_VK_STATE_HOOKS", "1");

        var decision = new ImpellerRenderBackendSelector().Decide();
        return base.CustomizeAppBuilder(builder).UseSkiaOrImpeller(decision);
    }
}
