using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace LauncherVI;

/// <summary>
/// Dashboard shortcut to the saves page. The source launcher surfaces saves from
/// the home screen; this adds the same one-click jump.
/// </summary>
public sealed partial class MainWindow
{
    private void InitializeDashboardShortcuts()
    {
        DashboardSavesButton.Click += DashboardSavesButton_Click;
        ApplyDashboardShortcutLocalization();
    }

    private void DashboardSavesButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        PreferencesPane.Open(DashboardSavesButton, _reduceMotion, _text.Get, "savesSection");
    }

    private void ApplyDashboardShortcutLocalization()
    {
        DashboardSavesButton.Content = _text.Get("dashboardSavesAction");
        ToolTipService.SetToolTip(DashboardSavesButton, _text.Get("dashboardSavesTooltip"));
        AutomationProperties.SetName(DashboardSavesButton, _text.Get("dashboardSavesTooltip"));
    }
}
