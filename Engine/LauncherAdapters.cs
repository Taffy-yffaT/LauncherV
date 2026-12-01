using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>A template item: a literal string, a conditional block, or an arg/value pair.</summary>
internal sealed class LaunchTemplateItem
{
    public string? Literal { get; init; }
    public string? When { get; init; }
    public List<LaunchTemplateItem>? Args { get; init; }
    public string? Arg { get; init; }
    public string? Value { get; init; }

    internal static List<LaunchTemplateItem> Parse(JsonNode? node)
    {
        var items = new List<LaunchTemplateItem>();
        if (node is not JsonArray array)
            return items;

        foreach (var child in array)
        {
            if (child is JsonValue value && value.TryGetValue<string>(out var text))
            {
                items.Add(new LaunchTemplateItem { Literal = text });
                continue;
            }
            if (child is not JsonObject obj)
                continue;

            items.Add(new LaunchTemplateItem
            {
                When = obj["when"]?.GetValue<string>(),
                Args = obj["args"] is JsonArray nested ? Parse(nested) : null,
                Arg = obj["arg"]?.GetValue<string>(),
                Value = obj["value"]?.GetValue<string>(),
            });
        }
        return items;
    }
}

/// <summary>One parameter a port exposes, described by the cloud archive.</summary>
internal sealed class AdapterParam
{
    internal string Key { get; init; } = string.Empty;
    internal string Label { get; init; } = string.Empty;
    internal string Type { get; init; } = "select";
    internal List<string> Options { get; init; } = [];
    internal JsonNode? Default { get; init; }
    internal double? Min { get; init; }
    internal double? Max { get; init; }
    internal string Env { get; init; } = string.Empty;
    internal string Note { get; init; } = string.Empty;
}

