using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// Project icons.
/// Three sources, cheapest first: the shipped snapshot (offline first run), the
/// on-disk download cache, then the site. A missing icon is cosmetic, so nothing
/// here ever throws into the UI.
/// </summary>
internal static class LauncherIcons
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan Ttl = TimeSpan.FromDays(7);
    private static readonly string[] Extensions = [".png", ".jpg", ".webp", ".svg"];
    private static readonly Regex LogoPath = new(@"^/assets/logos/[A-Za-z0-9_.-]+\.(?:png|jpe?g|webp)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RepoPattern = new(
        @"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9_.-]{1,100}$", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> Memo = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    internal static string SeedDir => Path.Combine(AppContext.BaseDirectory, "Resources", "seed", "icons");

    /// <summary>Best local file for a repo, or an empty string when nothing is cached.</summary>
    internal static string Resolve(string repo, string logo = "")
    {
        if (string.IsNullOrWhiteSpace(repo))
            return string.Empty;

        lock (Gate)
        {
            if (Memo.TryGetValue(repo, out var cached))
                return cached;
        }

        string slug = LauncherPaths.Slugify(repo.Replace('/', '_'));
        string found = string.Empty;

        foreach (string extension in Extensions)
        {
            string downloaded = Path.Combine(LauncherPaths.IconCacheDir, slug + extension);
            if (File.Exists(downloaded))
            {
                found = downloaded;
                break;
            }
        }

        if (found.Length == 0)
        {
            foreach (string extension in Extensions)
            {
                string seeded = Path.Combine(SeedDir, slug + extension);
                if (File.Exists(seeded))
                {
                    found = seeded;
                    break;
                }
            }
        }

        lock (Gate)
        {
            if (Memo.Count > 600)
                Memo.Clear();
            Memo[repo] = found;
        }
        return found;
    }

    /// <summary>Two-character fallback shown when no icon exists.</summary>
    internal static string Initials(string? title)
    {
        string text = (title ?? string.Empty).Trim();
        if (text.Length == 0)
            return "?";
        var parts = text.Split([' ', '-', '_', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return (char.ToUpperInvariant(parts[0][0]).ToString() + char.ToUpperInvariant(parts[1][0])).Trim();
        return text.Length >= 2 ? text[..2].ToUpperInvariant() : text.ToUpperInvariant();
    }

    /// <summary>Download a missing icon; returns the local path or empty.</summary>
    internal static async Task<string> EnsureAsync(string repo, string logo, CancellationToken cancellation)
    {
        string existing = Resolve(repo, logo);
        if (existing.Length > 0 && IsFresh(existing))
            return existing;

        string? url = IconUrl(repo, logo);
        if (url is null)
            return existing;

        try
        {
            LauncherPaths.EnsureDir(LauncherPaths.IconCacheDir);
            string temporary = Path.Combine(LauncherPaths.IconCacheDir, LauncherPaths.Slugify(repo.Replace('/', '_')) + ".download");
            var result = await LauncherNet.DownloadAsync(url, temporary, MaxBytes, null, cancellation).ConfigureAwait(false);

            string extension = SniffExtension(result.File);
            string target = Path.Combine(LauncherPaths.IconCacheDir, LauncherPaths.Slugify(repo.Replace('/', '_')) + extension);
            File.Move(result.File, target, overwrite: true);

            lock (Gate)
                Memo.Remove(repo);
            return Resolve(repo, logo);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or OperationCanceledException or UnauthorizedAccessException)
        {
            LauncherLog.Write("icons", $"{repo} 图标获取失败：{error.Message}");
            return existing;
        }
    }

    private static bool IsFresh(string file)
    {
        try
        {
            return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < Ttl;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string SniffExtension(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> header = stackalloc byte[12];
            int read = stream.Read(header);
            if (read >= 8 && header[0] == 0x89 && header[1] == 0x50)
                return ".png";
            if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8)
                return ".jpg";
            if (read >= 12 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F')
                return ".webp";
            if (read >= 5 && header[0] == '<')
                return ".svg";
        }
        catch (IOException)
        {
        }
        return ".png";
    }

    private static string? IconUrl(string repo, string logo)
    {
        string origin = SiteOrigin(LauncherSettingsStore.Current.Cloud.DashboardUrl);
        if (!string.IsNullOrWhiteSpace(logo) && LogoPath.IsMatch(logo))
            return origin + logo;
        if (RepoPattern.IsMatch(repo))
            return $"{origin}/assets/repository-avatars/{repo.Split('/')[0].ToLowerInvariant()}";
        return null;
    }

    private static string SiteOrigin(string dashboardUrl)
    {
        if (Uri.TryCreate(dashboardUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo))
            return uri.GetLeftPart(UriPartial.Authority);
        return "https://vi.ramirinko.top";
    }

    /// <summary>
    /// 只清内存 memo，不碰磁盘。图标后台预热完成、或云档案刷新后调用：
    /// <see cref="Resolve"/> 会重新扫一遍缓存目录，列表就能读到刚下载的文件。
    /// </summary>
    internal static void ResetMemo()
    {
        lock (Gate)
            Memo.Clear();
    }

    /// <summary>
    /// 清内存 memo 并删掉整个图标缓存目录。这是“清除图标缓存”语义，
    /// 不要在预热完成后调用——那会把刚下载的图标删掉。
    /// </summary>
    internal static void ClearCache()
    {
        ResetMemo();
        LauncherPaths.DeleteTree(LauncherPaths.IconCacheDir);
    }

    internal static (string Dir, int Cached) Stats() => (LauncherPaths.IconCacheDir,
        Directory.Exists(LauncherPaths.IconCacheDir) ? Directory.GetFiles(LauncherPaths.IconCacheDir).Length : 0);
}
