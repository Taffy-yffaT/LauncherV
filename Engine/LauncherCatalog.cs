using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Engine;

/// <summary>One project record from the site archive, joined with its adapter.</summary>
internal sealed class CatalogProject
{
    internal string Repo { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal string Status { get; init; } = "early";
    internal string StatusLabel { get; init; } = string.Empty;
    internal string TypeLabel { get; init; } = string.Empty;
    internal string Summary { get; init; } = string.Empty;
    internal string Approach { get; init; } = string.Empty;
    internal string State { get; init; } = string.Empty;
    internal string Progress { get; init; } = string.Empty;
    internal string Game { get; init; } = string.Empty;
    internal List<string> Tags { get; init; } = [];
    internal string Url { get; init; } = string.Empty;
    internal string Logo { get; init; } = string.Empty;
    internal int Stars { get; init; }
    internal int DaysSincePush { get; init; }
    internal bool Deployable { get; init; }
    internal bool Buildable { get; init; }
    internal string SkipReason { get; init; } = string.Empty;
    internal string Family { get; init; } = string.Empty;
    internal string FamilyLabel { get; init; } = string.Empty;
    internal LauncherAdapter? Adapter { get; init; }

    internal bool Installed { get; set; }
    internal string InstalledVersion { get; set; } = string.Empty;
    internal string IconPath { get; set; } = string.Empty;
}

/// <summary>
/// The cloud archive: the site's dashboard document (160 projects + timeline)
/// cached on disk with conditional requests, joined with the adapter registry.
/// A cached copy is always preferred over an empty screen — an offline launcher
/// must still show the catalogue.
/// </summary>
internal sealed class LauncherCatalog
{
    private const int MaxDashboardBytes = 24 * 1024 * 1024;
    private static readonly Dictionary<string, string> TypeLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["runner"] = "运行与适配",
        ["tool"] = "工具",
        ["resource"] = "资料",
        ["adjacent"] = "其他游戏参考",
    };
    private static readonly Dictionary<string, string> StatusLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["progress"] = "开发中",
        ["early"] = "早期",
        ["tool"] = "工具",
        ["reference"] = "参考资料",
    };
    private static readonly Dictionary<string, int> StatusRank = new(StringComparer.OrdinalIgnoreCase)
    {
        ["progress"] = 0,
        ["early"] = 1,
        ["reference"] = 2,
    };

    private readonly LauncherAdapterRegistry _registry;
    private readonly DashboardCache _cache = new();
    private readonly object _gate = new();
    private JsonObject? _dashboard;
    private bool _dashboardFromSeed;
    private string _dashboardError = string.Empty;

    internal LauncherCatalog(LauncherAdapterRegistry registry)
    {
        _registry = registry;
        LoadSeed();
        LoadCached();
    }

    internal string GeneratedAt { get { lock (_gate) return _dashboard?["generatedAt"]?.GetValue<string>() ?? string.Empty; } }
    internal bool UsingSeed { get { lock (_gate) return _dashboardFromSeed; } }
    internal string LastError { get { lock (_gate) return _dashboardError; } }
    internal bool HasDashboard { get { lock (_gate) return _dashboard is not null; } }

    /// <summary>HTTP cache metadata for the archive, including when it was fetched.</summary>
    internal HttpCacheMeta CacheMeta() => _cache.ReadMeta();

    private void LoadSeed()
    {
        var seed = LauncherResources.ReadJson("LauncherVI.Engine.seed-dashboard.json");
        if (seed is not JsonObject obj)
            return;
        lock (_gate)
        {
            _dashboard = obj;
            _dashboardFromSeed = true;
        }
        LauncherLog.Write("catalog", "已载入内置云档案快照（离线可用）");
    }

    private void LoadCached()
    {
        string? body = _cache.ReadBody();
        if (string.IsNullOrWhiteSpace(body))
            return;
        try
        {
            var parsed = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
            if (parsed is JsonObject obj)
            {
                lock (_gate)
                {
                    _dashboard = obj;
                    _dashboardFromSeed = false;
                }
            }
        }
        catch (JsonException error)
        {
            LauncherLog.Write("catalog", $"缓存档案损坏：{error.Message}");
        }
    }

    /// <summary>
    /// Refresh the archive from the cloud endpoint.
    /// Never throws: on failure the cached or seeded copy stays in place.
    /// </summary>
    internal async Task<CatalogRefresh> RefreshAsync(bool force, CancellationToken cancellation)
    {
        var settings = LauncherSettingsStore.Current;
        string url = settings.Cloud.DashboardUrl;
        if (!LauncherNet.IsHttpsUrl(url))
            return new CatalogRefresh(false, true, false, "云档案地址必须是 HTTPS");

        var ttl = TimeSpan.FromMinutes(settings.Cloud.ManifestTtlMinutes);
        if (!force && _cache.IsFresh(ttl) && HasDashboard)
            return new CatalogRefresh(true, false, false, string.Empty);

        var meta = _cache.ReadMeta();
        try
        {
            var document = await LauncherNet.GetTextAsync(url, force ? null : meta, MaxDashboardBytes, cancellation,
                TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            if (!document.HasBody)
            {
                // 304: the cached body is still current, only the timestamp moves.
                _cache.Write(_cache.ReadBody() ?? "{}", new HttpCacheMeta
                {
                    ETag = meta.ETag,
                    LastModified = meta.LastModified,
                    FetchedAt = DateTime.UtcNow.ToString("o"),
                    Url = url,
                });
                lock (_gate)
                    _dashboardError = string.Empty;
                return new CatalogRefresh(true, true, false, string.Empty);
            }

            var parsed = JsonNode.Parse(document.Body, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })
                         ?? throw new InvalidDataException("云档案为空");
            if (parsed["projects"] is not JsonArray)
                throw new InvalidDataException("云档案缺少 projects 数组");

            var metaToWrite = document.Meta;
            metaToWrite.Url = url;
            _cache.Write(document.Body, metaToWrite);
            lock (_gate)
            {
                _dashboard = parsed as JsonObject;
                _dashboardFromSeed = false;
                _dashboardError = string.Empty;
            }
            LauncherLog.Write("catalog", $"云档案已更新：{(parsed["projects"] as JsonArray)?.Count ?? 0} 个项目");
            return new CatalogRefresh(true, false, false, string.Empty);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidDataException or OperationCanceledException
                                          or TaskCanceledException)
        {
            lock (_gate)
                _dashboardError = error.Message;
            LauncherLog.Write("catalog", $"刷新云档案失败：{error.Message}");
            return new CatalogRefresh(false, true, HasDashboard, error.Message);
        }
    }

    /// <summary>Every runner project, joined with the adapter registry and deploy state.</summary>
    internal IReadOnlyList<CatalogProject> Projects()
    {
        var settings = LauncherSettingsStore.Current;
        var adapters = _registry.List();
        var byRepo = new Dictionary<string, LauncherAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in adapters)
            byRepo[adapter.Repo] = adapter;

        var output = new List<CatalogProject>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        JsonArray? projects;
        lock (_gate)
            projects = _dashboard?["projects"] as JsonArray;

        foreach (var node in projects ?? [])
        {
            if (node is not JsonObject project)
                continue;
            string repo = project["repo"]?.GetValue<string>() ?? string.Empty;
            if (repo.Length == 0)
                continue;
            if (!string.Equals(project["type"]?.GetValue<string>(), "runner", StringComparison.OrdinalIgnoreCase))
                continue;

            byRepo.TryGetValue(repo, out var adapter);
            seen.Add(repo);
            output.Add(Decorate(project, adapter, settings));
        }

        // Adapters the site no longer lists must still be visible and deployable.
        foreach (var adapter in adapters)
        {
            if (seen.Contains(adapter.Repo))
                continue;
            output.Add(Decorate(new JsonObject
            {
                ["repo"] = adapter.Repo,
                ["title"] = adapter.Title,
                ["status"] = "progress",
                ["summary"] = adapter.Summary,
                ["tags"] = new JsonArray(adapter.Tags.Select(tag => (JsonNode?)JsonValue.Create(tag)).ToArray()),
            }, adapter, settings));
        }

        return output
            .OrderByDescending(project => project.Deployable)
            .ThenBy(project => StatusRank.GetValueOrDefault(project.Status, 3))
            .ThenByDescending(project => project.Stars)
            .ThenBy(project => project.Repo, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private CatalogProject Decorate(JsonObject project, LauncherAdapter? adapter, LauncherSettings settings)
    {
        string repo = project["repo"]?.GetValue<string>() ?? string.Empty;
        string status = project["status"]?.GetValue<string>() ?? "early";
        var installed = settings.FindInstalled(repo);

        return new CatalogProject
        {
            Repo = repo,
            Title = project["title"]?.GetValue<string>() is { Length: > 0 } title ? title : adapter?.Title ?? repo,
            Status = status,
            StatusLabel = project["statusLabel"]?.GetValue<string>() is { Length: > 0 } statusLabel
                ? statusLabel
                : StatusLabels.GetValueOrDefault(status, status),
            TypeLabel = TypeLabels.GetValueOrDefault(project["type"]?.GetValue<string>() ?? "runner", "运行与适配"),
            Summary = project["summary"]?.GetValue<string>() ?? adapter?.Summary ?? string.Empty,
            Approach = project["approach"]?.GetValue<string>() ?? string.Empty,
            State = project["state"]?.GetValue<string>() ?? string.Empty,
            Progress = project["progress"]?.GetValue<string>() ?? string.Empty,
            Game = project["game"]?.GetValue<string>() ?? string.Empty,
            Tags = ReadStrings(project["tags"]),
            Url = project["url"]?.GetValue<string>() is { Length: > 0 } url ? url : $"https://github.com/{repo}",
            Logo = project["logo"]?.GetValue<string>() ?? string.Empty,
            Stars = ReadStars(project["github"] as JsonObject),
            DaysSincePush = project["daysSincePush"]?.GetValue<int>() ?? 0,
            Deployable = adapter?.Deployable ?? false,
            Buildable = adapter?.Buildable ?? false,
            SkipReason = adapter?.SkipReason is { Length: > 0 } reason
                ? reason
                : "站内档案没有对应的可部署仓库",
            Family = adapter?.Family ?? string.Empty,
            FamilyLabel = adapter?.FamilyLabel ?? string.Empty,
            Adapter = adapter,
            Installed = installed is not null,
            InstalledVersion = installed?.Version ?? string.Empty,
            IconPath = LauncherIcons.Resolve(repo, project["logo"]?.GetValue<string>() ?? adapter?.Logo ?? string.Empty),
        };
    }

    private static int ReadStars(JsonObject? github)
    {
        if (github is null)
            return 0;
        var stars = github["stars"];
        if (stars is null)
            return 0;
        try { return stars.GetValue<int>(); }
        catch (Exception error) when (error is InvalidOperationException or FormatException) { return 0; }
    }

    private static List<string> ReadStrings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item?.GetValue<string>()).Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => text!).ToList()
            : [];

    internal CatalogProject? Find(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return null;
        return Projects().FirstOrDefault(project => string.Equals(project.Repo, repo, StringComparison.OrdinalIgnoreCase));
    }

    internal (int Total, int Deployable, int Installed, int Stars) Summary()
    {
        var projects = Projects();
        return (projects.Count,
            projects.Count(project => project.Deployable),
            projects.Count(project => project.Installed),
            projects.Sum(project => project.Stars));
    }

    /// <summary>The news timeline, normalised for the launcher panel.</summary>
    internal IReadOnlyList<NewsItem> News(int limit = 8, int days = 14)
    {
        JsonArray? timeline;
        string generatedAt;
        lock (_gate)
        {
            timeline = _dashboard?["timeline"] as JsonArray;
            generatedAt = _dashboard?["generatedAt"]?.GetValue<string>() ?? string.Empty;
        }
        return LauncherNews.Build(timeline, limit, days, generatedAt);
    }
}

internal readonly record struct CatalogRefresh(bool Ok, bool Cached, bool Stale, string Error);
