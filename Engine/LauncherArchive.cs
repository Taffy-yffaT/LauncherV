using System.IO;
using System.IO.Compression;

namespace LauncherVI.Engine;

/// <summary>
/// Archive extraction for release assets.
/// Zip is handled in managed code with explicit limits (entry count, expanded
/// size, path traversal, reparse points); tar/7z fall back to the bundled
/// Windows <c>tar.exe</c>, which also reads zip.
/// </summary>
internal static class LauncherArchive
{
    internal const int MaxEntries = 60_000;
    internal const long MaxExpandedBytes = 24L * 1024 * 1024 * 1024;

    internal static string KindOf(string? name)
    {
        string lower = (name ?? string.Empty).ToLowerInvariant();
        if (lower.EndsWith(".zip")) return "zip";
        if (lower.EndsWith(".7z")) return "7z";
        if (lower.EndsWith(".tar.gz") || lower.EndsWith(".tgz")) return "tar.gz";
        if (lower.EndsWith(".tar")) return "tar";
        if (lower.EndsWith(".exe") || lower.EndsWith(".msi")) return "installer";
        if (lower.EndsWith(".rar")) return "rar";
        return "other";
    }

    internal static bool IsExtractable(string? name) => KindOf(name) is "zip" or "7z" or "tar.gz" or "tar";

    /// <summary>
    /// Extract <paramref name="archive"/> into <paramref name="destination"/>.
    /// Returns the list of files written, relative to the destination.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ExtractAsync(string archive, string destination,
        Action<string>? log, CancellationToken cancellation)
    {
        LauncherPaths.EnsureDir(destination);
        string kind = KindOf(archive);
        return kind switch
        {
            "zip" => await ExtractZipAsync(archive, destination, log, cancellation).ConfigureAwait(false),
            "7z" or "tar.gz" or "tar" => await ExtractWithTarAsync(archive, destination, log, cancellation).ConfigureAwait(false),
            _ => throw new NotSupportedException($"不支持的压缩格式：{Path.GetExtension(archive)}"),
        };
    }

    private static async Task<IReadOnlyList<string>> ExtractZipAsync(string archive, string destination,
        Action<string>? log, CancellationToken cancellation)
    {
        var written = new List<string>();
        long total = 0;
        int entries = 0;

        using var zip = ZipFile.OpenRead(archive);
        string root = Path.GetFullPath(destination);
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            entries += 1;
            if (entries > MaxEntries)
                throw new InvalidDataException($"压缩包条目超过上限（{MaxEntries}）");

            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(relative))
                continue;

            string target;
            try
            {
                target = Path.GetFullPath(Path.Combine(root, relative));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException($"压缩包内路径无效：{entry.FullName}", error);
            }

            if (!LauncherPaths.IsInside(root, target))
                throw new InvalidDataException($"压缩包包含越界路径：{entry.FullName}");

            if (relative.EndsWith(Path.DirectorySeparatorChar) || entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            total += entry.Length;
            if (total > MaxExpandedBytes)
                throw new InvalidDataException($"解压后体积超过上限（{LauncherPaths.FormatBytes(MaxExpandedBytes)}）");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var input = entry.Open())
            await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await input.CopyToAsync(output, cancellation).ConfigureAwait(false);
            }

            // Clear the read-only / hidden attributes some publishers set on their assets.
            try
            {
                var info = new FileInfo(target);
                if (info.Attributes.HasFlag(FileAttributes.ReadOnly))
                    info.Attributes &= ~FileAttributes.ReadOnly;
            }
            catch (IOException) { }

            written.Add(Path.GetRelativePath(root, target));
        }

        log?.Invoke($"解压完成：{written.Count} 个文件");
        return written;
    }

    private static async Task<IReadOnlyList<string>> ExtractWithTarAsync(string archive, string destination,
        Action<string>? log, CancellationToken cancellation)
    {
        string tar = LauncherProcess.SystemTool("tar.exe") ?? "tar";
        var result = await LauncherProcess.RunAsync(tar, ["-xf", archive, "-C", destination],
            TimeSpan.FromMinutes(10), destination, cancellation, onLine: log).ConfigureAwait(false);
        if (!result.Ok)
        {
            var retry = await LauncherProcess.RunAsync(tar, ["-xf", archive, "-C", destination, "--force-local"],
                TimeSpan.FromMinutes(10), destination, cancellation, onLine: log).ConfigureAwait(false);
            if (!retry.Ok)
                throw new InvalidOperationException($"解压失败：{LauncherProcess.FirstLine(retry.Combined)}");
        }

        var written = new List<string>();
        string root = Path.GetFullPath(destination);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    written.Add(Path.GetRelativePath(root, file));
                    if (written.Count > MaxEntries)
                        break;
                }
                foreach (string dir in Directory.EnumerateDirectories(current))
                {
                    var info = new DirectoryInfo(dir);
                    if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        stack.Push(dir);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        log?.Invoke($"解压完成：{written.Count} 个文件");
        return written;
    }

    /// <summary>
    /// When an archive wraps everything in one folder, treat that folder as the root.
    /// Returns the directory the caller should treat as the port root.
    /// </summary>
    internal static string ResolvePortRoot(string extractedDir, IReadOnlyList<string> files)
    {
        if (files.Count == 0)
            return extractedDir;

        var firstSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            int index = file.IndexOf(Path.DirectorySeparatorChar);
            if (index <= 0)
                return extractedDir;
            firstSegments.Add(file[..index]);
            if (firstSegments.Count > 1)
                return extractedDir;
        }

        if (firstSegments.Count != 1)
            return extractedDir;

        string only = Path.Combine(extractedDir, firstSegments.First());
        return Directory.Exists(only) ? only : extractedDir;
    }
}
