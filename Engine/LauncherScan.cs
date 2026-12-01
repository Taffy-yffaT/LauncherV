using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// Shallow game-folder discovery.
/// The user's dump can live anywhere, but it is nearly always a folder named
/// after the game a couple of levels below a drive root. Hard caps keep this
/// fast and stop it touching network drives.
/// </summary>
internal static class LauncherScan
{
    internal const string GameExeName = "game_scarlett_master.exe";

    private static readonly Regex RootNoise = new(
        @"^\$|windows|program files|programdata|recovery|perflogs|system volume", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ChildNoise = new(
        @"node_modules|\.git|windows|program files|programdata|appdata|\$recycle", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal sealed class ScanResult
    {
        internal List<string> Found { get; } = [];
        internal int Visited { get; set; }
        internal bool TimedOut { get; set; }
    }

    /// <summary>Fixed local drives, e.g. C:\ and D:\ (network drives are skipped).</summary>
    internal static IEnumerable<string> LocalDrives()
    {
        for (int code = 'C'; code <= 'Z'; code += 1)
        {
            string root = $"{(char)code}:\\";
            DriveInfo info;
            try
            {
                info = new DriveInfo(root);
                if (!info.IsReady)
                    continue;
                if (info.DriveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.CDRom)
                    continue;
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
            {
                continue;
            }
            yield return root;
        }
    }

    /// <summary>Walk each fixed drive to a small depth looking for the game executable.</summary>
    internal static ScanResult FindGameDirs(int maxDepth = 2, int maxDirs = 6000, TimeSpan? timeout = null,
        Action<string>? onProgress = null, CancellationToken cancellation = default)
    {
        var result = new ScanResult();
        var started = DateTime.UtcNow;
        var budget = timeout ?? TimeSpan.FromSeconds(20);
        var queue = new Queue<(string Dir, int Depth)>();

        foreach (string drive in LocalDrives())
        {
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateDirectories(drive);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (string dir in entries)
            {
                if (RootNoise.IsMatch(Path.GetFileName(dir)))
                    continue;
                queue.Enqueue((dir, 1));
            }
        }

        while (queue.Count > 0)
        {
            if (DateTime.UtcNow - started > budget || result.Visited >= maxDirs)
            {
                result.TimedOut = true;
                break;
            }
            if (cancellation.IsCancellationRequested)
            {
                result.TimedOut = true;
                break;
            }

            var (dir, depth) = queue.Dequeue();
            result.Visited += 1;
            onProgress?.Invoke(dir);

            List<string> files;
            List<string> directories;
            try
            {
                files = Directory.EnumerateFiles(dir).ToList();
                directories = Directory.EnumerateDirectories(dir).ToList();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (files.Any(file => string.Equals(Path.GetFileName(file), GameExeName, StringComparison.OrdinalIgnoreCase)))
            {
                result.Found.Add(dir);
                continue;
            }

            if (depth >= maxDepth)
                continue;
            foreach (string child in directories)
            {
                if (ChildNoise.IsMatch(Path.GetFileName(child)))
                    continue;
                var info = new DirectoryInfo(child);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                queue.Enqueue((child, depth + 1));
            }
        }

        return result;
    }

    /// <summary>
    /// Cheap guess from an already known install: VIctory keeps its target in
    /// victory.toml, so a previously used port can tell us where the dump lives.
    /// </summary>
    internal static string ReadVictoryToml(string dir)
    {
        string file = Path.Combine(dir, "victory.toml");
        try
        {
            if (!File.Exists(file))
                return string.Empty;
            string text = File.ReadAllText(file);
            var match = Regex.Match(text, @"^\s*game_dir\s*=\s*['""](.+?)['""]", RegexOptions.Multiline);
            if (!match.Success)
                return string.Empty;
            string target = match.Groups[1].Value.Replace("\\\\", "\\");
            return Directory.Exists(target) || File.Exists(target) ? target : string.Empty;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>Validate a folder the user picked, and guess the executable inside it.</summary>
    internal static (bool Ok, string Error, string Exe) ValidateGameDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir))
            return (false, "请选择一个绝对路径的游戏目录", string.Empty);
        if (!Directory.Exists(dir))
            return (false, "该目录不存在", string.Empty);

        string exe = LauncherLaunch.FindGameExe(dir);
        if (exe.Length == 0)
            return (true, "目录内没有找到 game_scarlett_master.exe，请手动指定启动程序", string.Empty);
        return (true, string.Empty, exe);
    }
}
