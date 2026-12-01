using System.IO;

namespace LauncherVI.Engine;

internal sealed class CustomWallpaper
{
    internal string File { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal long Bytes { get; init; }
    internal string Mime { get; init; } = string.Empty;
    internal string Path { get; init; } = string.Empty;

    internal string BytesLabel => LauncherPaths.FormatBytes(Bytes);
}

/// <summary>
/// Custom wallpaper support.
///
/// The picked image is copied into <c>&lt;dataDir&gt;/wallpapers/</c> and referenced
/// by file name, so the wallpaper survives the user moving or deleting the
/// original, and the extension can be normalised for the MIME type. The UI loads
/// it with <c>BitmapImage</c> from the absolute path — no data: URL needed.
/// </summary>
internal static class LauncherWallpaper
{
    private const long MaxBytes = 24L * 1024 * 1024;

    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
    };

    private static readonly Dictionary<string, string> ExtensionByMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/webp"] = ".webp",
        ["image/gif"] = ".gif",
        ["image/bmp"] = ".bmp",
    };

    internal static string Directory_ => LauncherPaths.WallpaperDir;

    internal static string MimeForFile(string? file) =>
        MimeByExtension.TryGetValue(Path.GetExtension(file ?? string.Empty), out string? mime) ? mime : string.Empty;

    /// <summary>Absolute path of the active wallpaper, or empty when unset/missing.</summary>
    internal static string Resolve(string? file)
    {
        string text = (file ?? string.Empty).Trim();
        if (text.Length == 0)
            return string.Empty;
        try
        {
            string full = Path.IsPathFullyQualified(text) ? text : Path.Combine(Directory_, text);
            if (!File.Exists(full) || MimeForFile(full).Length == 0)
                return string.Empty;
            return full;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    /// <summary>Details for the UI, or null when there is no wallpaper.</summary>
    internal static CustomWallpaper? Info(string? file)
    {
        string full = Resolve(file);
        if (full.Length == 0)
            return null;
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists || info.Length > MaxBytes)
                return null;
            return new CustomWallpaper
            {
                File = Path.GetFileName(full),
                Name = Path.GetFileName(full),
                Bytes = info.Length,
                Mime = MimeForFile(full),
                Path = full,
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("wallpaper", $"读取失败：{error.Message}");
            return null;
        }
    }

    /// <summary>
    /// Copy the picked image into the data directory and return the stored file
    /// name (relative, so settings stay portable) plus its details.
    /// </summary>
    internal static WallpaperPick Adopt(string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(sourceFile))
            return new WallpaperPick { Error = "没有选择图片" };
        if (!File.Exists(sourceFile))
            return new WallpaperPick { Error = "图片不存在" };

        string mime = MimeForFile(sourceFile);
        if (mime.Length == 0)
            return new WallpaperPick
            {
                Error = $"不支持的图片格式：{Path.GetExtension(sourceFile)}（支持 png / jpg / webp / gif / bmp）",
            };

        var info = new FileInfo(sourceFile);
        if (info.Length > MaxBytes)
            return new WallpaperPick { Error = $"图片太大（{info.Length / 1024 / 1024} MB），请选择 24 MB 以内的图片" };

        try
        {
            // Drop the previous wallpaper so the folder never accumulates junk.
            ClearFiles();
            LauncherPaths.EnsureDir(Directory_);
            string name = $"wallpaper{ExtensionByMime[mime]}";
            string destination = Path.Combine(Directory_, name);
            File.Copy(sourceFile, destination, overwrite: true);
            LauncherLog.Write("wallpaper", $"adopted {sourceFile} -> {destination} ({info.Length} B)");
            return new WallpaperPick
            {
                Ok = true,
                File = name,
                Name = name,
                Bytes = info.Length,
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new WallpaperPick { Error = $"复制图片失败：{error.Message}" };
        }
    }

    /// <summary>Delete every stored wallpaper file.</summary>
    internal static void ClearFiles()
    {
        try
        {
            if (!Directory.Exists(Directory_))
                return;
            foreach (string file in Directory.EnumerateFiles(Directory_))
            {
                try { File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Reset the wallpaper settings to "none".</summary>
    internal static void Clear(LauncherSettings settings)
    {
        ClearFiles();
        settings.Wallpaper.Enabled = false;
        settings.Wallpaper.Source = "none";
        settings.Wallpaper.File = string.Empty;
        settings.Wallpaper.WeId = string.Empty;
        settings.Wallpaper.WeFile = string.Empty;
        settings.Wallpaper.WeTitle = string.Empty;
        settings.Wallpaper.WeKind = string.Empty;
        LauncherSettingsStore.Save(settings);
    }
}
