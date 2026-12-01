using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class WallpaperInfo
{
    internal bool Installed { get; init; }
    internal string Exe { get; init; } = string.Empty;
    internal string Dir { get; init; } = string.Empty;
    internal string ConfigFile { get; init; } = string.Empty;
    internal List<string> WorkshopRoots { get; init; } = [];
    internal string User { get; init; } = string.Empty;
}

internal sealed class WallpaperItem
{
    internal string Id { get; init; } = string.Empty;
    internal string Root { get; init; } = string.Empty;
    internal string Dir { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal string Type { get; init; } = string.Empty;
    internal bool Dynamic { get; init; }
    internal string MainPath { get; init; } = string.Empty;
    internal string MainName { get; init; } = string.Empty;
    internal string PreviewPath { get; init; } = string.Empty;
    internal long Bytes { get; init; }
    internal DateTime Modified { get; init; }
    internal string WorkshopUrl { get; init; } = string.Empty;
    internal bool Current { get; set; }
}

internal sealed class WallpaperResolution
{
    internal string Kind { get; init; } = string.Empty;
    internal string File { get; init; } = string.Empty;
    internal string Dir { get; init; } = string.Empty;
    internal string WeId { get; init; } = string.Empty;
    internal string WeTitle { get; init; } = string.Empty;
    internal string WeType { get; init; } = string.Empty;
    internal string PreviewPath { get; init; } = string.Empty;
    internal string Source { get; init; } = "we";
}

internal sealed class WallpaperPick
{
    internal bool Ok { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal string File { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal long Bytes { get; init; }
}

/// <summary>
/// Wallpaper Engine integration.
///
/// Wallpaper Engine (Steam app 431960) keeps its library in
/// <c>&lt;steam library&gt;/steamapps/workshop/content/431960/&lt;id&gt;/</c>, and each
/// project folder carries a project.json, a preview image and the media itself
/// (scene.pkg for scenes, *.mp4 for videos). This only reads those files: video
/// wallpapers play directly in the launcher window, scene wallpapers cannot be
/// rendered outside Wallpaper Engine, so their preview image is used and a
/// button asks Wallpaper Engine to play the scene on the desktop.
/// </summary>
internal static class LauncherWallpaperEngine
{
    internal const string AppId = "431960";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mov", ".m4v", ".mkv",
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp",
    };

    private const int MaxProjects = 400;

    private static readonly object Gate = new();
    private static List<WallpaperItem>? _cache;
    private static DateTime _cacheAt;

    internal static bool IsVideo(string? file) =>
        VideoExtensions.Contains(Path.GetExtension(file ?? string.Empty));

    internal static bool IsImage(string? file) =>
        ImageExtensions.Contains(Path.GetExtension(file ?? string.Empty));

    private static string ReadText(string file)
    {
        try
        {
            return File.Exists(file) ? File.ReadAllText(file).TrimStart('\uFEFF') : string.Empty;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>Read <c>"path" "C:\\SteamLibrary"</c> entries out of libraryfolders.vdf.</summary>
    internal static List<string> ParseLibraryFolders(string? text)
    {
        var output = new List<string>();
        foreach (Match match in Regex.Matches(text ?? string.Empty, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
        {
            string value = match.Groups[1].Value.Replace("\\\\", "\\");
            if (value.Length > 0 && !output.Contains(value, StringComparer.OrdinalIgnoreCase))
                output.Add(value);
        }
        return output;
    }

    private static string QueryRegistry(string key, string value)
    {
        try
        {
            var result = LauncherProcess.RunAsync("reg.exe", ["query", key, "/v", value],
                TimeSpan.FromSeconds(4), null, CancellationToken.None).GetAwaiter().GetResult();
            var match = Regex.Match(result.Combined, $@"{Regex.Escape(value)}\s+REG_SZ\s+(.+)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>Every Steam library root this machine has.</summary>
    internal static List<string> SteamRoots()
    {
        var roots = new List<string>();
        void Add(string root)
        {
            if (root.Length > 0 && Directory.Exists(root) && !roots.Contains(root, StringComparer.OrdinalIgnoreCase))
                roots.Add(root);
        }

        Add(QueryRegistry(@"HKCU\Software\Valve\Steam", "SteamPath"));
        foreach (string guess in new[]
                 {
                     @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam", @"D:\Steam", @"D:\SteamLibrary",
                     @"E:\Steam", @"E:\SteamLibrary", @"F:\SteamLibrary", @"G:\SteamLibrary",
                 })
        {
            Add(guess);
        }
        return roots;
    }

    private static string RegistryInstallPath() => QueryRegistry(@"HKCU\Software\WallpaperEngine", "installPath");

    /// <summary>Locate Wallpaper Engine and its workshop roots.</summary>
    internal static WallpaperInfo Detect()
    {
        string exe = RegistryInstallPath();
        string dir = exe.Length > 0 && File.Exists(exe) ? Path.GetDirectoryName(exe) ?? string.Empty : string.Empty;

        var steam = SteamRoots();
        if (dir.Length == 0)
        {
            foreach (string root in steam)
            {
                foreach (string name in new[] { "wallpaper_engine", "Wallpaper Engine", "wallpaper engine" })
                {
                    string guess = Path.Combine(root, "steamapps", "common", name);
                    if (File.Exists(Path.Combine(guess, "wallpaper64.exe")))
                    {
                        dir = guess;
                        break;
                    }
                }
                if (dir.Length > 0)
                    break;
            }
        }

        var roots = new List<string>();
        void AddRoot(string candidate)
        {
            if (Directory.Exists(candidate) && !roots.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                roots.Add(candidate);
        }

        foreach (string root in steam)
        {
            AddRoot(Path.Combine(root, "steamapps", "workshop", "content", AppId));
            string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf))
                continue;
            foreach (string library in ParseLibraryFolders(ReadText(vdf)))
                AddRoot(Path.Combine(library, "steamapps", "workshop", "content", AppId));
        }

        // The install directory itself implies one library root even when the
        // vdf is unreadable.
        if (dir.Length > 0)
        {
            string library = Path.GetFullPath(Path.Combine(dir, "..", "..", ".."));
            AddRoot(Path.Combine(library, "workshop", "content", AppId));
        }

        return new WallpaperInfo
        {
            Installed = dir.Length > 0,
            Exe = dir.Length > 0 ? Path.Combine(dir, "wallpaper64.exe") : string.Empty,
            Dir = dir,
            ConfigFile = dir.Length > 0 ? Path.Combine(dir, "config.json") : string.Empty,
            WorkshopRoots = roots,
            User = Environment.UserName,
        };
    }

    private static JsonObject? ReadConfig(WallpaperInfo info)
    {
        if (info.ConfigFile.Length == 0 || !File.Exists(info.ConfigFile))
            return null;
        try
        {
            return JsonNode.Parse(ReadText(info.ConfigFile)) as JsonObject;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("wallpaper", $"config 解析失败：{error.Message}");
            return null;
        }
    }

    /// <summary>Per-user section of config.json (WE stores one block per Windows user).</summary>
    private static JsonObject? UserConfig(WallpaperInfo info, JsonObject? config)
    {
        if (config is null)
            return null;
        foreach (string name in new[] { info.User, "defaultuser1", "Administrator" })
        {
            if (name.Length == 0)
                continue;
            if (config[name] is JsonObject block)
                return block;
        }
        // Fall back to the first block that actually has wallpaper state.
        foreach (var (_, value) in config)
        {
            if (value is JsonObject candidate && candidate["general"]?["wallpaperconfig"] is not null)
                return candidate;
        }
        return null;
    }

    /// <summary>Monitor map from config: <c>{ Monitor0: { file, local } }</c>.</summary>
    private static JsonObject Selected(WallpaperInfo info, JsonObject? config) =>
        UserConfig(info, config)?["general"]?["wallpaperconfig"]?["selectedwallpapers"] as JsonObject ?? [];

    private static WallpaperItem? ReadProject(string dir, string root)
    {
        string projectFile = Path.Combine(dir, "project.json");
        if (!File.Exists(projectFile))
            return null;

        JsonObject? project;
        try
        {
            project = JsonNode.Parse(ReadText(projectFile)) as JsonObject;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (project is null)
            return null;

        List<string> names;
        try
        {
            names = Directory.EnumerateFiles(dir).Select(Path.GetFileName).Where(n => n is not null)
                .Select(n => n!).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string declared = project["file"]?.GetValue<string>() ?? string.Empty;
        string mainName = declared.Length > 0 && names.Contains(declared, StringComparer.OrdinalIgnoreCase) ? declared : string.Empty;
        if (mainName.Length == 0)
        {
            mainName = names.FirstOrDefault(IsVideo)
                ?? names.FirstOrDefault(name => string.Equals(name, "scene.pkg", StringComparison.OrdinalIgnoreCase))
                ?? names.FirstOrDefault(name => Regex.IsMatch(name, @"\.(pkg|json)$", RegexOptions.IgnoreCase) &&
                                                !string.Equals(name, "project.json", StringComparison.OrdinalIgnoreCase))
                ?? string.Empty;
        }

        string declaredPreview = project["preview"]?.GetValue<string>() ?? string.Empty;
        string previewName = declaredPreview.Length > 0 && names.Contains(declaredPreview, StringComparer.OrdinalIgnoreCase)
            ? declaredPreview
            : names.FirstOrDefault(name => Regex.IsMatch(name, @"^preview\.(jpe?g|png|gif|webp|bmp)$", RegexOptions.IgnoreCase))
              ?? names.FirstOrDefault(IsImage)
              ?? string.Empty;

        string mainPath = mainName.Length > 0 ? Path.Combine(dir, mainName) : string.Empty;
        string previewPath = previewName.Length > 0 ? Path.Combine(dir, previewName) : string.Empty;

        long bytes = 0;
        DateTime modified = default;
        try
        {
            var info = new FileInfo(mainPath.Length > 0 ? mainPath : projectFile);
            if (info.Exists)
            {
                bytes = info.Length;
                modified = info.LastWriteTimeUtc;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }

        string type = (project["type"]?.GetValue<string>() ?? string.Empty).ToLowerInvariant();
        bool dynamic = IsVideo(mainPath);
        string id = Path.GetFileName(dir);
        return new WallpaperItem
        {
            Id = id,
            Root = root,
            Dir = dir,
            Title = (project["title"]?.GetValue<string>() ?? id).Trim(),
            Type = type.Length > 0 ? type : dynamic ? "video" : "scene",
            Dynamic = dynamic,
            MainPath = mainPath,
            MainName = mainName,
            PreviewPath = previewPath,
            Bytes = bytes,
            Modified = modified,
            WorkshopUrl = Regex.IsMatch(id, @"^\d+$")
                ? $"https://steamcommunity.com/sharedfiles/filedetails/?id={id}"
                : string.Empty,
        };
    }

    /// <summary>All installed wallpapers, current ones first.</summary>
    internal static List<WallpaperItem> Library(int limit = 24, bool force = false)
    {
        lock (Gate)
        {
            if (!force && _cache is not null && DateTime.UtcNow - _cacheAt < TimeSpan.FromSeconds(20))
                return limit > 0 ? _cache.Take(limit).ToList() : [.. _cache];

            var info = Detect();
            var config = ReadConfig(info);
            var selectedMap = Selected(info, config);
            var selectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, value) in selectedMap)
            {
                string file = value?["file"]?.GetValue<string>() ?? string.Empty;
                if (file.Length == 0)
                    continue;
                try { selectedFiles.Add(Path.GetFullPath(file)); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
            }

            var items = new List<WallpaperItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in info.WorkshopRoots)
            {
                List<string> names;
                try
                {
                    names = Directory.EnumerateDirectories(root).Take(MaxProjects).ToList();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (string dir in names)
                {
                    var item = ReadProject(dir, root);
                    if (item is null || !seen.Add(item.Id))
                        continue;
                    item.Current = selectedFiles.Contains(item.MainPath);
                    items.Add(item);
                }
            }

            _cache = items.OrderByDescending(item => item.Current)
                .ThenByDescending(item => item.Modified)
                .ToList();
            _cacheAt = DateTime.UtcNow;
            return limit > 0 ? _cache.Take(limit).ToList() : [.. _cache];
        }
    }

    /// <summary>Wallpapers Wallpaper Engine is playing right now, per monitor.</summary>
    internal static List<(string Monitor, string File, string Id, string Title, bool Dynamic)> Current()
    {
        var info = Detect();
        var config = ReadConfig(info);
        var map = Selected(info, config);
        var library = Library(0, force: true);
        var output = new List<(string, string, string, string, bool)>();

        foreach (var (monitor, value) in map)
        {
            string file = value?["file"]?.GetValue<string>() ?? string.Empty;
            if (file.Length == 0)
                continue;
            string absolute;
            try { absolute = Path.GetFullPath(file); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }

            var hit = library.FirstOrDefault(item =>
                string.Equals(item.MainPath, absolute, StringComparison.OrdinalIgnoreCase));
            string id = hit?.Id ?? Path.GetFileName(Path.GetDirectoryName(absolute) ?? string.Empty);
            string title = hit?.Title ?? Path.GetFileName(absolute);
            output.Add((monitor, absolute, id, title, IsVideo(absolute)));
        }
        return output;
    }

    /// <summary>What the launcher should render for this wallpaper.</summary>
    internal static WallpaperResolution? Resolve(WallpaperItem? item)
    {
        if (item is null)
            return null;
        if (IsVideo(item.MainPath))
            return new WallpaperResolution { Kind = "video", File = item.MainPath, WeId = item.Id, WeTitle = item.Title };

        string type = item.Type.ToLowerInvariant();
        bool sceneLike = type is "scene" or "web" or "application" ||
                         Regex.IsMatch(item.MainName, @"\.pkg$", RegexOptions.IgnoreCase);
        if (sceneLike)
        {
            return new WallpaperResolution
            {
                Kind = type == "web" ? "web" : "scene",
                File = item.MainPath,
                Dir = item.Dir,
                WeId = item.Id,
                WeTitle = item.Title,
                WeType = type,
                PreviewPath = item.PreviewPath,
            };
        }
        if (item.PreviewPath.Length > 0 && File.Exists(item.PreviewPath))
            return new WallpaperResolution { Kind = "image", File = item.PreviewPath, WeId = item.Id, WeTitle = item.Title };
        return null;
    }

    /// <summary>Ask Wallpaper Engine to play a project on the desktop.</summary>
    internal static (bool Ok, string Error) OpenInEngine(string file)
    {
        var info = Detect();
        if (!info.Installed)
            return (false, "没有找到 Wallpaper Engine 的安装目录");
        if (file.Length == 0 || !File.Exists(file))
            return (false, "壁纸文件不存在");

        try
        {
            LauncherExe.StartDetached(info.Exe, ["-control", "openWallpaper", "-file", file], info.Dir);
            LauncherLog.Write("wallpaper", $"open in engine: {file}");
            return (true, string.Empty);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, error.Message);
        }
    }

    /// <summary>Drop the memoised library so the next read rescans the disk.</summary>
    internal static void Invalidate()
    {
        lock (Gate)
        {
            _cache = null;
            _cacheAt = default;
        }
    }

    internal static string BytesLabel(long bytes) => LauncherPaths.FormatBytes(bytes);

    internal static string ModifiedLabel(DateTime when) => when == default
        ? string.Empty
        : when.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
