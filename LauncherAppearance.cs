using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI;
using Windows.UI.ViewManagement;
using Color = Windows.UI.Color;

namespace LauncherVI;

internal enum AppearanceTheme { Light, Dark, System }
internal enum AppearanceWindowStyle { Windows10, Windows11 }
internal enum AppearanceMaterial { Solid, Mica, MicaAlt, AcrylicThin, AcrylicBase }
internal enum AppearanceAspectRatio { Ratio16x9, Ratio16x10 }
internal enum AppearanceScaleMode { System, Adaptive, Custom }

internal sealed record LauncherAppearanceSettings(AppearanceTheme Theme, AppearanceWindowStyle WindowStyle,
    AppearanceMaterial Material, int? UiScale, AppearanceAspectRatio WindowRatio, AppearanceScaleMode ScaleMode,
    string? ActiveThemePackId, bool UseLauncherIntro, bool UseThemeColorOverride, bool UseGameLoadingScreen,
    string? SelectedKeySoundProfileId, int LoadingStatusBarScalePercent, bool EnableSettingsRail, string[] PinnedSettingsPages,
    string? LauncherAccentId)
{
    internal const int MinimumUiScale = 75;
    internal const int MaximumUiScale = 125;
    internal static readonly string[] DefaultPinnedSettingsPages = ["general", "account", "connection", "personalization", "about"];

    /// <summary>
    /// Canonical order of the first-level settings pages: basics / game / look.
    /// The category menu, the rail list, the rail page check boxes and the keyboard order
    /// all read this one list so a reorder never drifts between them.
    /// 「repositorySection」与「updates」已移除：仓库选择回到主页，更新相关并入「关于」。
    /// </summary>
    internal static readonly string[] SettingsRailPageOrder =
    [
        "general", "account", "connection",
        "gameDirectory", "launchParams", "savesSection", "precompile",
        "personalization", "about",
    ];
    internal static LauncherAppearanceSettings Defaults { get; } = new(AppearanceTheme.Light,
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? AppearanceWindowStyle.Windows11 : AppearanceWindowStyle.Windows10,
        AppearanceMaterial.Solid, null, AppearanceAspectRatio.Ratio16x9, AppearanceScaleMode.System,
        null, false, false, false, null, 100, false, DefaultPinnedSettingsPages, null);

    internal static string[] NormalizePinnedSettingsPages(string[]? pages)
    {
        if (pages is null)
            return DefaultPinnedSettingsPages;

        string[] known = pages.Where(page => SettingsRailPageOrder.Contains(page, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(SettingsRailPageOrder.Length).ToArray();
        // A stored list can filter down to nothing: it may hold only ids this build no
        // longer ships (the removed cloudSources page), or every page was unchecked.
        // An empty rail removes the only settings entry point, so fall back to defaults.
        return known.Length == 0 ? DefaultPinnedSettingsPages : known;
    }

    internal int EffectiveScalePercent(double viewportWidth, double viewportHeight)
    {
        if (ScaleMode == AppearanceScaleMode.Custom && UiScale is int custom)
            return Math.Clamp(custom, MinimumUiScale, MaximumUiScale);
        if (ScaleMode != AppearanceScaleMode.Adaptive)
            return 100;

        // Keep the launcher legible at the minimum window size while allowing
        // larger work areas to use the extra space without oversized controls.
        double widthRatio = viewportWidth / 1280d;
        double heightRatio = viewportHeight / (WindowRatio == AppearanceAspectRatio.Ratio16x10 ? 800d : 720d);
        return Math.Clamp((int)Math.Round(Math.Min(widthRatio, heightRatio) * 100d,
            MidpointRounding.AwayFromZero), MinimumUiScale, MaximumUiScale);
    }
}

internal static class LauncherAppearanceFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private sealed record StoredAppearance(AppearanceTheme? Theme, AppearanceWindowStyle? WindowStyle,
        AppearanceMaterial? Material, int? UiScale, AppearanceAspectRatio? WindowRatio, AppearanceScaleMode? ScaleMode,
        string? ActiveThemePackId, bool? UseLauncherIntro, bool? UseThemeColorOverride, bool? UseGameLoadingScreen,
        string? SelectedKeySoundProfileId, int? LoadingStatusBarScalePercent, bool? EnableSettingsRail, string[]? PinnedSettingsPages,
        string? LauncherAccentId);

    internal static LauncherAppearanceSettings Load()
    {
        var defaults = LauncherAppearanceSettings.Defaults;
        try
        {
            var path = FilePath();
            MigrateLegacyFileIfNeeded(path);
            using var file = File.OpenRead(path);
            if (file.Length > 4096 || JsonSerializer.Deserialize<StoredAppearance>(file, Json) is not { } stored)
                return defaults;

            var mode = stored.ScaleMode ?? (stored.UiScale.HasValue ? AppearanceScaleMode.Custom : defaults.ScaleMode);
            return new LauncherAppearanceSettings(stored.Theme ?? defaults.Theme, stored.WindowStyle ?? defaults.WindowStyle,
                stored.Material ?? defaults.Material,
                stored.UiScale is >= LauncherAppearanceSettings.MinimumUiScale and <= LauncherAppearanceSettings.MaximumUiScale
                    ? stored.UiScale : defaults.UiScale,
                stored.WindowRatio ?? defaults.WindowRatio, mode,
                stored.ActiveThemePackId is { Length: <= 64 } themeId ? themeId : defaults.ActiveThemePackId,
                stored.UseLauncherIntro ?? defaults.UseLauncherIntro,
                stored.UseThemeColorOverride ?? defaults.UseThemeColorOverride,
                stored.UseGameLoadingScreen ?? defaults.UseGameLoadingScreen,
                stored.SelectedKeySoundProfileId is { Length: <= 64 } soundId ? soundId : defaults.SelectedKeySoundProfileId,
                stored.LoadingStatusBarScalePercent is >= 75 and <= 140 ? stored.LoadingStatusBarScalePercent.Value : defaults.LoadingStatusBarScalePercent,
                stored.EnableSettingsRail ?? defaults.EnableSettingsRail,
                LauncherAppearanceSettings.NormalizePinnedSettingsPages(stored.PinnedSettingsPages),
                LauncherPalette.IsValidAccentPreset(stored.LauncherAccentId) ? stored.LauncherAccentId : defaults.LauncherAccentId);
        }
        catch (Exception error) when (IsPathError(error) || error is JsonException)
        {
            return defaults;
        }
    }

    internal static bool Save(LauncherAppearanceSettings settings)
    {
        string? temporaryPath = null;
        try
        {
            var path = FilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
                JsonSerializer.Serialize(file, settings, Json);
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
            return true;
        }
        catch (Exception error) when (IsPathError(error))
        {
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (IsPathError(error)) { }
            }
        }
    }

    internal static string FilePath()
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR");
        string root;
        if (directory is not null && Path.IsPathFullyQualified(directory))
        {
            root = directory;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
                throw new IOException("Local application data is unavailable.");
            root = Path.Combine(localAppData, "Ramirinko", "LauncherVI");
        }
        return Path.Combine(root, "appearance.json");
    }

    private static void MigrateLegacyFileIfNeeded(string destination)
    {
        // Environment overrides are commonly used by isolated runs; never migrate into them.
        if (Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR") is not null || File.Exists(destination))
            return;

        string legacy = Path.Combine(AppContext.BaseDirectory, "appearance.json");
        if (!File.Exists(legacy) || string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            return;

        string destinationDirectory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(destinationDirectory);
        string temporaryPath = Path.Combine(destinationDirectory, $"appearance-migration-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(legacy, temporaryPath, overwrite: false);
            try
            {
                // Non-overwriting rename is atomic and preserves a concurrently created destination.
                File.Move(temporaryPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another launcher instance completed the one-time migration first.
            }
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception error) when (IsPathError(error)) { }
        }
    }

    private static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}

internal readonly record struct LauncherPalette(Color Background, Color Surface, Color Title, Color Text, Color Muted,
    Color Line, Color Accent, Color AccentText, Color AccentStrong, Color AccentSoft, Color OnAccentSoft, bool IsDark)
{
    private static readonly IReadOnlyDictionary<string, string> AccentPresets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["default"] = "#D8D0E7",
        ["mint"] = "#A9E7C1",
        ["sky"] = "#A8D5FF",
        ["rose"] = "#DFB6E4",
        ["lemon"] = "#D7E69B",
        ["star-scout"] = "#D65BFF",
        ["owner-red"] = "#ECA2B2",
        ["admin-teal"] = "#6F98BD",
        ["moderator-teal"] = "#A28AB5",
        ["hatsune-green"] = "#39C5BB",
        ["gold"] = "#F4CB7D",
        ["orange"] = "#ED9E65",
        ["kotori-red"] = "#C83E5B",
        ["vice-city-pink"] = "#F4A1C0"
    };

    internal static IReadOnlyList<string> AccentPresetIds { get; } = AccentPresets.Keys.ToArray();

    internal static bool IsValidAccentPreset(string? id) => id is not null && AccentPresets.ContainsKey(id);

    internal static bool TryGetAccentPresetColor(string? id, out Color color) =>
        id is not null && AccentPresets.TryGetValue(id, out var hex) && TryParseColor(hex, out color)
            ? true
            : ReturnNoAccent(out color);

    private static bool ReturnNoAccent(out Color color)
    {
        color = default;
        return false;
    }

    internal static LauncherPalette Create(UISettings ui, bool dark, bool highContrast, LauncherDanmakuStyle? style = null,
        string? localAccentOverride = null, string? launcherAccentId = null)
    {
        if (highContrast)
        {
            var canvas = ui.GetColorValue(UIColorType.Background);
            var content = ui.GetColorValue(UIColorType.Foreground);
            var highlight = ui.UIElementColor(UIElementType.Highlight);
            var onHighlight = ui.UIElementColor(UIElementType.HighlightText);
            return new(canvas, canvas, canvas, content, content, content,
                highlight, onHighlight, content, highlight, onHighlight, Luminance(canvas) < 0.5);
        }

        bool hasThemeAccent = TryParseColor(localAccentOverride, out var themeAccent);
        Color accountAccent = default;
        bool hasAccountAccent = style is not null && TryParseColor(style.Accent, out accountAccent);

        // A local theme color controls emphasis only; keep the launcher surfaces neutral.
        var background = hasThemeAccent
            ? (dark ? Rgb(0x191B1E) : Rgb(0xF6F7F8))
            : (dark ? Rgb(0x1D171D) : Rgb(0xFFF7FA));
        var surface = hasThemeAccent
            ? (dark ? Rgb(0x24272B) : Colors.White)
            : (dark ? Rgb(0x2A222A) : Colors.White);
        var title = hasThemeAccent
            ? (dark ? Rgb(0x202327) : Rgb(0xFBFCFD))
            : (dark ? Rgb(0x221B22) : Rgb(0xFFFDFE));
        var text = hasThemeAccent
            ? (dark ? Rgb(0xF1F3F5) : Rgb(0x24272B))
            : (dark ? Rgb(0xF9EDF3) : Rgb(0x30212D));
        var muted = hasThemeAccent
            ? (dark ? Rgb(0xB4BBC3) : Rgb(0x606872))
            : (dark ? Rgb(0xC3ABB9) : Rgb(0x735869));
        var line = hasThemeAccent
            ? (dark ? Rgb(0x41464E) : Rgb(0xDDE1E6))
            : (dark ? Rgb(0x493843) : Rgb(0xE6CBD6));
        bool hasLauncherAccent = TryGetAccentPresetColor(launcherAccentId, out var launcherAccent);
        var accent = hasLauncherAccent ? launcherAccent : hasThemeAccent ? themeAccent : hasAccountAccent ? accountAccent : Rgb(0xD98AA8);
        if (hasAccountAccent && !hasThemeAccent)
        {
            background = Mix(background, accent, dark ? 0.06 : 0.11);
            title = Mix(title, accent, 0.04);
            line = Mix(line, accent, dark ? 0.09 : 0.20);
        }
        var soft = Mix(surface, accent, dark ? 0.19 : 0.23);
        var strong = Contrast(accent, surface) >= 4.5 ? accent : ReadableAccent(accent, surface, text);
        var ink = Rgb(0x30212D);
        var onAccent = Contrast(ink, accent) >= 4.5 ? ink
            : Contrast(Colors.Black, accent) > Contrast(Colors.White, accent) ? Colors.Black : Colors.White;
        return new(background, surface, title, text, muted, line, accent, onAccent, strong, soft,
            ReadableAccent(strong, soft, text), dark);
    }

    private static Color ReadableAccent(Color accent, Color surface, Color text)
    {
        for (var i = 0; i < 10; i++)
        {
            var candidate = Mix(accent, text, i / 10d);
            if (Contrast(candidate, surface) >= 4.5)
                return candidate;
        }
        return text;
    }

    internal static bool TryParseColor(string? hex, out Color color)
    {
        if (hex is { Length: 7 } && hex[0] == '#' &&
            uint.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
        {
            color = Rgb(rgb);
            return true;
        }
        color = default;
        return false;
    }

    internal static Color WithAlpha(Color color, byte alpha) => ColorHelper.FromArgb(alpha, color.R, color.G, color.B);

    internal static Color Mix(Color from, Color to, double amount)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return ColorHelper.FromArgb(255, Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
    }

    private static Color Rgb(uint rgb) => ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}