internal sealed class AdapterLaunch
{
    public string Exe { get; init; } = string.Empty;
    public List<LaunchTemplateItem> ArgsTemplate { get; init; } = [];
    public List<LaunchTemplateItem> AlwaysArgs { get; init; } = [];
    public List<string> SeriesArgs { get; init; } = [];
    public Dictionary<string, string> EnvParams { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    public bool SupportsSet { get; init; } = true;
    public bool GuiOnly { get; init; }
    public List<string> CacheEnvKeys { get; init; } = [];
    public bool Verified { get; init; }
    public string Notes { get; init; } = string.Empty;
}

/// <summary>
/// A source checkout a port needs around it. The port is told where the clone
/// lives through <see cref="Env"/>; <see cref="Marker"/> is the file that proves
/// a folder really is that checkout.
/// </summary>
internal sealed class AdapterClone
{
    internal string Marker { get; init; } = string.Empty;
    internal string Env { get; init; } = string.Empty;
    internal string Label { get; init; } = string.Empty;
    internal string Url { get; init; } = string.Empty;
    internal string Notes { get; init; } = string.Empty;
    internal List<string> EnginePaths { get; init; } = [];
    internal List<string> EngineArgsTemplate { get; init; } = [];
    internal string EngineNote { get; init; } = string.Empty;
}

internal sealed class AdapterPreload
{
    public string Exe { get; init; } = string.Empty;
    public List<LaunchTemplateItem> ArgsTemplate { get; init; } = [];
    public bool SupportsJobs { get; init; }
    public bool SupportsMode { get; init; }
    public List<string> CacheEnvKeys { get; init; } = [];
    public Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    public string Notes { get; init; } = string.Empty;
}

internal sealed class AdapterDeploy
{
    internal string Strategy { get; init; } = "zip-extract";
    internal string TargetSubdir { get; init; } = string.Empty;
    internal string Notes { get; init; } = string.Empty;
    internal bool StripRootDir { get; init; } = true;
    internal List<string> RequiredFiles { get; init; } = [];
}

internal sealed class AdapterAsset
{
    internal string Name { get; init; } = string.Empty;
    internal long Size { get; init; }
    internal string Url { get; init; } = string.Empty;
    internal string Kind { get; init; } = string.Empty;
}

internal sealed class AdapterRelease
{
    internal string Tag { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal string PublishedAt { get; init; } = string.Empty;
    internal string Page { get; init; } = string.Empty;
    internal string AssetPattern { get; init; } = string.Empty;
    internal List<AdapterAsset> Assets { get; init; } = [];
}

/// <summary>
/// One repository entry from the adapter catalogue.
/// Everything the UI shows about a port — deployability, skip reason, launch
/// template, parameters, preload step — comes from here.
/// </summary>
internal sealed class LauncherAdapter
{
    internal string Repo { get; init; } = string.Empty;
    internal string Id { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal string Family { get; init; } = "other";
    internal string FamilyLabel { get; init; } = "other";
    internal bool Deployable { get; init; }
    internal bool Buildable { get; init; }
    internal string SkipReason { get; init; } = string.Empty;
    internal string Url { get; init; } = string.Empty;
    internal string Logo { get; init; } = string.Empty;
    internal string Status { get; init; } = string.Empty;
    internal string StatusLabel { get; init; } = string.Empty;
    internal int Stars { get; init; }
    internal string Summary { get; init; } = string.Empty;
    internal string Confidence { get; init; } = "low";
    internal List<string> Tags { get; init; } = [];
    internal AdapterRelease? Release { get; init; }
    internal AdapterDeploy Deploy { get; init; } = new();
    internal AdapterLaunch? Launch { get; init; }
    internal AdapterPreload? Preload { get; init; }
    internal List<AdapterParam> Params { get; init; } = [];
    internal Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    internal AdapterClone? Clone { get; init; }
    internal JsonObject? BuildOverrides { get; init; }

    internal string Owner => Repo.Split('/').FirstOrDefault() ?? Repo;
    internal string Name => Repo.Contains('/') ? Repo.Split('/')[1] : Repo;

    internal static LauncherAdapter? Parse(JsonNode? node)
    {
        if (node is not JsonObject obj)
            return null;
        string repo = (obj["repo"]?.GetValue<string>() ?? string.Empty).Trim();
        if (repo.Length == 0)
            return null;

        string family = obj["family"]?.GetValue<string>() ?? "other";
        var deploy = obj["deploy"] as JsonObject;
        string strategy = deploy?["strategy"]?.GetValue<string>() ?? "zip-extract";
        bool deployable = obj["deployable"]?.GetValue<bool>() ?? false;
        bool buildable = (obj["buildable"]?.GetValue<bool>() ?? false) || strategy == "build-from-source";
        string skipReason = obj["skipReason"]?.GetValue<string>() ?? string.Empty;
        if (skipReason.Length == 0 && !deployable)
        {
            skipReason = strategy == "build-from-source"
                ? "没有 Release 产物，可下载源码自动编译部署"
                : "该工程未发布可直接部署的构建产物";
        }

        return new LauncherAdapter
        {
            Repo = repo,
            Id = obj["id"]?.GetValue<string>() ?? Slug(repo),
            Title = obj["title"]?.GetValue<string>() ?? repo,
            Family = family,
            FamilyLabel = obj["familyLabel"]?.GetValue<string>() ?? family,
            Deployable = deployable,
            Buildable = buildable,
            SkipReason = skipReason,
            Url = obj["url"]?.GetValue<string>() ?? $"https://github.com/{repo}",
            Logo = obj["logo"]?.GetValue<string>() ?? string.Empty,
            Status = obj["status"]?.GetValue<string>() ?? string.Empty,
            StatusLabel = obj["statusLabel"]?.GetValue<string>() ?? string.Empty,
            Stars = obj["stars"]?.GetValue<int>() ?? 0,
            Summary = obj["summary"]?.GetValue<string>() ?? string.Empty,
            Confidence = obj["confidence"]?.GetValue<string>() ?? "low",
            Tags = ReadStrings(obj["tags"]),
            Release = ParseRelease(obj["release"]),
            Deploy = new AdapterDeploy
            {
                Strategy = strategy,
                TargetSubdir = deploy?["targetSubdir"]?.GetValue<string>() ?? $"ports/{repo.Replace('/', '_')}",
                Notes = deploy?["notes"]?.GetValue<string>() ?? string.Empty,
                StripRootDir = deploy?["stripRootDir"]?.GetValue<bool>() ?? true,
                RequiredFiles = ReadStrings(deploy?["requiredFiles"]),
            },
            Launch = ParseLaunch(obj["launch"] as JsonObject),
            Preload = ParsePreload(obj["preload"] as JsonObject),
            Params = ParseParams(obj["params"]),
            Env = ReadMap(obj["env"]),
            Clone = LauncherClones.ParseDeclared(obj["clone"]),
            BuildOverrides = obj["build"] as JsonObject,
        };
    }

    private static string Slug(string repo) =>
        Regex.Replace(repo, "[^a-zA-Z0-9]+", "-").Trim('-').ToLowerInvariant();

    private static List<string> ReadStrings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item?.GetValue<string>()).Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => text!).ToList()
            : [];

