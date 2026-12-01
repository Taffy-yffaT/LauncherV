using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;

namespace LauncherVI;

/// <summary>
/// Personalization → "follow the wallpaper". Enabled by default: the launcher derives
/// the accent from the active wallpaper's dominant colour instead of the fixed pink
/// preset. Turning it off pins the neutral/custom accent.
/// </summary>
public sealed partial class SettingsPane
{
    internal event Action<bool>? WallpaperThemeChanged;

    private bool _wallpaperThemeReady;

    private void ApplyWallpaperThemeLocalization()
    {
        WallpaperThemeLabel.Text = _text("wallpaperThemeTitle");
        WallpaperThemeDescription.Text = _text("wallpaperThemeDescription");
        AutomationProperties.SetName(WallpaperThemeToggle, _text("wallpaperThemeTitle"));
    }

    private static bool WallpaperThemeOn => LauncherRuntime.Settings.Ui.ThemeMode != "custom";

    private void SyncWallpaperThemeToggle()
    {
        _wallpaperThemeReady = false;
        WallpaperThemeToggle.IsOn = WallpaperThemeOn;
        _wallpaperThemeReady = true;
    }

    private void WallpaperThemeToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_wallpaperThemeReady)
            return;
        LauncherRuntime.Settings.Ui.ThemeMode = WallpaperThemeToggle.IsOn ? "wallpaper" : "custom";
        LauncherRuntime.Save();
        WallpaperThemeChanged?.Invoke(WallpaperThemeToggle.IsOn);
    }
}
