using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    /// <summary>
    /// Focus order for the general page. The path overview that used to sit above
    /// the dashboard cards moved to the dedicated game directory page, so the general
    /// page starts with the dashboard card toggles, then the appearance cards that were
    /// moved here from personalization (left quick-access rail, window ratio), and
    /// finally the port-update cards that were moved here from the updates page.
    /// 顺序必须与 SettingsPane.xaml 中 GeneralSettingsContent 的视觉顺序一致。
    /// </summary>
    private Control[] GeneralSettingsFocusStops()
    {
        Control[] controls = [.. DashboardCardsSettingsControl.FocusStops(), SettingsRailToggle, .. SettingsRailPageCheckBoxes(), WindowRatioComboBox,
            PortAutoCheckToggle, PortAutoApplyToggle, PortIntervalComboBox, PortCheckNowButton, PortUpdateAllButton];
        // 端口更新按钮可能是折叠的（如「全部更新」），折叠控件不能作为焦点站。
        return controls.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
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
