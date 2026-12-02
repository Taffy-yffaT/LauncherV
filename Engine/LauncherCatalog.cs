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

    /// <summary>
    /// 官网档案承认的显卡品牌键（nvidia / amd / intel，按官网顺序）。
    /// 只从 <c>projects[].tags</c> 折出来，不按仓库名或描述推断。
    /// </summary>
    internal IReadOnlyList<string> Brands { get; init; } = [];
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
    // 兜底文案：只在云档案缺少 types / statuses 标签表时使用，取官网文档里的同一套说法，
    // 不另起本地叫法（见 api/dashboard 的 types、statuses 两块）。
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
        ["early"] = "早期或暂停",
        ["tool"] = "辅助工具",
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

    // 云档案自带的类型 / 状态标签表；每次换档案整体替换引用，读侧不必加锁。
    private IReadOnlyDictionary<string, string> _typeLabels = TypeLabels;
    private IReadOnlyDictionary<string, string> _statusLabels = StatusLabels;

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
            ApplyLabelMaps(obj);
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
                    ApplyLabelMaps(obj);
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
                ApplyLabelMaps(parsed);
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
        string type = project["type"]?.GetValue<string>() ?? "runner";
        var installed = settings.FindInstalled(repo);

        // 档案标签优先，适配清单补缺（部署清单里的 tags 与档案同源，仅用于补上档案没写的项）。
        var tags = ReadStrings(project["tags"]);
        if (adapter is not null)
        {
            foreach (string tag in adapter.Tags)
            {
                if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                    tags.Add(tag);
            }
        }

        return new CatalogProject
        {
            Repo = repo,
            Title = project["title"]?.GetValue<string>() is { Length: > 0 } title ? title : adapter?.Title ?? repo,
            Status = status,
            // 名称/描述/状态一律用官网文档里的字段与标签表，本地没有第二套叫法。
            StatusLabel = project["statusLabel"]?.GetValue<string>() is { Length: > 0 } statusLabel
                ? statusLabel
                : _statusLabels.GetValueOrDefault(status, StatusLabels.GetValueOrDefault(status, status)),
            TypeLabel = project["typeLabel"]?.GetValue<string>() is { Length: > 0 } typeLabel
                ? typeLabel
                : _typeLabels.GetValueOrDefault(type, TypeLabels.GetValueOrDefault(type, type)),
            Summary = project["summary"]?.GetValue<string>() ?? adapter?.Summary ?? string.Empty,
            Approach = project["approach"]?.GetValue<string>() ?? string.Empty,
            State = project["state"]?.GetValue<string>() ?? string.Empty,
            Progress = project["progress"]?.GetValue<string>() ?? string.Empty,
            Game = project["game"]?.GetValue<string>() ?? string.Empty,
            Tags = tags,
            Brands = LauncherRepositoryBrands.FromTags(tags),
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

    /// <summary>
    /// 可部署的仓库：适配清单里有 <c>deployable</c> 构建产物（Release 包或可直接下载的产物）的项目。
    /// 只做源码编译、或站内档案还没有适配器的项目不进仓库选择器。
    /// </summary>
    internal IReadOnlyList<CatalogProject> DeployableProjects() =>
        Projects().Where(project => project.Deployable).ToList();

    /// <summary>把云档案的 <c>types</c> / <c>statuses</c> 标签表读成 key → label。</summary>
    private void ApplyLabelMaps(JsonNode? document)
    {
        var root = document as JsonObject;
        _typeLabels = ReadLabelMap(root?["types"]) is { Count: > 0 } types ? types : TypeLabels;
        _statusLabels = ReadLabelMap(root?["statuses"]) is { Count: > 0 } statuses ? statuses : StatusLabels;
    }

    private static Dictionary<string, string> ReadLabelMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node is not JsonObject entries)
            return map;
        foreach (var (key, value) in entries)
        {
            if (value is JsonObject entry && entry["label"]?.GetValue<string>() is { Length: > 0 } label)
                map[key] = label;
        }
        return map;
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

/// <summary>
/// 官网工程档案的显卡品牌分类。
/// 品牌键与显示名照官网 <c>gta6-pc-port-dashboard/app.js</c> 的
/// <c>ARCHIVE_TAG_LABELS = { nvidia: 'NVIDIA', amd: 'AMD', intel: 'Intel' }</c>，
/// 判据只取 <c>projects[].tags</c>（标签先 trim 再转小写比较，与官网
/// <c>projectTagKeys</c> 一致），不按仓库名或描述推断品牌。
/// </summary>
internal static class LauncherRepositoryBrands
{
    internal const string Nvidia = "nvidia";
    internal const string Amd = "amd";
    internal const string Intel = "intel";

