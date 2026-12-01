using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// Process-wide engine services.
///
/// One place that owns the settings document, the adapter catalogue, the profile
/// cache and the job manager, so every pane reads the same instances instead of
/// re-parsing JSON on each navigation. All state lives under
/// <see cref="LauncherPaths.DataDir"/>; nothing here touches the game folder.
/// </summary>
internal static class LauncherRuntime
{
    private static readonly object Gate = new();

    private static LauncherAdapterRegistry? _adapters;
    private static LauncherCatalog? _catalog;
    private static LauncherProfileStore? _profiles;
    private static LauncherJobManager? _jobs;
    private static bool _started;

    internal static LauncherSettings Settings => LauncherSettingsStore.Current;

    internal static void Save() => LauncherSettingsStore.Save(LauncherSettingsStore.Current);

    internal static LauncherAdapterRegistry Adapters
    {
        get
        {
            lock (Gate)
            {
                _adapters ??= new LauncherAdapterRegistry();
                return _adapters;
            }
        }
    }

    internal static LauncherCatalog Catalog
    {
        get
        {
            lock (Gate)
            {
                _catalog ??= new LauncherCatalog(Adapters);
                return _catalog;
            }
        }
    }

    internal static LauncherProfileStore Profiles
    {
        get
        {
            lock (Gate)
            {
                _profiles ??= new LauncherProfileStore();
                return _profiles;
            }
        }
    }

    internal static LauncherJobManager Jobs
    {
        get
        {
            lock (Gate)
            {
                _jobs ??= new LauncherJobManager();
                return _jobs;
            }
        }
    }

    /// <summary>Load the settings document and make sure the data directories exist.</summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (_started)
                return;
            _started = true;
        }

        try
        {
            LauncherPaths.EnsureDir(LauncherPaths.DataDir);
            LauncherPaths.EnsureDir(LauncherPaths.LogDir);
            LauncherPaths.EnsureDir(LauncherPaths.CacheDir);
            LauncherPaths.EnsureDir(LauncherPaths.IconCacheDir);
            LauncherPaths.EnsureDir(LauncherPaths.DownloadDir);
            LauncherPaths.EnsureDir(LauncherPaths.SaveBackupDir);
            LauncherPaths.EnsureDir(LauncherPaths.DefaultPortsDir);
            LauncherLog.Write("runtime", $"启动器数据目录：{LauncherPaths.DataDir}");
            var settings = LauncherSettingsStore.Current;
            LauncherLog.Write("runtime",
                $"设置已载入：已安装 {settings.Installed.Count} 个端口，游戏目录 {(settings.GameDir.Length > 0 ? settings.GameDir : "未设置")}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("runtime", $"初始化数据目录失败：{error.Message}");
        }
    }

    /// <summary>The adapter for a repo, with any probed launch profile folded in.</summary>
    internal static LauncherAdapter? AdapterFor(string? repo)
    {
        var adapter = Adapters.Get(repo);
        if (adapter is null)
            return null;
        var profile = Profiles.Get(repo ?? string.Empty);
        return profile is null ? adapter : LauncherProfile.EffectiveAdapter(adapter, profile);
    }

    /// <summary>The installed port for the selected repo, if any.</summary>
    internal static InstalledPort? InstalledFor(string? repo) => Settings.FindInstalled(repo);

    /// <summary>Absolute path of the game executable, or empty when unset.</summary>
    internal static string GameExePath()
    {
        var settings = Settings;
        if (settings.GameDir.Length == 0)
            return string.Empty;
        if (settings.GameExe.Length > 0)
        {
            string explicitPath = Path.Combine(settings.GameDir, settings.GameExe.Replace('/', '\\'));
            if (File.Exists(explicitPath))
                return explicitPath;
        }
        string conventional = Path.Combine(settings.GameDir, LauncherScan.GameExeName);
        return File.Exists(conventional) ? conventional : string.Empty;
    }

    /// <summary>True when a game directory is set and still contains the title.</summary>
    internal static bool GameReady() => GameExePath().Length > 0;
}
