using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal enum VersionKind
{
    Unknown,
    Semver,
    Date,
    Build,
}

internal sealed class ParsedVersion
{
    internal string Raw { get; init; } = string.Empty;
    internal List<int> Numbers { get; init; } = [];
    internal DateTime? Date { get; init; }
    internal VersionKind Kind { get; init; } = VersionKind.Unknown;
}

internal sealed class UpdateDiff
{
    internal bool HasUpdate { get; init; }
    internal string Current { get; init; } = string.Empty;
    internal string Latest { get; init; } = string.Empty;
    internal string Reason { get; init; } = string.Empty;
    internal AdapterRelease? Release { get; init; }
}

/// <summary>
/// Update engine: compares the version recorded for a deployed port against the
/// newest release of the same repository.
///
/// Version styles seen in the wild:
///   v2026.11.29.01                numbers [2026,11,29,1]  -> date
///   checkpoint-jogavel-2026-11-25 numbers [2026,11,25]    -> date
///   build-768                     numbers [768]           -> build
///   v0.5.8 / 0.1.0                numbers [0,5,8]         -> semver
///   local / ''                    no numbers              -> unknown
/// An unparseable version never becomes an update: comparison returns 0, so a
/// local build is never nagged about.
/// </summary>
internal static class LauncherUpdates
{
    private const int DateMinYear = 1900;
    private const int DefaultIntervalMinutes = 60;
    private const int MinIntervalMinutes = 5;
    private static readonly TimeSpan FallbackMinDelta = TimeSpan.FromMinutes(1);
    private static readonly Regex Digits = new(@"[0-9]+", RegexOptions.Compiled);

    internal static ParsedVersion ParseVersion(string? text)
    {
        string raw = text ?? string.Empty;
        var numbers = Digits.Matches(raw).Select(match =>
            int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0)
            .ToList();

        VersionKind kind = VersionKind.Unknown;
        if (numbers.Count >= 4 && numbers[0] >= DateMinYear)
            kind = VersionKind.Date;
        else if (Regex.IsMatch(raw, "build", RegexOptions.IgnoreCase))
            kind = VersionKind.Build;
        else if (numbers.Count is >= 1 and <= 3 && numbers.All(number => number < DateMinYear))
            kind = VersionKind.Semver;

        return new ParsedVersion
        {
            Raw = raw,
            Numbers = numbers,
            Date = ParseDateFromNumbers(numbers),
            Kind = kind,
        };
    }