    private static double? ReadOptionalNumber(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out double number) ? number : null;

    private static Dictionary<string, string> ReadMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is not JsonObject obj)
            return map;
        foreach (var (key, value) in obj)
        {
            if (value is JsonValue item && item.TryGetValue<string>(out var text))
                map[key] = text;
        }
        return map;
    }

    private static AdapterRelease? ParseRelease(JsonNode? node)
    {
        if (node is not JsonObject obj)
            return null;
        return new AdapterRelease
        {
            Tag = obj["tag"]?.GetValue<string>() ?? string.Empty,
            Name = obj["name"]?.GetValue<string>() ?? string.Empty,
            PublishedAt = obj["publishedAt"]?.GetValue<string>() ?? string.Empty,
            Page = obj["page"]?.GetValue<string>() ?? string.Empty,
            AssetPattern = obj["assetPattern"]?.GetValue<string>() ?? string.Empty,
            Assets = obj["assets"] is JsonArray assets
                ? assets.OfType<JsonObject>().Select(asset => new AdapterAsset
                {
                    Name = asset["name"]?.GetValue<string>() ?? string.Empty,
                    Size = asset["size"]?.GetValue<long>() ?? 0,
                    Url = asset["url"]?.GetValue<string>() ?? string.Empty,
                    Kind = asset["kind"]?.GetValue<string>() ?? LauncherArchive.KindOf(asset["name"]?.GetValue<string>()),
                }).ToList()
                : [],
        };
    }

    private static AdapterLaunch? ParseLaunch(JsonObject? obj)
    {
        if (obj is null)
            return null;
        return new AdapterLaunch
        {
            Exe = obj["exe"]?.GetValue<string>() ?? string.Empty,
            ArgsTemplate = LaunchTemplateItem.Parse(obj["argsTemplate"]),
            AlwaysArgs = LaunchTemplateItem.Parse(obj["alwaysArgs"]),
            SeriesArgs = ReadStrings(obj["seriesArgs"]),
            EnvParams = ReadMap(obj["envParams"]),
            Env = ReadMap(obj["env"]),
            SupportsSet = obj["supportsSet"]?.GetValue<bool>() ?? true,
            GuiOnly = obj["guiOnly"]?.GetValue<bool>() ?? false,
            CacheEnvKeys = ReadStrings(obj["cacheEnvKeys"]),
            Verified = obj["verified"]?.GetValue<bool>() ?? false,
            Notes = obj["notes"]?.GetValue<string>() ?? string.Empty,
        };
    }

    private static AdapterPreload? ParsePreload(JsonObject? obj)
    {
        if (obj is null)
            return null;
        return new AdapterPreload
        {
            Exe = obj["exe"]?.GetValue<string>() ?? string.Empty,
            ArgsTemplate = LaunchTemplateItem.Parse(obj["argsTemplate"]),
            SupportsJobs = obj["supportsJobs"]?.GetValue<bool>() ?? false,
            SupportsMode = obj["supportsMode"]?.GetValue<bool>() ?? false,
            CacheEnvKeys = ReadStrings(obj["cacheEnvKeys"]),
            Env = ReadMap(obj["env"]),
            Notes = obj["notes"]?.GetValue<string>() ?? string.Empty,
        };
    }

    private static List<AdapterParam> ParseParams(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];
        var list = new List<AdapterParam>();
        foreach (var child in array.OfType<JsonObject>())
        {
            string key = child["key"]?.GetValue<string>() ?? string.Empty;
            if (key.Length == 0)
                continue;
            list.Add(new AdapterParam
            {
                Key = key,
                Label = child["label"]?.GetValue<string>() ?? key,
                Type = child["type"]?.GetValue<string>() ?? "select",
                Options = ReadStrings(child["options"]),
                Default = child["default"],
                Min = ReadOptionalNumber(child["min"]),
                Max = ReadOptionalNumber(child["max"]),
                Env = child["env"]?.GetValue<string>() ?? string.Empty,
                Note = child["note"]?.GetValue<string>() ?? string.Empty,
            });
        }
        return list;
    }
}

