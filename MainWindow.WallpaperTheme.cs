using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;

namespace LauncherVI;

/// <summary>
/// Theme colour that follows the wallpaper. The source launcher downsamples the
/// wallpaper to 64×64, buckets colours at 4 bits per channel, drops pixels that
/// are too bright, too dark, or too grey, then takes the most common bucket as the
/// accent and derives a WCAG-checked palette from it. LauncherThemeExtractor
/// implements exactly that; this partial feeds its result into the live palette.
/// </summary>
public sealed partial class MainWindow
{
    private string? _wallpaperThemeAccent;
    private string _wallpaperThemeKey = string.Empty;
    private bool _wallpaperThemeDark;
    private CancellationTokenSource? _wallpaperThemeAction;

    private void InitializeWallpaperTheme()
    {
        // Cache hits resolve instantly; the first analysis of a new wallpaper runs
        // in the background so the UI never waits on pixel work.
        _ = RefreshWallpaperThemeAsync();
    }

    private void DisposeWallpaperTheme()
    {
        _wallpaperThemeAction?.Cancel();
        _wallpaperThemeAction?.Dispose();
        _wallpaperThemeAction = null;
    }

    /// <summary>
    /// The dominant wallpaper colour drives the accent by default. The source
    /// launcher recomputed its theme on every wallpaper change, so the pink default
    /// only survives when the user opts out in Personalization.
    /// </summary>
    private bool WallpaperThemeEnabled =>
        LauncherRuntime.Settings.Ui.ThemeMode != "custom" && WallpaperActive;

    /// <summary>Recompute the wallpaper accent and repaint if it changed.</summary>
    private async Task RefreshWallpaperThemeAsync(bool force = false)
    {
        if (!WallpaperThemeEnabled)
        {
            if (_wallpaperThemeAccent is not null)
            {
                _wallpaperThemeAccent = null;
                _wallpaperThemeKey = string.Empty;
                _wallpaperThemeDark = false;
                ApplyAppearance();
            }
            return;
        }

        var wallpaper = LauncherRuntime.Settings.Wallpaper;
        string file = ResolveWallpaperPath(wallpaper);
        if (file.Length == 0)
            return;

        try
        {
            var theme = await LauncherThemeExtractor.GetAsync(file, force).ConfigureAwait(true);
            if (_closed || theme is null)
                return;

            if (string.Equals(theme.Key, _wallpaperThemeKey, StringComparison.Ordinal) &&
                string.Equals(theme.Primary, _wallpaperThemeAccent, StringComparison.OrdinalIgnoreCase))
                return;

            _wallpaperThemeKey = theme.Key;
            _wallpaperThemeAccent = theme.Primary;
            _wallpaperThemeDark = theme.Dark;
            ApplyAppearance();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or InvalidOperationException or NotSupportedException
                                          or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("theme", $"壁纸取色失败：{error.Message}");
        }
    }

    /// <summary>The accent the palette should use, or null when the wallpaper does not drive it.</summary>
    private string? WallpaperThemeAccentOrNull() => WallpaperThemeEnabled ? _wallpaperThemeAccent : null;

    /// <summary>
    /// A dark wallpaper or a heavy dim should switch the shell to its dark palette,
    /// matching the source launcher's <c>wallpaper-dark</c> class: the image's own
    /// luminance decides, and dim past 55 forces it regardless.
    /// </summary>
    private bool WallpaperWantsDarkShell()
    {
        if (!WallpaperThemeEnabled)
            return false;
        if (Math.Clamp(LauncherRuntime.Settings.Wallpaper.Dim, 0, 90) >= 55)
            return true;
        return _wallpaperThemeAccent is not null && _wallpaperThemeDark;
    }
}
