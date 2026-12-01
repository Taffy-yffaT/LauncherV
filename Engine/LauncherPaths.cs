using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// Data directory and port path helpers.
/// Mirrors the Electron launcher's lib/paths.js: one data root, one folder name
/// per repository, and slug rules that never produce an empty or unsafe segment.
/// </summary>
internal static class LauncherPaths
{
    private static readonly Regex UnsafeSegment = new(@"[\\/:*?""<>|]", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex SlugNoise = new(@"[^a-z0-9._-]+", RegexOptions.Compiled);
    private static readonly Regex SlugTrim = new(@"^-+|-+$", RegexOptions.Compiled);

    /// <summary>Root of every launcher-owned file. Overridable for isolated runs.</summary>
    internal static string DataDir { get; } = ResolveDataDir();

    internal static string LogDir => Path.Combine(DataDir, "logs");
    internal static string CacheDir => Path.Combine(DataDir, "cache");
    internal static string IconCacheDir => Path.Combine(CacheDir, "icons");
    internal static string DownloadDir => Path.Combine(DataDir, "downloads");
    internal static string SaveBackupDir => Path.Combine(DataDir, "save-backups");
    internal static string WallpaperDir => Path.Combine(DataDir, "wallpapers");
    internal static string DefaultPortsDir => Path.Combine(DataDir, "ports");
    internal static string SettingsFile => Path.Combine(DataDir, "settings.json");
    internal static string DashboardCacheFile => Path.Combine(CacheDir, "dashboard.json");
    internal static string DashboardMetaFile => Path.Combine(CacheDir, "dashboard.meta.json");
    internal static string RemoteAdaptersFile => Path.Combine(CacheDir, "adapters.remote.json");
    internal static string LogFile => Path.Combine(LogDir, "launcher.log");

    private static string ResolveDataDir()
    {
        string? overridden = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA");
        if (!string.IsNullOrWhiteSpace(overridden) && Path.IsPathFullyQualified(overridden.Trim()))
            return Path.GetFullPath(overridden.Trim());

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local) || !Path.IsPathFullyQualified(local))
            local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
        return Path.Combine(local, "LauncherVI");
    }

    internal static string EnsureDir(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>"owner/name" -> folder-safe segment, never empty.</summary>
    internal static string RepoSegment(string? repo)
    {
        string text = UnsafeSegment.Replace((repo ?? "unknown").Trim(), "_");
        text = Whitespace.Replace(text, "_");
        if (text.Length > 96)
            text = text[..96];
        return string.IsNullOrWhiteSpace(text) ? "unknown" : text;
    }

    /// <summary>Lowercase file-name safe slug, used for icon cache and port ids.</summary>
    internal static string Slugify(string? value)
    {
        string text = SlugNoise.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), "-");
        text = SlugTrim.Replace(text, "");
        if (text.Length > 64)
            text = text[..64];
        return string.IsNullOrWhiteSpace(text) ? "port" : text;
    }

    /// <summary>Absolute path inside <paramref name="root"/>; rejects traversal and rooted escapes.</summary>
    internal static bool TryResolveInside(string root, string candidate, out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(candidate))
            return false;

        string fullRoot;
        string fullPath;
        try
        {
            fullRoot = Path.GetFullPath(root);
            fullPath = Path.GetFullPath(Path.Combine(fullRoot, candidate));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!IsInside(fullRoot, fullPath))
            return false;
        resolved = fullPath;
        return true;
    }

    /// <summary>True when <paramref name="child"/> is <paramref name="parent"/> or below it.</summary>
    internal static bool IsInside(string parent, string child)
    {
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(child))
            return false;
        string a = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string b = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;
        return b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Rejects reparse points (symlink / junction) on any segment below <paramref name="root"/>.</summary>
    internal static bool HasReparsePoint(string root, string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string current = Path.GetFullPath(root);
            if (!IsInside(current, full))
                return true;

            while (current.Length < full.Length)
            {
                int next = full.IndexOf(Path.DirectorySeparatorChar, current.Length + 1);
                if (next < 0)
                    next = full.Length;
                current = full[..next];
                var info = new DirectoryInfo(current);
                if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return true;
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Human readable size used by settings rows.</summary>
    internal static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit += 1;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }

    /// <summary>Directory size with a hard entry cap so a runaway tree cannot hang the UI.</summary>
    internal static long DirSize(string dir, int maxEntries = 200_000)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return 0;

        long total = 0;
        int seen = 0;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0 && seen < maxEntries)
        {
            string current = stack.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    seen += 1;
                    if (seen >= maxEntries)
                        break;
                    try { total += new FileInfo(file).Length; }
                    catch (IOException) { }
                }
                foreach (string child in Directory.EnumerateDirectories(current))
                {
                    var info = new DirectoryInfo(child);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    stack.Push(child);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A protected subfolder simply does not contribute to the total.
            }
        }
        return total;
    }

    /// <summary>Best-effort delete; reparse points are unlinked, never followed.</summary>
    internal static void DeleteTree(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;
        try
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(dir);
                return;
            }
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Leaving a partially deleted folder is safer than throwing into a job.
        }
    }

    internal static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            CopyTree(dir, Path.Combine(destination, info.Name));
        }
    }

    /// <summary>Atomically replace a text file (write temp, then rename).</summary>
    internal static void WriteAllTextAtomic(string path, string content)
    {
        string directory = Path.GetDirectoryName(path) ?? DataDir;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temporary, content, new UTF8Encoding(false));
        try
        {
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
        }
    }

    /// <summary>Open a folder or URL with the shell; never throws into the UI.</summary>
    internal static void OpenExternal(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            // No handler registered: the caller already showed the path.
        }
    }

    internal static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path))
                Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }
}
