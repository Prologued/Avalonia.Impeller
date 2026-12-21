using System;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;
using Avalonia.Impeller;

namespace Impeller.Android.Probe;

[Activity(
    Label = "Impeller Probe",
    Theme = "@style/Theme.AppCompat.NoActionBar",
    MainLauncher = true,
    Exported = true,
    ScreenOrientation = ScreenOrientation.FullSensor,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Density)]
public sealed class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Diagnostic gate toggle usable without a rebuild:
        //   adb shell am start -n <component> --es impeller_gate 0
        var gate = Intent?.GetStringExtra("impeller_gate");
        if (!string.IsNullOrEmpty(gate))
            System.Environment.SetEnvironmentVariable("AVALONIA_IMPELLER_VK_PIPELINE_GATE", gate);

        base.OnCreate(savedInstanceState);
    }
}
