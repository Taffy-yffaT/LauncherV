using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    /// <summary>
    /// Focus order for the general page. The path overview that used to sit above
    /// the dashboard cards moved to the dedicated game directory page, so the
    /// dashboard card toggles are the only stops left here.
    /// </summary>
    private Control[] GeneralSettingsFocusStops()
    {
        Control[] controls = [.. DashboardCardsSettingsControl.FocusStops()];
        return controls.Where(control => control.IsEnabled).ToArray();
    }

    private static Control? FindGeneralHorizontalStop(Control focused, int direction) => null;

    private static Control? FindSettingsFocusStop(object? focused, IEnumerable<Control> stops)
    {
        var controls = stops as IReadOnlyCollection<Control> ?? stops.ToArray();
        for (var element = focused as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is Control control && controls.Contains(control))
                return control;
        return null;
    }
}
