using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private string _wallpaperPath = string.Empty;
    private int _wallpaperBlur = -1;
    private int _wallpaperDim;
    private bool _wallpaperDarkWallpaper;
    private Windows.UI.Color _wallpaperWashColor = Windows.UI.Color.FromArgb(255, 255, 247, 250);

    /// <summary>
    /// Paint the launcher backdrop from the wallpaper settings.
    /// A custom image decodes straight into <see cref="BackdropImage"/>. A Wallpaper
    /// Engine scene cannot be composited here, so its preview image is used instead
    /// and the "play in Wallpaper Engine" button on the settings page drives the
    /// desktop.
    /// </summary>
    private async Task ApplyWallpaperAsync()
    {
        var wallpaper = LauncherRuntime.Settings.Wallpaper;
        if (!wallpaper.Enabled)
        {
            ClearWallpaper();
            return;
        }

        string path = ResolveWallpaperPath(wallpaper);
        if (path.Length == 0)
        {
            ClearWallpaper();
            return;
        }
        int blur = Math.Clamp(wallpaper.Blur, 0, 24);
        if (string.Equals(path, _wallpaperPath, StringComparison.OrdinalIgnoreCase) &&
            blur == _wallpaperBlur && BackdropImage.Source is not null)
        {
            ApplyWallpaperEffects(wallpaper);
            return;
        }

        var bitmap = await LauncherWallpaperImage.LoadAsync(path, blur);
        if (_closed)
            return;
        if (bitmap is null)
        {
            ClearWallpaper();
            return;
        }

        _wallpaperPath = path;
        _wallpaperBlur = blur;
        BackdropImage.Source = bitmap;
        ApplyWallpaperEffects(wallpaper);
        ApplyStageAppearance();
        // A new wallpaper means a new dominant colour; force past the cache key so
        // the accent follows even when the file was replaced in place.
        _ = RefreshWallpaperThemeAsync(force: true);
        if (!_reduceMotion)
            AnimateEntrance(BackdropLayer, TimeSpan.Zero);
    }

    private static string ResolveWallpaperPath(WallpaperSettings wallpaper)
    {
        if (wallpaper.Source == "custom")
            return LauncherWallpaper.Resolve(wallpaper.File);
        if (wallpaper.Source != "engine")
            return string.Empty;

        string main = LauncherWallpaper.Resolve(wallpaper.File);
        if (main.Length > 0)
            return main;

        // Fall back to the preview image next to the project's media file.
        string dir = wallpaper.WeFile.Length > 0 ? Path.GetDirectoryName(wallpaper.WeFile) ?? string.Empty : string.Empty;
        if (dir.Length == 0)
            return string.Empty;
        foreach (string name in new[] { "preview.jpg", "preview.png", "preview.gif" })
        {
            string candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return string.Empty;
    }

    /// <summary>
    /// Dim is a scrim over the wallpaper, not an opacity on it: the source launcher
    /// keeps the image opaque and paints a vertical gradient whose alpha follows the
    /// slider. The wash colour also drifts from the light shell tone to a dark one,
    /// so a heavy dim reads as night instead of as a washed-out photo.
    /// </summary>
    private void ApplyWallpaperEffects(WallpaperSettings wallpaper)
    {
        int dim = Math.Clamp(wallpaper.Dim, 0, 90);
        BackdropImage.Opacity = 1;
        _wallpaperDim = dim;
        _wallpaperWashColor = WashColor(dim, out _wallpaperDarkWallpaper);
        ApplyBackdropWash();
    }

    private void ApplyBackdropWash()
    {
        if (!WallpaperActive)
        {
            BackdropWash.Visibility = Visibility.Collapsed;
            return;
        }

        double alpha = Math.Min(0.92, _wallpaperDim / 100d);
        var color = _wallpaperWashColor;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0.5, 0),
            EndPoint = new Windows.Foundation.Point(0.5, 1),
        };
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0,
            Color = LauncherPalette.WithAlpha(color, (byte)Math.Round(255 * alpha * 0.72)),
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 1,
            Color = LauncherPalette.WithAlpha(color, (byte)Math.Round(255 * alpha)),
        });
        BackdropWash.Fill = brush;
        BackdropWash.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// The source maps dim 34..76 across a light #FFF7FA to a dark #181016 wash, so
    /// the tint deepens with the slider instead of just getting more opaque.
    /// </summary>
    private static Windows.UI.Color WashColor(int dim, out bool darkWallpaper)
    {
        double t = Math.Clamp((dim - 34) / 42d, 0, 1);
        darkWallpaper = t > 0.5;
        static byte Blend(byte light, byte dark, double amount) => (byte)Math.Round(light + (dark - light) * amount);
        return Windows.UI.Color.FromArgb(255, Blend(255, 24, t), Blend(247, 16, t), Blend(250, 22, t));
    }

    private void ClearWallpaper()
    {
        _wallpaperPath = string.Empty;
        _wallpaperBlur = -1;
        _wallpaperDim = 0;
        _wallpaperDarkWallpaper = false;
        BackdropImage.Source = null;
        BackdropImage.Opacity = 1;
        BackdropWash.Visibility = Visibility.Collapsed;
        ApplyStageAppearance();
        if (_wallpaperThemeAccent is not null)
        {
            _wallpaperThemeAccent = null;
            _wallpaperThemeKey = string.Empty;
            ApplyAppearance();
        }
    }

    /// <summary>True when the user's wallpaper wins over the operator backdrop.</summary>
    private bool WallpaperActive
    {
        get
        {
            var wallpaper = LauncherRuntime.Settings.Wallpaper;
            return wallpaper.Enabled && ResolveWallpaperPath(wallpaper).Length > 0;
        }
    }
}
