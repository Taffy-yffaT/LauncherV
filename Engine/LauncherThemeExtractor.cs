using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LauncherVI.Engine;

internal readonly record struct RgbColor(double R, double G, double B)
{
    internal string ToHex() =>
        $"#{Clamp(R):X2}{Clamp(G):X2}{Clamp(B):X2}";

    private static int Clamp(double value) => (int)Math.Round(Math.Clamp(value, 0, 255));
}

internal sealed record HslColor(double H, double S, double L);

internal sealed class ColorAnalysis
{
    internal RgbColor Primary { get; init; }
    internal double Luminance { get; init; }
    internal double Coverage { get; init; }
    internal int Buckets { get; init; }
    internal int Pixels { get; init; }
}

internal sealed record AutoTheme
{
    internal string Primary { get; init; } = "#D98AA8";
    internal string Hover { get; init; } = "#D98AA8";
    internal string Active { get; init; } = "#D98AA8";
    internal string Soft { get; init; } = "#D98AA8";
    internal string Line { get; init; } = "#D98AA8";
    internal string Background { get; init; } = "#D98AA8";
    internal string Titlebar { get; init; } = "#D98AA8";
    internal string Surface { get; init; } = "#D98AA8";
    internal string SurfaceHover { get; init; } = "#D98AA8";
    internal string Plum { get; init; } = "#D98AA8";
    internal string PlumSoft { get; init; } = "#D98AA8";
    internal string Ink { get; init; } = "#D98AA8";
    internal string InkSoft { get; init; } = "#D98AA8";
    internal double Luminance { get; init; }
    internal bool Dark { get; init; }
    internal double Coverage { get; init; }
    internal string Key { get; init; } = string.Empty;
}

/// <summary>
/// Accent extraction.
///
/// Every Wallpaper Engine project has its own palette, so a fixed pink shell
/// fights most of them. The wallpaper's preview frame is read, a colour
/// histogram is built, and the biggest <em>meaningful</em> colour comes back as
/// the accent — near-white, near-black and grey buckets are backgrounds, not
/// accents, so they are only used when nothing else exists. The shell's other
/// colours are derived from that one colour with plain HSL maths.
/// </summary>
internal static class LauncherThemeExtractor
{
    private static readonly RgbColor DefaultPrimary = new(217, 138, 168); // #d98aa8, the original pink
    private static readonly RgbColor White = new(255, 255, 255);
    private static readonly RgbColor Black = new(0, 0, 0);

    private const string CacheFile = "themes.json";
    private const int CacheLimit = 96;
    private static readonly object Gate = new();

    // ── colour maths ──────────────────────────────────────────────────────
    internal static HslColor ToHsl(RgbColor color)
    {
        double r = color.R / 255;
        double g = color.G / 255;
        double b = color.B / 255;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2;
        if (Math.Abs(max - min) < double.Epsilon)
            return new HslColor(0, 0, l);

        double d = max - min;
        double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h;
        if (Math.Abs(max - r) < double.Epsilon)
            h = ((g - b) / d + (g < b ? 6 : 0)) / 6;
        else if (Math.Abs(max - g) < double.Epsilon)
            h = ((b - r) / d + 2) / 6;
        else
            h = ((r - g) / d + 4) / 6;
        return new HslColor(h * 360, s, l);
    }