/// <summary>
/// Adapter registry: bundled catalogue merged with an optional remote override.
/// The remote document may only add or amend metadata; it never carries a command
/// to run, and unknown fields are ignored.
/// </summary>
internal sealed class LauncherAdapterRegistry
{
    private const int MaxRemoteBytes = 8 * 1024 * 1024;
    private readonly Dictionary<string, LauncherAdapter> _bundled = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LauncherAdapter> _remote = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private string _bundledGeneratedAt = string.Empty;
    private string _remoteGeneratedAt = string.Empty;
    private IReadOnlyList<LauncherAdapter>? _merged;

    internal LauncherAdapterRegistry()
    {
        LoadBundled();
        LoadRemoteFromDisk();
    }

    internal string BundledGeneratedAt { get { lock (_gate) return _bundledGeneratedAt; } }
    internal int BundledCount { get { lock (_gate) return _bundled.Count; } }
    internal int RemoteCount { get { lock (_gate) return _remote.Count; } }
    internal string RemoteGeneratedAt { get { lock (_gate) return _remoteGeneratedAt; } }
    internal string Source => RemoteCount > 0 ? "bundled+remote" : "bundled";

    private void LoadBundled()
    {
        try
        {
            string? text = LauncherResources.ReadText("LauncherVI.Engine.adapters.json");
            if (text is null)
            {
                LauncherLog.Write("adapters", "内置适配清单缺失");
                return;
            }
            var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
            _bundledGeneratedAt = root?["generatedAt"]?.GetValue<string>() ?? string.Empty;
            if (root?["adapters"] is not JsonArray array)
                return;
            foreach (var node in array)
            {
                var adapter = LauncherAdapter.Parse(node);
                if (adapter is not null)
                    _bundled[adapter.Repo] = adapter;
            }
            LauncherLog.Write("adapters", $"内置适配清单：{_bundled.Count} 个仓库");
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException)
        {
            LauncherLog.Write("adapters", $"解析内置适配清单失败：{error.Message}");
        }
    }

