using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class NewsItem
{
    internal string Id { get; init; } = string.Empty;
    internal string Date { get; init; } = string.Empty;
    internal string Timestamp { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal string Repo { get; init; } = string.Empty;
    internal string Kind { get; init; } = "milestone";
    internal string KindLabel { get; init; } = "动态";
    internal string Url { get; init; } = string.Empty;
    internal bool Correction { get; init; }
    internal string DateLabel { get; init; } = string.Empty;
}

/// <summary>
/// The site news feed, built from the dashboard timeline.
/// Only the entries the archive actually carries; nothing is invented.
/// </summary>
internal static class LauncherNews
{
    private static readonly Dictionary<string, string> KindLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["milestone"] = "进展",
        ["release"] = "发布",
        ["correction"] = "更正",
        ["news"] = "动态",
        ["tool"] = "工具",
    };
    private static readonly Regex RepoPattern = new(@"^[^/\s]+/[^/\s]+$", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    internal static IReadOnlyList<NewsItem> Build(JsonArray? timeline, int limit, int days, string generatedAt = "")
    {
        var items = new List<NewsItem>();
        if (timeline is null)
            return items;

        DateTime cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, days));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;

        foreach (var node in timeline)
        {
            index += 1;
            if (node is not JsonObject entry)
                continue;

            string title = CleanTitle(entry);
            if (title.Length == 0)
                continue;

            string rawDate = entry["date"]?.GetValue<string>() ?? string.Empty;
            DateTime parsed = ParseDate(rawDate);
            if (parsed != default && parsed.ToUniversalTime() < cutoff)
                continue;

            string date = rawDate.Length >= 10 ? rawDate[..10] : rawDate;
            string key = $"{date}|{title}";
            if (!seen.Add(key))
                continue;

            string repo = entry["repo"]?.GetValue<string>()?.Trim() ?? string.Empty;
            if (!RepoPattern.IsMatch(repo))
                repo = string.Empty;

            string kind = entry["kind"]?.GetValue<string>() ?? "milestone";
            string id = entry["id"]?.GetValue<string>() is { Length: > 0 } value ? value : $"{date}-{index}";
            string url = entry["url"]?.GetValue<string>() is { Length: > 0 } link
                ? link
                : repo.Length > 0 ? $"https://github.com/{repo}" : "https://vi.ramirinko.top/";

            items.Add(new NewsItem
            {
                Id = id,
                Date = date,
                Timestamp = rawDate,
                Title = title,
                Repo = repo,
                Kind = kind,
                KindLabel = KindLabels.GetValueOrDefault(kind, "动态"),
                Url = url,
                Correction = entry["correction"]?.GetValue<bool>() ?? false,
                DateLabel = DateLabel(date),
            });
        }

        return items.OrderByDescending(item => ParseDate(item.Timestamp)).Take(Math.Max(1, limit)).ToList();
    }

    private static string CleanTitle(JsonObject entry)
    {
        string title = entry["title"]?.GetValue<string>() ?? string.Empty;
        if (title.Trim().Length == 0 && entry["translations"] is JsonObject translations &&
            translations["zh"] is JsonObject zh)
            title = zh["title"]?.GetValue<string>() ?? string.Empty;
        return Whitespace.Replace(title.Trim(), " ") is var cleaned && cleaned.Length > 220
            ? cleaned[..220]
            : cleaned;
    }

    private static DateTime ParseDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return default;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : default;
    }

    /// <summary>"今天" / "昨天" / "N 天前" / "MM-DD" for a timeline heading.</summary>
    internal static string DateLabel(string date)
    {
        if (DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
        {
            int diff = (int)(DateTime.Today - parsed.Date).TotalDays;
            if (diff == 0) return "今天";
            if (diff == 1) return "昨天";
            if (diff is > 1 and < 7) return $"{diff} 天前";
            return parsed.ToString("MM-dd", CultureInfo.InvariantCulture);
        }
        return date;
    }

    /// <summary>Group the feed under date headings, newest first.</summary>
    internal static IReadOnlyList<(string Date, string Label, List<NewsItem> Items)> Group(IEnumerable<NewsItem> items)
    {
        var groups = new List<(string Date, string Label, List<NewsItem> Items)>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            string key = string.IsNullOrWhiteSpace(item.Date) ? "未知日期" : item.Date;
            if (!index.TryGetValue(key, out int position))
            {
                position = groups.Count;
                index[key] = position;
                groups.Add((key, DateLabel(key), []));
            }
            groups[position].Items.Add(item);
        }
        return groups;
    }
}