    /// <summary>官网标签顺序：NVIDIA → AMD → Intel。</summary>
    internal static readonly string[] Order = [Nvidia, Amd, Intel];

    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        [Nvidia] = "NVIDIA",
        [Amd] = "AMD",
        [Intel] = "Intel",
    };

    /// <summary>标签显示名；NVIDIA / AMD / Intel 在各语言下同为官网写法。</summary>
    internal static string LabelOf(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return string.Empty;
        return Labels.TryGetValue(key!, out string? label) ? label : string.Empty;
    }

    internal static bool IsKnown(string? key) => key is not null && Labels.ContainsKey(key);

    /// <summary>把一组标签折成官网承认的品牌键，按官网顺序去重返回。</summary>
    internal static List<string> FromTags(IEnumerable<string>? tags)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (tags is not null)
        {
            foreach (string tag in tags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                    continue;
                string key = tag.Trim().ToLowerInvariant();
                if (Labels.ContainsKey(key))
                    seen.Add(key);
            }
        }
        return Order.Where(seen.Contains).ToList();
    }
}

/// <summary>
/// 本机显卡品牌探测（只读）：注册表里显示适配器类
/// <c>HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-...}</c> 下的 0000…0010 子键，
/// 读 <c>ProviderName</c> / <c>DriverDesc</c>。虚拟显示适配器（串流屏、基础显示）不算本机显卡。
/// 多卡（笔记本核显 + 独显）按 NVIDIA → AMD → Intel 取独显优先。
/// </summary>
internal static class LauncherGpuVendors
{
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static readonly string[] VirtualMarkers =
    [
        "Virtual", "Remote", "Basic Display", "Basic Render", "Indirect Display",
        "GameViewer", "Parsec", "Sunshine", "Spacedesk", "IddCx",
    ];

