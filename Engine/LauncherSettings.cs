using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI.Engine;

/// <summary>One deployed port, recorded after a successful deploy/adopt/build.</summary>
internal sealed class InstalledPort
{
    public string Repo { get; set; } = string.Empty;
    public string PortDir { get; set; } = string.Empty;
    public string Exe { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string DeployedAt { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string AdapterId { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;

    /// <summary>Launch contract captured at deploy time, so a later probe cannot change it.</summary>
    public AdapterLaunch? Launch { get; set; }

    /// <summary>Precompile contract captured at deploy time.</summary>
    public AdapterPreload? Preload { get; set; }

    /// <summary>Git branch a source build came from.</summary>
    public string BuildBranch { get; set; } = string.Empty;

    /// <summary>Full commit SHA a source build came from.</summary>
    public string BuildCommit { get; set; } = string.Empty;

    /// <summary><c>git</c> or <c>zip</c>.</summary>
    public string BuildMethod { get; set; } = string.Empty;

    /// <summary><c>repo</c> for an exact recipe, <c>generic</c> for the fallback.</summary>
    public string BuildRecipe { get; set; } = string.Empty;

    public string BuildConfidence { get; set; } = string.Empty;
    public string BuildProfile { get; set; } = string.Empty;
    public string BuildTargetDir { get; set; } = string.Empty;
    public string BuiltAt { get; set; } = string.Empty;

    [JsonIgnore]
    internal bool IsAdopted => string.Equals(Source, "adopt", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal bool IsBuilt => string.Equals(Source, "build", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal string ExePath => string.IsNullOrWhiteSpace(Exe) ? string.Empty : Path.Combine(PortDir, Exe);
}

/// <summary>A single <c>--set KEY VALUE</c> pair shown on the launch parameters page.</summary>
internal sealed class LaunchSetEntry
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = "1";
    public bool Enabled { get; set; } = true;
}

internal sealed class LaunchParamsSettings
{
    public string Res { get; set; } = "1440";
    public string Dlss { get; set; } = "quality";
    public int Framegen { get; set; }
    public string FgType { get; set; } = "auto";
    public int Fps { get; set; } = 1000;
    public bool SeriesS { get; set; }
    public bool FramegenReady { get; set; }
    public List<LaunchSetEntry> ExtraSets { get; set; } = [];
    public List<string> ExtraArgs { get; set; } = [];
}

internal sealed class PrecompileSettings
{
    public bool OnLaunch { get; set; }
    public string CacheMode { get; set; } = "shared";
    public string CacheDir { get; set; } = string.Empty;
    public int Jobs { get; set; }
    public string Mode { get; set; } = "auto";
    public List<string> ExtraArgs { get; set; } = [];
    public bool ClearOnVersionChange { get; set; } = true;
}

internal sealed class BuildSettings
{
    public string SourceMode { get; set; } = "auto";
    public int Jobs { get; set; }
    public string TargetDir { get; set; } = string.Empty;
    public bool KeepSource { get; set; }
    public string Rustflags { get; set; } = string.Empty;
    public bool AutoUpdate { get; set; } = true;
}

internal sealed class CloudSettings
{
    public string DashboardUrl { get; set; } = "https://vi.ramirinko.top/api/dashboard";
    public string AdaptersUrl { get; set; } = string.Empty;
    public int ManifestTtlMinutes { get; set; } = 360;
    public bool AutoRefresh { get; set; } = true;

    /// <summary>Optional proxy for git/cargo downloads; empty means system default.</summary>
    public string Proxy { get; set; } = string.Empty;
}

internal sealed class UiSettings
{
    public string SelectedRepo { get; set; } = string.Empty;
    public string ThemeMode { get; set; } = "auto";
    public string ThemeAccent { get; set; } = string.Empty;
    public double Scale { get; set; } = 1;
}

internal sealed class SilentOverride
{
    public string Exe { get; set; } = string.Empty;
    public List<string> ArgsTemplate { get; set; } = [];
}

internal sealed class LaunchSettings
{
    public bool Silent { get; set; } = true;
    public Dictionary<string, SilentOverride> SilentOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SingleInstance { get; set; } = true;
    public bool AutoRetrySeriesS { get; set; } = true;
}

internal sealed class CloneEntry
{
    public string Dir { get; set; } = string.Empty;
    public string Marker { get; set; } = string.Empty;
    public string AddedAt { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
}

internal sealed class WallpaperSettings
{
    public bool Enabled { get; set; }
    public string Source { get; set; } = "none";
    public string File { get; set; } = string.Empty;
    public string WeId { get; set; } = string.Empty;
    public string WeFile { get; set; } = string.Empty;
    public string WeTitle { get; set; } = string.Empty;
    public string WeKind { get; set; } = string.Empty;
    public int Dim { get; set; } = 38;
    public int Blur { get; set; }
    public bool Glass { get; set; } = true;
}

/// <summary>One repository that has a newer release than the deployed build.</summary>
internal sealed class UpdateCandidate
{
    public string Repo { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CurrentVersion { get; set; } = string.Empty;
    public string LatestVersion { get; set; } = string.Empty;
    public string PublishedAt { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string AssetUrl { get; set; } = string.Empty;
    public long AssetSize { get; set; }
}

/// <summary>Result of one update check, persisted so the UI survives a restart.</summary>
internal sealed class UpdateCheckResult
{
    public string CheckedAt { get; set; } = string.Empty;
    public List<UpdateCandidate> Updates { get; set; } = [];
    public int CheckedCount { get; set; }
    public string? Error { get; set; }
}

internal sealed class UpdateSettings
{
    public bool AutoCheck { get; set; } = true;
    public int IntervalMinutes { get; set; } = 60;
    public bool AutoApply { get; set; }
    public string LastCheckAt { get; set; } = string.Empty;
    public UpdateCheckResult? LastResult { get; set; }
}

internal sealed class SaveSettings
{
    public string Dir { get; set; } = string.Empty;
    public string BackupDir { get; set; } = string.Empty;
    public bool AutoBackup { get; set; } = true;
    public int KeepBackups { get; set; } = 10;
    public string ActiveSlot { get; set; } = string.Empty;
    public Dictionary<string, string> ActiveSlots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ApplyOnLaunch { get; set; }
}

internal sealed class LaunchStats
{
    public int Launches { get; set; }
    public string LastLaunchAt { get; set; } = string.Empty;
    public string LastPrecompileAt { get; set; } = string.Empty;
}

/// <summary>
/// The launcher settings document.
/// One JSON file under the data directory, written atomically, every value
/// validated on load so a hand-edited file cannot break a launch.
/// </summary>
internal sealed class LauncherSettings
{
    internal const int SchemaVersion = 1;

    public int Schema { get; set; } = SchemaVersion;
    public string GameDir { get; set; } = string.Empty;
    public string GameExe { get; set; } = string.Empty;
    public string DeployRoot { get; set; } = string.Empty;

    public LaunchParamsSettings Params { get; set; } = new();
    public PrecompileSettings Precompile { get; set; } = new();
    public BuildSettings Build { get; set; } = new();
    public CloudSettings Cloud { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public LaunchSettings Launch { get; set; } = new();
    public WallpaperSettings Wallpaper { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
    public SaveSettings Saves { get; set; } = new();

    public Dictionary<string, CloneEntry> Clones { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, InstalledPort> Installed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SeenVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public LaunchStats Stats { get; set; } = new();

    [JsonIgnore]
    internal string EffectivePortsDir => string.IsNullOrWhiteSpace(DeployRoot) ? LauncherPaths.DefaultPortsDir : DeployRoot;

    [JsonIgnore]
    internal string EffectiveCacheDir => string.IsNullOrWhiteSpace(Precompile.CacheDir) ? LauncherPaths.CacheDir : Precompile.CacheDir;

    internal InstalledPort? FindInstalled(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return null;
        return Installed.TryGetValue(repo, out var entry) ? entry : null;
    }

    internal void MarkInstalled(InstalledPort entry)
    {
        Installed[entry.Repo] = entry;
    }

    internal void UnmarkInstalled(string repo)
    {
        Installed.Remove(repo);
        SeenVersions.Remove(repo);
    }

    /// <summary>Clamp every value that came from disk or a remote document.</summary>
    internal LauncherSettings Normalize()
    {
        Schema = SchemaVersion;
        GameDir = Clean(GameDir);
        GameExe = Clean(GameExe);
        DeployRoot = Clean(DeployRoot);

        Params ??= new LaunchParamsSettings();
        // These are the shared defaults only. Each port declares its own accepted values
        // and LauncherLaunch.ReconcileParams adapts the stored choice to the selected
        // adapter before launching; keeping an unrelated value here is harmless as long
        // as it is not passed to a port that rejects it.
        Params.Res = Clean(Params.Res).Length > 0 ? Clean(Params.Res) : "1440";
        Params.Dlss = Params.Dlss is "off" or "dlaa" or "quality" or "balanced" or "performance" or "ultraperformance"
            ? Params.Dlss
            : "quality";
        Params.Framegen = Math.Clamp(Params.Framegen, 0, 6);
        Params.FgType = Params.FgType is "auto" or "fsr" or "fsr4" or "dlss" or "dlssg" or "none" ? Params.FgType : "auto";
        Params.Fps = Math.Clamp(Params.Fps <= 0 ? 1000 : Params.Fps, 30, 1000);
        Params.ExtraSets = (Params.ExtraSets ?? []).Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Name))
            .Take(64).ToList();
        foreach (var entry in Params.ExtraSets)
        {
            entry.Name = Clean(entry.Name);
            entry.Value = string.IsNullOrWhiteSpace(entry.Value) ? "1" : Clean(entry.Value);
        }
        Params.ExtraArgs = (Params.ExtraArgs ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(64).ToList();

        Precompile ??= new PrecompileSettings();
        Precompile.CacheMode = Precompile.CacheMode is "shared" or "perPort" ? Precompile.CacheMode : "shared";
        Precompile.CacheDir = Clean(Precompile.CacheDir);
        Precompile.Jobs = Math.Clamp(Precompile.Jobs, 0, 256);
        Precompile.Mode = Precompile.Mode is "auto" or "used" or "all" ? Precompile.Mode : "auto";
        Precompile.ExtraArgs = (Precompile.ExtraArgs ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(64).ToList();

        Build ??= new BuildSettings();
        Build.SourceMode = Build.SourceMode is "auto" or "git" or "zip" ? Build.SourceMode : "auto";
        Build.Jobs = Math.Clamp(Build.Jobs, 0, 256);
        Build.TargetDir = Clean(Build.TargetDir);
        Build.Rustflags = Clean(Build.Rustflags);

        Cloud ??= new CloudSettings();
        Cloud.DashboardUrl = Clean(Cloud.DashboardUrl);
        if (Cloud.DashboardUrl.Length == 0)
            Cloud.DashboardUrl = "https://vi.ramirinko.top/api/dashboard";
        Cloud.AdaptersUrl = Clean(Cloud.AdaptersUrl);
        Cloud.ManifestTtlMinutes = Math.Clamp(Cloud.ManifestTtlMinutes, 5, 10080);

        Ui ??= new UiSettings();
        Ui.SelectedRepo = Clean(Ui.SelectedRepo);
        Ui.ThemeMode = Ui.ThemeMode is "auto" or "custom" or "wallpaper" ? Ui.ThemeMode : "auto";
        Ui.ThemeAccent = Clean(Ui.ThemeAccent);
        Ui.Scale = double.IsFinite(Ui.Scale) ? Math.Clamp(Ui.Scale, 0.8, 1.25) : 1;

        Launch ??= new LaunchSettings();
        Launch.SilentOverrides ??= new Dictionary<string, SilentOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Launch.SilentOverrides.ToArray())
        {
            if (value is null || string.IsNullOrWhiteSpace(value.Exe))
                Launch.SilentOverrides.Remove(key);
            else
                value.ArgsTemplate = (value.ArgsTemplate ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(32).ToList();
        }

        Wallpaper ??= new WallpaperSettings();
        Wallpaper.Source = Wallpaper.Source is "none" or "custom" or "engine" or "file" or "we"
            ? Wallpaper.Source switch { "file" => "custom", "we" => "engine", _ => Wallpaper.Source }
            : "none";
        Wallpaper.File = Clean(Wallpaper.File);
        Wallpaper.WeId = Clean(Wallpaper.WeId);
        Wallpaper.WeFile = Clean(Wallpaper.WeFile);
        Wallpaper.WeTitle = Clean(Wallpaper.WeTitle);
        Wallpaper.WeKind = Wallpaper.WeKind is "video" or "image" ? Wallpaper.WeKind : string.Empty;
        Wallpaper.Dim = Math.Clamp(Wallpaper.Dim, 0, 90);
        Wallpaper.Blur = Math.Clamp(Wallpaper.Blur, 0, 24);

        Updates ??= new UpdateSettings();
        Updates.IntervalMinutes = Math.Clamp(Updates.IntervalMinutes, 5, 1440);
        Updates.LastCheckAt = Clean(Updates.LastCheckAt);

        Saves ??= new SaveSettings();
        Saves.Dir = Clean(Saves.Dir);
        Saves.BackupDir = Clean(Saves.BackupDir);
        Saves.KeepBackups = Math.Clamp(Saves.KeepBackups, 0, 200);
        Saves.ActiveSlot = Clean(Saves.ActiveSlot);
        Saves.ActiveSlots ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Clones ??= new Dictionary<string, CloneEntry>(StringComparer.OrdinalIgnoreCase);
        Installed ??= new Dictionary<string, InstalledPort>(StringComparer.OrdinalIgnoreCase);
        SeenVersions ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Stats ??= new LaunchStats();

        foreach (var (repo, entry) in Installed.ToArray())
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.PortDir))
                Installed.Remove(repo);
            else if (!string.Equals(entry.Repo, repo, StringComparison.Ordinal))
                entry.Repo = repo;
        }
        return this;
    }

    private static string Clean(string? value) => value?.Trim() ?? string.Empty;
}

/// <summary>Load / save <see cref="LauncherSettings"/> with atomic replacement.</summary>
internal static class LauncherSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        MaxDepth = 32,
    };

    private static readonly object Gate = new();
    private static LauncherSettings? _cached;

    internal static LauncherSettings Current
    {
        get
        {
            lock (Gate)
                return _cached ??= Load();
        }
    }

    internal static LauncherSettings Load()
    {
        try
        {
            if (File.Exists(LauncherPaths.SettingsFile))
            {
                string text = File.ReadAllText(LauncherPaths.SettingsFile);
                var parsed = JsonSerializer.Deserialize<LauncherSettings>(text, Json);
                if (parsed is not null)
                    return parsed.Normalize();
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException
                                          or NotSupportedException or ArgumentException)
        {
            LauncherLog.Write("settings", $"读取设置失败，改用默认值：{error.Message}");
        }
        return new LauncherSettings().Normalize();
    }

    internal static void Save(LauncherSettings settings)
    {
        lock (Gate)
        {
            settings.Normalize();
            _cached = settings;
            try
            {
                LauncherPaths.WriteAllTextAtomic(LauncherPaths.SettingsFile, JsonSerializer.Serialize(settings, Json));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("settings", $"写入设置失败：{error.Message}");
            }
        }
    }

    /// <summary>Re-read from disk (used after an external edit).</summary>
    internal static LauncherSettings Reload()
    {
        lock (Gate)
        {
            _cached = null;
            return Current;
        }
    }

    internal static LauncherSettings Reset()
    {
        lock (Gate)
        {
            var fresh = new LauncherSettings().Normalize();
            _cached = fresh;
            try
            {
                LauncherPaths.WriteAllTextAtomic(LauncherPaths.SettingsFile, JsonSerializer.Serialize(fresh, Json));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("settings", $"重置设置失败：{error.Message}");
            }
            return fresh;
        }
    }
}
