using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;

namespace LauncherVI;

/// <summary>
/// Series S auto-retry toggle. Kept separate from the Series S switch itself:
/// that one forces the profile on every launch, this one only relaunches after
/// the port has already crashed on startup.
/// </summary>
public sealed partial class LaunchParamsPane
{
    private void ApplySeriesSRetryLocalization()
    {
        SeriesSRetryHint.Text = _loc("seriesSRetryHint");
        AutomationProperties.SetName(SeriesSRetryToggle, _loc("seriesSRetryHint"));
    }

    private void SyncSeriesSRetry()
    {
        _loading = true;
        SeriesSRetryToggle.IsOn = LauncherRuntime.Settings.Launch.AutoRetrySeriesS;
        _loading = false;
    }

    private void SeriesSRetry_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Launch.AutoRetrySeriesS = SeriesSRetryToggle.IsOn;
        LauncherRuntime.Save();
    }
}