    /// <summary>本机显卡品牌键（nvidia / amd / intel）；识别不出时返回空字符串。</summary>
    internal static string Detect()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (root is null)
                return string.Empty;
            foreach (string name in root.GetSubKeyNames())
            {
                if (name.Length != 4 || !name.All(char.IsAsciiDigit))
                    continue;
                using var adapter = root.OpenSubKey(name);
                if (adapter is null)
                    continue;
                string text = $"{adapter.GetValue("ProviderName")} {adapter.GetValue("DriverDesc")}".Trim();
                string vendor = VendorOf(text);
                if (vendor.Length > 0)
                    found.Add(vendor);
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException
                                          or PlatformNotSupportedException)
        {
            LauncherLog.Write("gpu", $"读取显卡品牌失败：{error.Message}");
        }
        return LauncherRepositoryBrands.Order.FirstOrDefault(found.Contains) ?? string.Empty;
    }

    private static string VendorOf(string text)
    {
        if (text.Length == 0)
            return string.Empty;
        if (VirtualMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return string.Empty;
        if (text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            return LauncherRepositoryBrands.Nvidia;
        if (text.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("ATI Technologies", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("AMD", StringComparison.OrdinalIgnoreCase))
            return LauncherRepositoryBrands.Amd;
        if (text.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            return LauncherRepositoryBrands.Intel;
        return string.Empty;
    }

    /// <summary>
    /// 本机是否有 Blackwell 架构的 N 卡（RTX 50 系）。只有这一代原生支持 2 倍以上多帧生成，
    /// 所以帧生成倍率档位要用它来决定提示是「可用」还是「可能不生效」。
    /// 识别依据是驱动描述里的型号串（RTX 50xx / B100 等），取不到就按「未知」处理。
    /// </summary>
    internal static bool HasBlackwell
    {
        get
        {
            lock (BlackwellGate)
            {
                if (BlackwellCache is bool cached)
                    return cached;
                bool found = DetectBlackwell();
                BlackwellCache = found;
                return found;
            }
        }
    }

    private static readonly object BlackwellGate = new();
    private static bool? BlackwellCache;

    private static bool DetectBlackwell()
    {
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (root is null)
                return false;
            foreach (string name in root.GetSubKeyNames())
            {
                if (name.Length != 4 || !name.All(char.IsAsciiDigit))
                    continue;
                using var adapter = root.OpenSubKey(name);
                if (adapter is null)
                    continue;
                string text = $"{adapter.GetValue("ProviderName")} {adapter.GetValue("DriverDesc")}".Trim();
                if (VirtualMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
                    !text.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                    continue;
                // RTX 50 系型号：RTX 5050/5060/5070/5080/5090 及其 Ti/Super 变体。
                if (BlackwellModel.IsMatch(text))
                    return true;
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException
                                          or PlatformNotSupportedException)
        {
            LauncherLog.Write("gpu", $"读取 Blackwell 型号失败：{error.Message}");
        }
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex BlackwellModel =
        new(@"RTX\s*50[5-9]0|RTX\s*50\d0\s*(Ti|SUPER)|Blackwell",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.Compiled);
}

/// <summary>
/// 仓库选择器的品牌勾选状态。单独存一个文件，避免动 settings.json 的结构：
/// <c>source</c> 为 <c>gpu</c> 表示还停留在“按本机显卡初始化”的结果，
/// <c>user</c> 表示用户自己勾选过并保存，之后不再被显卡探测覆盖。
/// </summary>
internal sealed class RepositoryBrandFilterState
{
    public bool Initialized { get; set; }

    /// <summary><c>gpu</c> = 首次按本机显卡初始化；<c>user</c> = 用户明确保存过。</summary>
    public string Source { get; set; } = "user";

    /// <summary>初始化时读到的本机品牌，只用于诊断。</summary>
    public string Detected { get; set; } = string.Empty;

    /// <summary>勾选的品牌键（nvidia / amd / intel）；空集合表示不限品牌。</summary>
    public List<string> Brands { get; set; } = [];

    internal bool IsUserChoice() => string.Equals(Source, "user", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 仓库品牌筛选的读写。第一次运行按本机显卡品牌勾选，落盘后再启动就尊重保存的选择
/// （包括用户把所有品牌都取消、也就是“不限品牌”这种空集合）。
/// </summary>
internal static class LauncherRepositoryFilterStore
{
    private const int MaxBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 8,
    };

    private static readonly object Gate = new();
    private static RepositoryBrandFilterState? _cached;

    internal static string FilePath => Path.Combine(LauncherPaths.DataDir, "repository-filter.json");

    internal static RepositoryBrandFilterState Current
    {
        get
        {
            lock (Gate)
                return _cached ??= Load();
        }
    }

    /// <summary>当前勾选的品牌键；空集合 = 不限品牌。</summary>
    internal static IReadOnlyList<string> SelectedBrands => Current.Brands;

    /// <summary>用户勾选或取消品牌后立即落盘，此后不再按显卡重新初始化。</summary>
    internal static void SaveUserBrands(IEnumerable<string> brands)
    {
        lock (Gate)
        {
            var previous = _cached ?? Load();
            var state = new RepositoryBrandFilterState
            {
                Initialized = true,
                Source = "user",
                Detected = previous.Detected,
                Brands = LauncherRepositoryBrands.FromTags(brands),
            };
            _cached = state;
            Write(state);
        }
    }

    private static RepositoryBrandFilterState Load()
    {
        var saved = Read();
        // 已经初始化过、而且不是“显卡没认出来”的那种空初始化 → 保留用户选择。
        if (saved is not null && saved.Initialized &&
            !(string.Equals(saved.Source, "gpu", StringComparison.OrdinalIgnoreCase) && saved.Brands.Count == 0))
        {
            if (string.IsNullOrWhiteSpace(saved.Source))
                saved.Source = "user";
            return saved;
        }

        // 首次初始化：按本机显卡品牌勾选。
        string detected = LauncherGpuVendors.Detect();
        var seeded = new RepositoryBrandFilterState
        {
            Initialized = true,
            Source = "gpu",
            Detected = detected,
        };
        if (detected.Length > 0)
            seeded.Brands.Add(detected);
        string detectedLabel = detected.Length > 0 ? detected : "未识别";
        LauncherLog.Write("repository", $"仓库品牌筛选初始化：本机显卡 {detectedLabel}");
        Write(seeded);
        return seeded;
    }

    private static RepositoryBrandFilterState? Read()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;
            if (new FileInfo(FilePath).Length > MaxBytes)
                return null;
            var parsed = JsonSerializer.Deserialize<RepositoryBrandFilterState>(File.ReadAllText(FilePath), Json);
            if (parsed is null)
                return null;
            parsed.Brands = LauncherRepositoryBrands.FromTags(parsed.Brands);
            return parsed;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            LauncherLog.Write("repository", $"读取仓库品牌筛选失败：{error.Message}");
            return null;
        }
    }

    private static void Write(RepositoryBrandFilterState state)
    {
        try
        {
            LauncherPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(state, Json));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LauncherLog.Write("repository", $"写入仓库品牌筛选失败：{error.Message}");
        }
    }
}

