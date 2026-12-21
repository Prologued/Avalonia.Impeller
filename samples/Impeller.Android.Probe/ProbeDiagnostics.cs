using System;
using Avalonia.Impeller;

namespace Impeller.Android.Probe;

internal static class ProbeDiagnostics
{
    public static void Schedule()
    {
        var handler = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
        handler.PostDelayed(() => Dump("t+2s"), 2000);
        handler.PostDelayed(() => Dump("t+8s"), 8000);
    }

    public static void Dump(string tag)
    {
        try
        {
            global::Android.Util.Log.Info("ImpellerProbe",
                $"{tag}: {ImpellerBackendDiagnostics.Describe()} " +
                $"presentation={ImpellerBackendDiagnostics.SelectedPresentationKind}");
            foreach (var line in ImpellerBackendDiagnostics.ProbeLog)
                global::Android.Util.Log.Info("ImpellerProbe", line);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("ImpellerProbe",
                $"diagnostics dump failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
