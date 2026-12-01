using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class CloneRequirement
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

internal sealed class CloneLocation
{
    internal bool Ok { get; init; }
    internal string Dir { get; init; } = string.Empty;
    internal string Marker { get; init; } = string.Empty;
    internal string Env { get; init; } = string.Empty;
    internal string Source { get; init; } = string.Empty;
    internal CloneRequirement? Requirement { get; init; }
}

internal sealed class CloneEngine
{
    internal bool Ok { get; init; }
    internal string Exe { get; init; } = string.Empty;
    internal List<string> ArgsTemplate { get; init; } = [];
    internal string Note { get; init; } = string.Empty;
    internal string Dir { get; init; } = string.Empty;
    internal string Reason { get; init; } = string.Empty;
}

internal sealed class CloneStatus
{
    internal bool Needed { get; init; }
    internal bool Ok { get; init; }
    internal CloneEngine? Engine { get; init; }
    internal string Dir { get; init; } = string.Empty;
    internal string Source { get; init; } = string.Empty;
    internal string Marker { get; init; } = string.Empty;
    internal string Env { get; init; } = string.Empty;
    internal string Label { get; init; } = string.Empty;
    internal string Url { get; init; } = string.Empty;
    internal string Notes { get; init; } = string.Empty;
    internal string Picked { get; init; } = string.Empty;
    internal string Managed { get; init; } = string.Empty;
}

internal sealed class CloneExtractResult
{
    internal bool Ok { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal string Dir { get; init; } = string.Empty;
    internal string ExtractedTo { get; init; } = string.Empty;
}

/// <summary>
/// Source checkouts ("clones").
///
/// A few ports ship only a shell — AnyXboxX publishes a single
/// anyxboxx-launcher.exe and expects to sit inside its own git checkout, where
/// it builds and starts the real engine. Dropping that shell into a port folder
/// therefore cannot work. This turns the requirement into something the launcher
/// can satisfy: a clone is recognised by a marker file, found either in a folder
/// the user picked, next to the port, or in a launcher-managed copy, and handed
/// to the port through the environment variable it documents.
/// </summary>
internal static class LauncherClones
{
    private static readonly Dictionary<string, CloneRequirement> Requirements = new(StringComparer.OrdinalIgnoreCase)
    {
        ["loopersalty/anyxboxx"] = new CloneRequirement
        {
            Marker = "third_party/victory/Cargo.toml",
            Env = "ANYXBOXX_REPO",
            Label = "AnyXboxX clone",
            Url = "https://github.com/LooperSalty/AnyXboxX",
            Notes = "AnyXboxX 只发布启动器外壳，真正的引擎要从 clone 里现场编译（需要 Rust 与 MSVC 生成工具）。"
                + "选定 clone 目录后，启动器会用 ANYXBOXX_REPO 告诉它仓库在哪。",
            EnginePaths =
            [
                "third_party/victory/target/release/victory.exe",
                "third_party/victory/target/debug/victory.exe",
                "target/release/anyxboxx.exe",
                "target/release/victory.exe",
            ],
            EngineArgsTemplate = ["run", "{gameExe}", "--execute"],
            EngineNote = "AnyXboxX clone 里的预编译引擎",
        },
    };

    /// <summary>The clone requirement for a repo, or null when no checkout is needed.</summary>
    internal static CloneRequirement? RequirementFor(string repo, LauncherAdapter? adapter)
    {
        // An adapter may declare the same shape inline as `clone`.
        var declared = adapter?.Clone;
        if (declared is not null && (declared.Marker.Length > 0 || declared.Env.Length > 0))
        {
            return new CloneRequirement
            {
                Marker = declared.Marker,
                Env = declared.Env,
                Label = declared.Label.Length > 0 ? declared.Label : $"{repo} clone",
                Url = declared.Url.Length > 0 ? declared.Url : $"https://github.com/{repo}",
                Notes = declared.Notes,
                EnginePaths = declared.EnginePaths,
                EngineArgsTemplate = declared.EngineArgsTemplate,
                EngineNote = declared.EngineNote,
            };
        }
        return Requirements.TryGetValue(repo, out var known) ? known : null;
    }

    private static string MarkerPath(string dir, string marker)
    {
        var parts = marker.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return Path.Combine([dir, .. parts]);
    }

    /// <summary>
    /// The checkout root under (or above) <paramref name="dir"/>, or empty when
    /// the marker is absent. Archive extraction usually leaves one wrapper
    /// folder, so one level down is checked too; walking up matters when the user
    /// points at a subfolder of their checkout.
    /// </summary>
    internal static string ResolveRoot(string dir, string marker)
    {
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(marker))
            return string.Empty;

