using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // The rail is grouped so twelve icons do not read as one undifferentiated
    // column. Group names match the source launcher's sidebar headings.
    // The order must stay identical to LauncherAppearanceSettings.SettingsRailPageOrder:
    // that list drives the category menu, the rail page check boxes and the keyboard order.
    private static readonly (string Id, string Glyph, string Group)[] SettingsRailPages =
    [
        ("general", "\uE713", ""),
        ("account", "\uE77B", ""),
        ("connection", "\uE839", ""),
        ("gameDirectory", "\uE8B7", "settingsGroupGame"),
        ("launchParams", "\uE9D9", "settingsGroupGame"),
        ("savesSection", "\uE74E", "settingsGroupGame"),
        ("precompile", "\uE945", "settingsGroupGame"),
        ("personalization", "\uE790", "settingsGroupLook"),
        ("about", "\uE946", "settingsGroupLook")
    ];

    private Storyboard? _settingsRailStoryboard;
    private bool _settingsRailShown;
    private bool _cloudArchiveRefreshStarted;

    /// <summary>
    /// The cloud archive and the remote adapter manifest are fixed read-only sources:
    /// their settings page is gone, so the archive is fetched once per launch instead of
    /// on a user-facing refresh policy. The rail pass is the earliest settings-owned call
    /// on the startup path, so the one-shot hangs off it; if the startup path ever gains
    /// an explicit step for this, delete <see cref="StartCloudArchiveRefresh"/> from here.
    /// </summary>
    private void StartCloudArchiveRefresh()
    {
        if (_cloudArchiveRefreshStarted)
            return;

        _cloudArchiveRefreshStarted = true;
        _ = RefreshCloudArchiveAsync();
    }

    private async Task RefreshCloudArchiveAsync()
    {
        try
        {
            // Never throws for a network fault: an offline launch keeps the cached or
            // bundled snapshot, so a failure here must not surface as a startup error.
            var result = await LauncherRuntime.Catalog.RefreshAsync(force: true, _lifetime.Token).ConfigureAwait(true);
            // Show the fetched archive this session instead of on the next launch, but never
            // rebuild the picker under the pointer while the user is choosing a repository.
            if (result.Ok && !result.Cached && !_closed && !RepositoryPicker.IsOpen)
                RefreshRepositoryList();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LauncherLog.Write("catalog", $"启动时刷新云档案失败：{error.Message}");
        }
    }

    private void ApplySettingsRail(bool reconcileDismissFocus = true)
    {
        bool enabled = _appearance.EnableSettingsRail;
        SettingsRailAcrylic.TintColor = _palette.Surface;
        SettingsRailAcrylic.FallbackColor = _palette.Surface;
        SettingsRail.Background = _highContrast || _appearance.Material == AppearanceMaterial.Solid
            ? new SolidColorBrush(_palette.Surface) : SettingsRailAcrylic;
        SettingsRailBorder.BorderBrush = (Brush)(_highContrast ? Root.Resources["LineBrush"] : PreferencesPane.Resources["LineBrush"]);
        var railForeground = (Brush)(_highContrast ? Root.Resources["TextBrush"] : PreferencesPane.Resources["CategoryTextBrush"]);
        SettingsRailButton.Foreground = railForeground;
        SettingsRailButton.FocusVisualPrimaryBrush = (Brush)(_highContrast ? Root.Resources["FocusBrush"] : PreferencesPane.Resources["AccentStrongBrush"]);
        SettingsRailButton.FocusVisualSecondaryBrush = (Brush)(_highContrast ? Root.Resources["FocusHaloBrush"] : PreferencesPane.Resources["AccentSoftBrush"]);
        SettingsButton.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        ControlPanel.ColumnDefinitions[0].Width = new GridLength(enabled ? 0 : 60);
        SettingsRailButton.Resources["ButtonBackgroundPointerOver"] = _highContrast ? Root.Resources["BadgeBrush"] : PreferencesPane.Resources["AccentSoftBrush"];
        SettingsRailButton.Resources["ButtonBackgroundPressed"] = SettingsRailButton.Resources["ButtonBackgroundPointerOver"];
        SettingsRailButton.Resources["ButtonForegroundPointerOver"] = _highContrast ? Root.Resources["BadgeLabelBrush"] : PreferencesPane.Resources["OnAccentSoftBrush"];
        SettingsRailButton.Resources["ButtonForegroundPressed"] = SettingsRailButton.Resources["ButtonForegroundPointerOver"];
        if (ContentViewport.ActualWidth > 0)
            UpdateLayoutWidth(ScaledContent.Width);
        SettingsRailItems.Children.Clear();

        if (enabled)
        {
            var pinned = _appearance.PinnedSettingsPages.ToHashSet(StringComparer.Ordinal);
            string lastGroup = string.Empty;
            foreach (var page in SettingsRailPages)
            {
                if (!pinned.Contains(page.Id))
                    continue;

                // A hairline separates groups; the first visible item never gets one.
                if (page.Group.Length > 0 && lastGroup.Length > 0 && page.Group != lastGroup)
                {
                    SettingsRailItems.Children.Add(new Border
                    {
                        Width = 26,
                        Height = 1,
                        Margin = new Thickness(0, 5, 0, 5),
                        Background = (Brush)PreferencesPane.Resources["LineBrush"],
                        HorizontalAlignment = HorizontalAlignment.Center,
                        IsHitTestVisible = false,
                    });
                }
                if (page.Group.Length > 0)
                    lastGroup = page.Group;

                string label = _text.Get(page.Id);
                var button = new Button
                {
                    Width = 48,
                    Height = 48,
                    Padding = new Thickness(0),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Foreground = railForeground,
                    CornerRadius = new CornerRadius(14),
                    Tag = page.Id,
                    Content = new FontIcon
                    {
                        Glyph = page.Glyph,
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 19
                    },
                    FocusVisualPrimaryBrush = SettingsRailButton.FocusVisualPrimaryBrush,
                    FocusVisualSecondaryBrush = SettingsRailButton.FocusVisualSecondaryBrush
                };
                object railHoverBrush = _highContrast ? Root.Resources["BadgeBrush"] : PreferencesPane.Resources["AccentSoftBrush"];
                button.Resources["ButtonBackgroundPointerOver"] = railHoverBrush;
                button.Resources["ButtonBackgroundPressed"] = railHoverBrush;
                button.Resources["ButtonForegroundPointerOver"] = _highContrast ? Root.Resources["BadgeLabelBrush"] : PreferencesPane.Resources["OnAccentSoftBrush"];
                button.Resources["ButtonForegroundPressed"] = button.Resources["ButtonForegroundPointerOver"];
                button.Click += SettingsRailPage_Click;
                AutomationProperties.SetName(button, label);
                AutomationProperties.SetAutomationId(button, $"SettingsRail_{page.Id}");
                ToolTipService.SetToolTip(button, label);
                SettingsRailItems.Children.Add(button);
            }
        }

        if (reconcileDismissFocus && PreferencesPane.IsOpen)
            PreferencesPane.SetDismissFocus(enabled ? SettingsRailButton : SettingsButton);

        bool show = enabled && !PreferencesPane.IsOpen && !_launchLoadingScreenOpen && !_themePlaybackHidesCaption;
        SetSettingsRailVisible(show, animate: !PreferencesPane.IsOpen);
        UpdateFocusTargets();
        // Fixed cloud sources refresh once per launch (see StartCloudArchiveRefresh).
        StartCloudArchiveRefresh();
    }

    private void SettingsRailButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;

        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        PreferencesPane.Open(SettingsRailButton, _reduceMotion, _text.Get);
    }

    private void SettingsRailPage_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string category || PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;

        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        PreferencesPane.Open(button, _reduceMotion, _text.Get, category);
    }

    private void SetSettingsRailVisible(bool visible, bool animate)
    {
        _settingsRailStoryboard?.Stop();
        _settingsRailStoryboard = null;
        if (!visible && SettingsRail.Visibility == Visibility.Collapsed)
        {
            _settingsRailShown = false;
            return;
        }
        if (visible && _settingsRailShown && SettingsRail.Visibility == Visibility.Visible)
            return;

        if (!animate || _reduceMotion || !SettingsRail.IsLoaded)
        {
            _settingsRailShown = visible;
            SettingsRail.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            SettingsRail.IsHitTestVisible = visible;
            SettingsRail.Opacity = visible ? 1 : 0;
            SettingsRailTranslation.X = visible ? 0 : -14;
            return;
        }

        if (visible)
        {
            SettingsRail.Visibility = Visibility.Visible;
            SettingsRail.IsHitTestVisible = true;
        }

        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation
        {
            From = SettingsRail.Opacity,
            To = visible ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(visible ? 240 : 150),
            EasingFunction = new CubicEase { EasingMode = visible ? EasingMode.EaseOut : EasingMode.EaseIn },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(opacity, SettingsRail);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);

        var slide = new DoubleAnimation
        {
            From = SettingsRailTranslation.X,
            To = visible ? 0 : -14,
            Duration = TimeSpan.FromMilliseconds(visible ? 280 : 170),
            EasingFunction = new CubicEase { EasingMode = visible ? EasingMode.EaseOut : EasingMode.EaseIn },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(slide, SettingsRailTranslation);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_settingsRailStoryboard, storyboard))
                return;
            _settingsRailStoryboard = null;
            _settingsRailShown = visible;
            SettingsRail.Opacity = visible ? 1 : 0;
            SettingsRailTranslation.X = visible ? 0 : -14;
            if (!visible)
            {
                SettingsRail.IsHitTestVisible = false;
                SettingsRail.Visibility = Visibility.Collapsed;
            }
        };
        _settingsRailStoryboard = storyboard;
        storyboard.Begin();
    }
}
