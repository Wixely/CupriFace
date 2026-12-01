using Android.Content.PM;
using Android.OS;
using Android.Views;
using CupriFace;
using CupriFace.Android;

namespace CupriFace.Samples.AndroidFrameLab;

/// <summary>Names the app, keeps the screen on for the length of a run, and tells the portable
/// <see cref="FrameLabApp"/> the two things only Android knows: what the panel refreshes at, and
/// what the phone is.</summary>
[Activity(Label = "CupriFace Frame Lab", MainLauncher = true, ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : CupriActivity
{
    protected override CupriApp CreateApp() => new FrameLabApp(PanelHz,
        $"{Build.Manufacturer} {Build.Model}, Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt})");

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // A run is four minutes of nobody touching the screen.
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        LogModes();
    }

    /// <summary>The rate the panel is running at NOW — read again for every run, because a phone
    /// with an adaptive panel can change it underneath us.</summary>
    private float PanelHz()
    {
        try
        {
#pragma warning disable CA1422 // DefaultDisplay: deprecated at 30, and the only way below it
            var display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager?.DefaultDisplay;
#pragma warning restore CA1422
            return display?.RefreshRate is > 1f and var hz ? hz : 60f;
        }
        catch { return 60f; }
    }

    private void LogModes()
    {
        try
        {
#pragma warning disable CA1422
            var display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager?.DefaultDisplay;
#pragma warning restore CA1422
            if (display is null || !OperatingSystem.IsAndroidVersionAtLeast(23)) return;
            var modes = display.GetSupportedModes() ?? [];
            Console.WriteLine($"cupri-lab: panel {display.RefreshRate:F1} Hz now; modes " +
                              string.Join(", ", modes.Select(m => $"{m.PhysicalWidth}x{m.PhysicalHeight}@{m.RefreshRate:F0}")));
        }
        catch (Exception ex) { Console.WriteLine($"cupri-lab: panel modes unavailable — {ex.Message}"); }
    }
}