    private void LoadRemoteFromDisk()
    {
        try
        {
            if (!File.Exists(LauncherPaths.RemoteAdaptersFile))
                return;
            var root = JsonNode.Parse(File.ReadAllText(LauncherPaths.RemoteAdaptersFile),
                documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
            ApplyRemote(root);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            LauncherLog.Write("adapters", $"读取远程适配清单失败：{error.Message}");
        }
    }

    private void ApplyRemote(JsonNode? root)
    {
        lock (_gate)
        {
            _remote.Clear();
            _remoteGeneratedAt = root?["generatedAt"]?.GetValue<string>() ?? string.Empty;
            if (root?["adapters"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    var adapter = LauncherAdapter.Parse(node);
                    if (adapter is not null)
                        _remote[adapter.Repo] = adapter;
                }
            }
            _merged = null;
        }
    }

    /// <summary>Every adapter, remote entries layered over the bundled ones by repo key.</summary>
    internal IReadOnlyList<LauncherAdapter> List()
    {
        lock (_gate)
        {
            if (_merged is not null)
                return _merged;
            var byRepo = new Dictionary<string, LauncherAdapter>(_bundled, StringComparer.OrdinalIgnoreCase);
            foreach (var (repo, adapter) in _remote)
                byRepo[repo] = adapter;
            _merged = byRepo.Values.OrderByDescending(adapter => adapter.Stars)
                .ThenBy(adapter => adapter.Repo, StringComparer.OrdinalIgnoreCase).ToList();
            return _merged;
        }
    }

    internal LauncherAdapter? Get(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return null;
        return List().FirstOrDefault(adapter => string.Equals(adapter.Repo, repo, StringComparison.OrdinalIgnoreCase));
    }

    internal IEnumerable<LauncherAdapter> Deployable() => List().Where(adapter => adapter.Deployable);
    internal IEnumerable<LauncherAdapter> Buildable() => List().Where(adapter => adapter.Buildable);

    /// <summary>Install / refresh a remote adapter document from a URL.</summary>
    internal async Task<int> InstallRemoteAsync(string url, CancellationToken cancellation)
    {
        if (!LauncherNet.IsHttpsUrl(url))
            throw new ArgumentException("适配清单地址必须是 HTTPS");

        var document = await LauncherNet.GetTextAsync(url, null, MaxRemoteBytes, cancellation).ConfigureAwait(false);
        var root = JsonNode.Parse(document.Body, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })
                   ?? throw new InvalidDataException("远程适配清单为空");
        if (root["adapters"] is not JsonArray array)
            throw new InvalidDataException("远程适配清单格式不正确：缺少 adapters 数组");

        LauncherPaths.WriteAllTextAtomic(LauncherPaths.RemoteAdaptersFile, document.Body);
        ApplyRemote(root);
        LauncherLog.Write("adapters", $"已加载远程适配清单：{array.Count} 个仓库");
        return array.Count;
    }

    internal void ClearRemote()
    {
        try
        {
            if (File.Exists(LauncherPaths.RemoteAdaptersFile))
                File.Delete(LauncherPaths.RemoteAdaptersFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("adapters", $"删除远程适配清单失败：{error.Message}");
        }
        ApplyRemote(null);
    }
}

/// <summary>Reads JSON documents embedded in the assembly.</summary>
internal static class LauncherResources
{
    private static readonly Dictionary<string, string?> Cache = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    internal static string? ReadText(string resourceName)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(resourceName, out var cached))
                return cached;
        }

        string? text = null;
        try
        {
            using var stream = typeof(LauncherResources).Assembly.GetManifestResourceStream(resourceName);
            if (stream is not null)
            {
                // Payloads ship gzip-compressed so the assembly does not contain long
                // plain-text documents; decompress before handing the JSON to callers.
                using var decompressed = IsGzip(stream) ? new System.IO.Compression.GZipStream(
                    stream, System.IO.Compression.CompressionMode.Decompress) : stream;
                using var reader = new StreamReader(decompressed);
                text = reader.ReadToEnd();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or InvalidDataException)
        {
            LauncherLog.Write("resources", $"读取内嵌资源 {resourceName} 失败：{error.Message}");
        }

        lock (Gate)
            Cache[resourceName] = text;
        return text;
    }

    private static bool IsGzip(Stream stream)
    {
        if (!stream.CanSeek)
            return false;
        long origin = stream.Position;
        Span<byte> magic = stackalloc byte[2];
        int read = stream.Read(magic);
        stream.Position = origin;
        return read == 2 && magic[0] == 0x1F && magic[1] == 0x8B;
    }

    internal static JsonNode? ReadJson(string resourceName)
    {
        string? text = ReadText(resourceName);
        if (text is null)
            return null;
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            LauncherLog.Write("resources", $"解析内嵌资源 {resourceName} 失败：{error.Message}");
            return null;
        }
    }
}