    private static DateTime? ParseDateFromNumbers(IReadOnlyList<int> numbers)
    {
        if (numbers.Count < 3)
            return null;
        int year = numbers[0];
        int month = numbers[1];
        int day = numbers[2];
        if (year is < DateMinYear or > 9999 || month is < 1 or > 12 || day is < 1 or > 31)
            return null;
        try
        {
            var date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
            return date.Year == year && date.Month == month && date.Day == day ? date : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Numeric comparison with zero padding, so [1] and [1,0,0] are equal.</summary>
    private static int CompareNumbers(IReadOnlyList<int> left, IReadOnlyList<int> right)
    {
        int length = Math.Max(left.Count, right.Count);
        for (int index = 0; index < length; index += 1)
        {
            int a = index < left.Count ? left[index] : 0;
            int b = index < right.Count ? right[index] : 0;
            if (a != b)
                return a < b ? -1 : 1;
        }
        return 0;
    }

    /// <summary>Returns -1 / 0 / 1; 0 also means "impossible to tell".</summary>
    internal static int CompareVersions(string? left, string? right)
    {
        var a = ParseVersion(left);
        var b = ParseVersion(right);
        if (a.Numbers.Count == 0 || b.Numbers.Count == 0)
            return 0;

        // A date-style tag beats a plain semantic version, unless the "semver" is
        // really a date in disguise (first number looks like a year).
        if (a.Kind == VersionKind.Date && b.Kind == VersionKind.Semver && b.Numbers[0] < DateMinYear)
            return 1;
        if (b.Kind == VersionKind.Date && a.Kind == VersionKind.Semver && a.Numbers[0] < DateMinYear)
            return -1;

        return CompareNumbers(a.Numbers, b.Numbers);
    }

    internal static bool IsUnversioned(string? version)
    {
        string text = (version ?? string.Empty).Trim();
        return text.Length == 0 || string.Equals(text, "local", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Decide whether one deployed port has an update.</summary>
    internal static UpdateDiff DiffRelease(InstalledPort? entry, IReadOnlyList<AdapterRelease>? releases)
    {
        string current = entry?.Version ?? string.Empty;
        var release = releases is null ? null : LauncherDeploy.PickRelease(releases);
        if (release is null)
            return new UpdateDiff { Current = current, Reason = "没有可用的发布版本" };

        string latest = release.Tag ?? string.Empty;

        // First time this repo is recorded (or a local build): never auto-overwrite.
        if (IsUnversioned(current))
            return new UpdateDiff { Current = current, Latest = latest, Reason = "首次记录版本", Release = release };

        int comparison = CompareVersions(latest, current);
        if (comparison > 0)
            return new UpdateDiff { HasUpdate = true, Current = current, Latest = latest, Reason = "有新版本", Release = release };
        if (comparison < 0)
            return new UpdateDiff { Current = current, Latest = latest, Reason = "本地版本更新", Release = release };

        // Numbers equal but tags differ (re-published build): fall back to
        // timestamps, but only with a real margin.
        if (!string.Equals(latest, current, StringComparison.Ordinal) &&
            DateTime.TryParse(release.PublishedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var published) &&
            DateTime.TryParse(entry?.DeployedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var deployed) &&
            published - deployed > FallbackMinDelta)
        {
            return new UpdateDiff { HasUpdate = true, Current = current, Latest = latest, Reason = "发布页有更新的构建", Release = release };
        }

        return new UpdateDiff { Current = current, Latest = latest, Reason = "已是最新", Release = release };
    }

    /// <summary>Bytes to download for a release: the best artifact, else the sum of assets.</summary>
    internal static long ReleaseSize(AdapterRelease? release)
    {
        var assets = release?.Assets ?? [];
        if (assets.Count == 0)
            return 0;
        var adapter = new LauncherAdapter();
        var picked = LauncherDeploy.PickAsset(assets, adapter);
        if (picked is not null && picked.Size > 0)
            return picked.Size;
        return assets.Sum(asset => asset.Size);
    }

    /// <summary>Should the automatic check run now?</summary>
    internal static bool ShouldCheck(LauncherSettings settings, DateTime? now = null)
    {
        if (!settings.Updates.AutoCheck)
            return false;

        string lastCheckAt = settings.Updates.LastCheckAt;
        if (lastCheckAt.Length == 0)
            return true;
        if (!DateTime.TryParse(lastCheckAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var last))
            return true;

        int interval = settings.Updates.IntervalMinutes > 0 ? settings.Updates.IntervalMinutes : DefaultIntervalMinutes;
        interval = Math.Max(MinIntervalMinutes, interval);
        return (now ?? DateTime.UtcNow) - last >= TimeSpan.FromMinutes(interval);
    }

    /// <summary>
    /// Check every deployed port against GitHub and persist the result.
    /// Ports the user brought in locally ("adopt") are never part of cloud updates.
    /// </summary>
    internal static async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellation, Action<string>? log = null,
        bool includeSourceBuilds = true)
    {
        var settings = LauncherSettingsStore.Current;
        var result = new UpdateCheckResult { CheckedAt = DateTime.UtcNow.ToString("o") };
        int skipped = 0;
        // 源码编译功能已移除：第三个参数只为保持既有调用签名，不再影响检查范围。
        _ = includeSourceBuilds;

        foreach (var (repo, entry) in settings.Installed.ToArray())
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.IsAdopted)
                continue;
            // 历史遗留的源码编译端口没有可对比的 Release，直接跳过。
            if (entry.IsBuilt)
                continue;

            result.CheckedCount += 1;
            try
            {
                var releases = await LauncherDeploy.FetchReleasesAsync(repo, cancellation).ConfigureAwait(false);
                var diff = DiffRelease(entry, releases);
                if (diff.Release is null)
                {
                    skipped += 1;
                    continue;
                }
                if (!diff.HasUpdate)
                    continue;

                var asset = LauncherDeploy.PickAsset(diff.Release.Assets, new LauncherAdapter());
                result.Updates.Add(new UpdateCandidate
                {
                    Repo = repo,
                    Title = diff.Release.Name,
                    CurrentVersion = diff.Current,
                    LatestVersion = diff.Latest,
                    PublishedAt = diff.Release.PublishedAt,
                    AssetName = asset?.Name ?? string.Empty,
                    AssetUrl = asset?.Url ?? string.Empty,
                    AssetSize = asset?.Size ?? 0,
                });
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or ArgumentException
                                              or IOException or OperationCanceledException)
            {
                log?.Invoke($"{repo} 检查失败：{error.Message}");
            }
        }

        result.Updates = result.Updates
            .OrderByDescending(update => ParseDate(update.PublishedAt))
            .ToList();

        settings.Updates.LastCheckAt = result.CheckedAt;
        settings.Updates.LastResult = result;
        LauncherSettingsStore.Save(settings);
        log?.Invoke(FormatSummary(result.Updates));
        if (skipped > 0)
            log?.Invoke($"{skipped} 个仓库没有可用的发布版本，已跳过");
        return result;
    }

    private static DateTime ParseDate(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : DateTime.MinValue;

    /// <summary>One-line summary for the UI.</summary>
    internal static string FormatSummary(IReadOnlyList<UpdateCandidate> updates)
    {
        if (updates.Count == 0)
            return "所有仓库都是最新版本";

        var shown = updates.Take(3)
            .Select(update => update.LatestVersion.Length > 0 ? $"{update.Repo} {update.LatestVersion}" : update.Repo);
        string tail = updates.Count > 3 ? " 等" : string.Empty;
        return $"{updates.Count} 个仓库有新版本：{string.Join('、', shown)}{tail}";
    }

    /// <summary>Apply one update by redeploying the port from the newest release.</summary>
    internal static async Task<DeployOutcome> ApplyAsync(LauncherJob job, string repo, LauncherAdapterRegistry registry,
        LauncherCatalog catalog, CancellationToken cancellation)
    {
        var adapter = registry.Get(repo);
        if (adapter is null)
            return new DeployOutcome { Error = "没有该仓库的适配配置" };

        // 源码编译功能已移除：所有端口都按 Release 产物重新部署。
        DeployOutcome outcome = await LauncherDeploy.DeployAsync(job, adapter, catalog, preferGithub: true, cancellation)
            .ConfigureAwait(false);

        if (outcome.Ok)
        {
            var settings = LauncherSettingsStore.Current;
            if (settings.Precompile.ClearOnVersionChange && settings.SeenVersions.TryGetValue(repo, out var seen) &&
                seen.Length > 0 && !string.Equals(seen, outcome.Port?.Version, StringComparison.Ordinal))
            {
                job.Log($"版本 {seen} → {outcome.Port?.Version}，清理旧着色器缓存", "warn");
                LauncherPrecompile.ClearCache(settings, repo);
            }
        }
        return outcome;
    }
}