        static bool Probe(string candidate, string mark)
        {
            try
            {
                return candidate.Length > 0 && File.Exists(MarkerPath(candidate, mark));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        if (Probe(dir, marker))
            return dir;

        List<string> entries;
        try
        {
            entries = Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).ToList() : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            entries = [];
        }
        foreach (string entry in entries)
        {
            if (Probe(entry, marker))
                return entry;
        }

        try
        {
            string cursor = Path.GetDirectoryName(Path.GetFullPath(dir)) ?? string.Empty;
            for (int depth = 0; depth < 3 && cursor.Length > 0; depth += 1)
            {
                if (Probe(cursor, marker))
                    return cursor;
                string next = Path.GetDirectoryName(cursor) ?? string.Empty;
                if (next.Length == 0 || string.Equals(next, cursor, StringComparison.Ordinal))
                    break;
                cursor = next;
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        return string.Empty;
    }

    /// <summary>Where launcher-managed checkouts live.</summary>
    internal static string ClonesDir => Path.Combine(LauncherPaths.DataDir, "clones");

    /// <summary>
    /// Locate the checkout for a repo. Order: the folder the user picked, the
    /// port folder itself, a managed copy.
    /// </summary>
    internal static CloneLocation FindClone(string repo, LauncherAdapter? adapter, string portDir)
    {
        var requirement = RequirementFor(repo, adapter);
        if (requirement is null || requirement.Marker.Length == 0)
            return new CloneLocation { Requirement = requirement };

        var settings = LauncherSettingsStore.Current;
        var empty = new CloneLocation { Marker = requirement.Marker, Env = requirement.Env, Requirement = requirement };

        string picked = settings.Clones.TryGetValue(repo, out var entry) ? entry.Dir : string.Empty;
        if (picked.Length > 0)
        {
            string root = ResolveRoot(picked, requirement.Marker);
            if (root.Length > 0)
                return new CloneLocation { Ok = true, Dir = root, Marker = requirement.Marker, Env = requirement.Env, Source = "settings", Requirement = requirement };
        }

        if (!string.IsNullOrWhiteSpace(portDir))
        {
            string root = ResolveRoot(portDir, requirement.Marker);
            if (root.Length > 0)
                return new CloneLocation { Ok = true, Dir = root, Marker = requirement.Marker, Env = requirement.Env, Source = "port", Requirement = requirement };
        }

        string managed = Path.Combine(ClonesDir, LauncherPaths.Slugify(repo));
        string managedRoot = ResolveRoot(managed, requirement.Marker);
        if (managedRoot.Length > 0)
            return new CloneLocation { Ok = true, Dir = managedRoot, Marker = requirement.Marker, Env = requirement.Env, Source = "managed", Requirement = requirement };

        return empty;
    }

    /// <summary>Environment overrides that point a port at its checkout.</summary>
    internal static Dictionary<string, string> CloneEnv(string repo, LauncherAdapter? adapter, string portDir)
    {
        var found = FindClone(repo, adapter, portDir);
        if (!found.Ok || found.Env.Length == 0)
            return [];
        return new Dictionary<string, string>(StringComparer.Ordinal) { [found.Env] = found.Dir };
    }

    /// <summary>Validate and remember a checkout the user picked.</summary>
    internal static string RememberClone(string repo, string dir)
    {
        var requirement = RequirementFor(repo, null);
        string root = ResolveRoot(dir, requirement?.Marker ?? string.Empty);
        if (root.Length == 0)
            return string.Empty;

        var settings = LauncherSettingsStore.Current;
        settings.Clones[repo] = new CloneEntry
        {
            Dir = root,
            Marker = requirement?.Marker ?? string.Empty,
            AddedAt = DateTime.UtcNow.ToString("o"),
            Source = "picked",
        };
        LauncherSettingsStore.Save(settings);
        return root;
    }

    /// <summary>Forget a checkout the user picked.</summary>
    internal static void ForgetClone(string repo)
    {
        var settings = LauncherSettingsStore.Current;
        if (!settings.Clones.Remove(repo))
            return;
        LauncherSettingsStore.Save(settings);
    }

    /// <summary>Extract a user-picked archive into the managed clones folder.</summary>
    internal static async Task<CloneExtractResult> ExtractCloneAsync(string repo, string archive, LauncherAdapter? adapter,
        CancellationToken cancellation)
    {
        var requirement = RequirementFor(repo, adapter);
        if (requirement is null || requirement.Marker.Length == 0)
            return new CloneExtractResult { Error = "该仓库不需要 clone 目录" };
        if (!File.Exists(archive))
            return new CloneExtractResult { Error = "压缩包不存在" };
        if (!archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return new CloneExtractResult { Error = "目前只支持 zip 压缩包，请手动解压后选择文件夹" };

        string target = Path.Combine(ClonesDir, LauncherPaths.Slugify(repo));
        LauncherPaths.EnsureDir(target);
        try
        {
            await LauncherArchive.ExtractAsync(archive, target, null, cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                                          or NotSupportedException or OperationCanceledException)
        {
            return new CloneExtractResult { Error = $"解压失败：{error.Message}" };
        }

        string root = ResolveRoot(target, requirement.Marker);
        if (root.Length == 0)
        {
            return new CloneExtractResult
            {
                Error = $"解压完成，但目录里没有 {requirement.Marker}，这不是 {requirement.Label}",
                Dir = target,
            };
        }
        return new CloneExtractResult { Ok = true, Dir = root, ExtractedTo = target };
    }

    /// <summary>
    /// A prebuilt engine inside the checkout, when there is one. AnyXboxX ships
    /// a shell whose only job is to build and start <c>third_party/victory</c>;
    /// when the checkout already holds that build we can start it ourselves.
    /// </summary>
    internal static CloneEngine? CloneEngineFor(string repo, LauncherAdapter? adapter, string portDir)
    {
        var requirement = RequirementFor(repo, adapter);
        if (requirement is null || requirement.EnginePaths.Count == 0)
            return null;

        var found = FindClone(repo, adapter, portDir);
        if (!found.Ok)
            return null;

        foreach (string relative in requirement.EnginePaths)
        {
            string absolute = Path.Combine([found.Dir, .. relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)]);
            if (!File.Exists(absolute))
                continue;
            return new CloneEngine
            {
                Ok = true,
                Exe = absolute,
                ArgsTemplate = requirement.EngineArgsTemplate.Count > 0 ? requirement.EngineArgsTemplate : ["{gameExe}"],
                Note = requirement.EngineNote.Length > 0 ? requirement.EngineNote : $"{requirement.Label} 里的预编译引擎",
                Dir = found.Dir,
            };
        }

        return new CloneEngine
        {
            Dir = found.Dir,
            Reason = $"clone 里还没有预编译引擎（{string.Join(" / ", requirement.EnginePaths)}），需要在里面构建一次",
        };
    }

    /// <summary>A renderer-safe view of the checkout situation.</summary>
    internal static CloneStatus Status(string repo, LauncherAdapter? adapter, string portDir)
    {
        var requirement = RequirementFor(repo, adapter);
        if (requirement is null)
            return new CloneStatus { Needed = false };

        var found = FindClone(repo, adapter, portDir);
        var engine = found.Ok ? CloneEngineFor(repo, adapter, portDir) : null;
        var settings = LauncherSettingsStore.Current;
        string picked = settings.Clones.TryGetValue(repo, out var entry) ? entry.Dir : string.Empty;

        return new CloneStatus
        {
            Needed = true,
            Ok = found.Ok,
            Engine = engine,
            Dir = found.Dir,
            Source = found.Source,
            Marker = requirement.Marker,
            Env = requirement.Env,
            Label = requirement.Label,
            Url = requirement.Url,
            Notes = requirement.Notes,
            Picked = picked,
            Managed = Path.Combine(ClonesDir, LauncherPaths.Slugify(repo)),
        };
    }

    /// <summary>Read the inline <c>clone</c> block an adapter may carry.</summary>
    internal static AdapterClone? ParseDeclared(JsonNode? node)
    {
        if (node is not JsonObject obj)
            return null;
        string marker = obj["marker"]?.GetValue<string>() ?? string.Empty;
        string env = obj["env"]?.GetValue<string>() ?? string.Empty;
        if (marker.Length == 0 && env.Length == 0)
            return null;

        var engine = obj["engine"] as JsonObject;
        var paths = new List<string>();
        if (engine?["paths"] is JsonArray pathArray)
        {
            foreach (var item in pathArray)
            {
                string value = item?.GetValue<string>() ?? string.Empty;
                if (value.Length > 0)
                    paths.Add(value);
            }
        }
        var argsTemplate = new List<string>();
        if (engine?["argsTemplate"] is JsonArray argsArray)
        {
            foreach (var item in argsArray)
            {
                string value = item?.GetValue<string>() ?? string.Empty;
                if (value.Length > 0)
                    argsTemplate.Add(value);
            }
        }

        return new AdapterClone
        {
            Marker = marker,
            Env = env,
            Label = obj["label"]?.GetValue<string>() ?? string.Empty,
            Url = obj["url"]?.GetValue<string>() ?? string.Empty,
            Notes = obj["notes"]?.GetValue<string>() ?? string.Empty,
            EnginePaths = paths,
            EngineArgsTemplate = argsTemplate,
            EngineNote = engine?["note"]?.GetValue<string>() ?? string.Empty,
        };
    }
}