    internal static RgbColor FromHsl(double hue, double saturation, double lightness)
    {
        double h = ((hue % 360) + 360) % 360 / 360;
        if (saturation <= 0)
        {
            double grey = Math.Round(lightness * 255);
            return new RgbColor(grey, grey, grey);
        }

        double q = lightness < 0.5 ? lightness * (1 + saturation) : lightness + saturation - lightness * saturation;
        double p = 2 * lightness - q;

        static double Hue(double t, double p, double q)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 1.0 / 2) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }

        return new RgbColor(
            Math.Round(Hue(h + 1.0 / 3, p, q) * 255),
            Math.Round(Hue(h, p, q) * 255),
            Math.Round(Hue(h - 1.0 / 3, p, q) * 255));
    }

    internal static RgbColor Mix(RgbColor from, RgbColor to, double t)
    {
        double k = Math.Clamp(t, 0, 1);
        return new RgbColor(
            from.R + (to.R - from.R) * k,
            from.G + (to.G - from.G) * k,
            from.B + (to.B - from.B) * k);
    }

    /// <summary>sRGB relative luminance, 0 = black, 1 = white.</summary>
    internal static double Luminance(RgbColor color)
    {
        static double Channel(double value)
        {
            double c = value / 255;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    internal static double Contrast(RgbColor a, RgbColor b)
    {
        double la = Luminance(a);
        double lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Walk lightness down until <paramref name="foreground"/> is readable on the background.</summary>
    internal static RgbColor ReadableOn(RgbColor foreground, RgbColor background, double target = 4.6)
    {
        var hsl = ToHsl(foreground);
        double lightness = hsl.L;
        for (int step = 0; step < 40 && lightness > 0.02; step += 1)
        {
            var candidate = FromHsl(hsl.H, hsl.S, lightness);
            if (Contrast(candidate, background) >= target)
                return candidate;
            lightness -= 0.02;
        }
        return FromHsl(hsl.H, Math.Max(hsl.S, 0.25), 0.12);
    }

    /// <summary>Parse '#rrggbb' or '#rgb'.</summary>
    internal static bool TryParseHex(string? value, out RgbColor color)
    {
        color = default;
        string raw = (value ?? string.Empty).Trim().TrimStart('#');
        if (raw.Length == 3)
            raw = string.Concat(raw.Select(c => $"{c}{c}"));
        if (raw.Length != 6 || !int.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int number))
            return false;
        color = new RgbColor((number >> 16) & 255, (number >> 8) & 255, number & 255);
        return true;
    }

    /// <summary>Turn one accent colour into the full palette the shell uses.</summary>
    internal static AutoTheme BuildTheme(RgbColor primary, bool dark = false)
    {
        var baseColor = new RgbColor(Math.Clamp(primary.R, 0, 255), Math.Clamp(primary.G, 0, 255), Math.Clamp(primary.B, 0, 255));
        var hsl = ToHsl(baseColor);

        // A washed-out accent makes for a grey launcher: push saturation into a
        // usable band, and keep it light enough to read as a surface tint.
        double saturation = Math.Clamp(Math.Max(hsl.S, 0.34), 0.34, 0.82);
        var accent = FromHsl(hsl.H, saturation, Math.Clamp(hsl.L, 0.42, 0.72));
        var hover = FromHsl(hsl.H, saturation, Math.Clamp(hsl.L - 0.05, 0.34, 0.66));
        var active = FromHsl(hsl.H, saturation, Math.Clamp(hsl.L - 0.11, 0.28, 0.6));

        var background = Mix(accent, White, 0.945);
        var titlebar = Mix(accent, White, 0.972);
        var surface = Mix(accent, White, 0.9);
        var surfaceHover = Mix(accent, White, 0.84);
        var soft = Mix(accent, White, 0.86);
        var line = Mix(accent, White, 0.7);

        var plum = ReadableOn(Mix(accent, Black, 0.12), background, 4.6);
        var plumSoft = Mix(plum, White, 0.42);
        var ink = ReadableOn(Mix(accent, Black, 0.55), background, 12);
        var inkSoft = ReadableOn(Mix(accent, Black, 0.3), background, 7);

        return new AutoTheme
        {
            Primary = accent.ToHex(),
            Hover = hover.ToHex(),
            Active = active.ToHex(),
            Soft = soft.ToHex(),
            Line = line.ToHex(),
            Background = background.ToHex(),
            Titlebar = titlebar.ToHex(),
            Surface = surface.ToHex(),
            SurfaceHover = surfaceHover.ToHex(),
            Plum = plum.ToHex(),
            PlumSoft = plumSoft.ToHex(),
            Ink = ink.ToHex(),
            InkSoft = inkSoft.ToHex(),
            Luminance = Math.Round(Luminance(accent), 3),
            Dark = dark,
        };
    }

    // ── image histogram ───────────────────────────────────────────────────
    /// <summary>Build the colour histogram from BGRA pixels (alpha &lt; 128 is skipped).</summary>
    internal static ColorAnalysis? Histogram(byte[] pixels)
    {
        var buckets = new Dictionary<int, (int Count, double R, double G, double B)>();
        int count = 0;
        double lumaSum = 0;

        for (int index = 0; index + 3 < pixels.Length; index += 4)
        {
            byte b = pixels[index];
            byte g = pixels[index + 1];
            byte r = pixels[index + 2];
            byte a = pixels[index + 3];
            if (a < 128)
                continue;

            count += 1;
            lumaSum += Luminance(new RgbColor(r, g, b));
            int key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            if (buckets.TryGetValue(key, out var hit))
                buckets[key] = (hit.Count + 1, hit.R + r, hit.G + g, hit.B + b);
            else
                buckets[key] = (1, r, g, b);
        }

        if (count == 0)
            return null;

        RgbColor? best = null;
        double bestWeight = -1;
        double bestCoverage = 0;
        foreach (var (_, hit) in buckets)
        {
            var color = new RgbColor(hit.R / hit.Count, hit.G / hit.Count, hit.B / hit.Count);
            var hsl = ToHsl(color);
            double share = (double)hit.Count / count;

            // Backgrounds are not accents: near-white, near-black and greyish
            // buckets are only used when nothing else exists.
            bool meaningful = hsl.L is > 0.1 and < 0.92 && hsl.S > 0.12;
            double weight = share * (meaningful ? 1 + hsl.S * 0.9 : 0.05);
            if (weight <= bestWeight)
                continue;
            bestWeight = weight;
            best = color;
            bestCoverage = share;
        }

        return new ColorAnalysis
        {
            Primary = best ?? DefaultPrimary,
            Luminance = lumaSum / count,
            Coverage = Math.Round(bestCoverage, 3),
            Buckets = buckets.Count,
            Pixels = count,
        };
    }

    /// <summary>Read a picture (downscaled to 64px) and pick its accent colour.</summary>
    internal static async Task<ColorAnalysis?> AnalyzeFileAsync(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return null;

        try
        {
            var storageFile = await StorageFile.GetFileFromPathAsync(file);
            using IRandomAccessStream stream = await storageFile.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var transform = new BitmapTransform
            {
                ScaledWidth = 64,
                ScaledHeight = 64,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return Histogram(data.DetachPixelData());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or FileNotFoundException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("theme", $"读取 {Path.GetFileName(file)} 失败：{error.Message}");
            return null;
        }
    }

    // ── cache ─────────────────────────────────────────────────────────────
    private static string CachePath => Path.Combine(LauncherPaths.CacheDir, CacheFile);

    private static string KeyFor(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return string.Empty;
            byte[] hash = System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{file}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"));
            return Convert.ToHexString(hash)[..24].ToLowerInvariant();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static Dictionary<string, AutoTheme> LoadCache()
    {
        var map = new Dictionary<string, AutoTheme>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(CachePath))
                return map;
            if (JsonNode.Parse(File.ReadAllText(CachePath)) is not JsonObject root)
                return map;
            foreach (var (key, value) in root)
            {
                if (value is not JsonObject entry)
                    continue;
                map[key] = new AutoTheme
                {
                    Primary = entry["primary"]?.GetValue<string>() ?? "#D98AA8",
                    Hover = entry["hover"]?.GetValue<string>() ?? "#D98AA8",
                    Active = entry["active"]?.GetValue<string>() ?? "#D98AA8",
                    Soft = entry["soft"]?.GetValue<string>() ?? "#D98AA8",
                    Line = entry["line"]?.GetValue<string>() ?? "#D98AA8",
                    Background = entry["bg"]?.GetValue<string>() ?? "#D98AA8",
                    Titlebar = entry["titlebar"]?.GetValue<string>() ?? "#D98AA8",
                    Surface = entry["surface"]?.GetValue<string>() ?? "#D98AA8",
                    SurfaceHover = entry["surfaceHover"]?.GetValue<string>() ?? "#D98AA8",
                    Plum = entry["plum"]?.GetValue<string>() ?? "#D98AA8",
                    PlumSoft = entry["plumSoft"]?.GetValue<string>() ?? "#D98AA8",
                    Ink = entry["ink"]?.GetValue<string>() ?? "#D98AA8",
                    InkSoft = entry["inkSoft"]?.GetValue<string>() ?? "#D98AA8",
                    Luminance = entry["luminance"]?.GetValue<double>() ?? 0.5,
                    Dark = entry["dark"]?.GetValue<bool>() ?? false,
                    Coverage = entry["coverage"]?.GetValue<double>() ?? 0,
                    Key = key,
                };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            map.Clear();
        }
        return map;
    }

    private static void SaveCache(Dictionary<string, AutoTheme> map)
    {
        try
        {
            var root = new JsonObject();
            foreach (var (key, theme) in map.TakeLast(CacheLimit))
            {
                root[key] = new JsonObject
                {
                    ["primary"] = theme.Primary,
                    ["hover"] = theme.Hover,
                    ["active"] = theme.Active,
                    ["soft"] = theme.Soft,
                    ["line"] = theme.Line,
                    ["bg"] = theme.Background,
                    ["titlebar"] = theme.Titlebar,
                    ["surface"] = theme.Surface,
                    ["surfaceHover"] = theme.SurfaceHover,
                    ["plum"] = theme.Plum,
                    ["plumSoft"] = theme.PlumSoft,
                    ["ink"] = theme.Ink,
                    ["inkSoft"] = theme.InkSoft,
                    ["luminance"] = theme.Luminance,
                    ["dark"] = theme.Dark,
                    ["coverage"] = theme.Coverage,
                };
            }
            LauncherPaths.EnsureDir(LauncherPaths.CacheDir);
            LauncherPaths.WriteAllTextAtomic(CachePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("theme", $"写入缓存失败：{error.Message}");
        }
    }

    /// <summary>Cached or freshly computed theme for a picture. Never throws.</summary>
    internal static async Task<AutoTheme?> GetAsync(string file, bool force = false)
    {
        string key = KeyFor(file);
        if (key.Length == 0)
            return null;

        lock (Gate)
        {
            if (!force)
            {
                var cached = LoadCache();
                if (cached.TryGetValue(key, out var hit))
                    return hit;
            }
        }

        var analysis = await AnalyzeFileAsync(file).ConfigureAwait(false);
        if (analysis is null)
            return null;

        var theme = BuildTheme(analysis.Primary, analysis.Luminance < 0.34) with
        {
            Coverage = analysis.Coverage,
            Key = key,
        };

        lock (Gate)
        {
            var map = LoadCache();
            map[key] = theme;
            SaveCache(map);
        }
        LauncherLog.Write("theme", $"{Path.GetFileName(file)} -> {theme.Primary}（覆盖 {(theme.Coverage * 100):F1}%）");
        return theme;
    }

    /// <summary>The default pink, for when no wallpaper is in play.</summary>
    internal static AutoTheme Default => BuildTheme(DefaultPrimary);
}
