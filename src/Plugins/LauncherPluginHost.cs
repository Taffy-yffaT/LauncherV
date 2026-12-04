using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Loads plugins from the <c>plugins</c> folder next to the launcher.
///
/// Each plugin gets its own <see cref="AssemblyLoadContext"/> with the contract assembly
/// shared from the launcher, so two plugins can ship different copies of the same
/// dependency without fighting, and unloading one never disturbs another. A plugin that
/// throws — in the constructor, in Initialize, even in its own render callback — is
/// disabled and logged; it never takes the launcher down with it.
/// </summary>
internal sealed class LauncherPluginHost
{
    private readonly List<LoadedPlugin> _plugins = [];
    private readonly Dictionary<string, IPluginSettings> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);
    // 禁用列表文件这次启动前是否存在：不存在 = 首次运行，默认把所有插件关掉（见 DisableAllOnFirstRun）。
    private bool _disabledListExisted;
    private readonly LauncherPluginServices _services;
    private bool _started;

    internal LauncherPluginHost(LauncherPluginServices services)
    {
        _services = services;
        LoadDisabledList();
        LoadPreferences();
    }

    internal IReadOnlyList<LoadedPlugin> Plugins => _plugins;

    // ---- user-facing management -------------------------------------------------

    private static string DisabledListPath()
    {
        string dataDir = LauncherPaths.DataDir;
        return Path.Combine(dataDir, "plugins-disabled.json");
    }

    private void LoadDisabledList()
    {
        try
        {
            string path = DisabledListPath();
            _disabledListExisted = File.Exists(path);
            if (!_disabledListExisted)
                return;
            using var stream = File.OpenRead(path);
            if (System.Text.Json.JsonSerializer.Deserialize<List<string>>(stream, PluginJson.Options) is { } ids)
            {
                foreach (string id in ids)
                    if (id.Length > 0)
                        _disabled.Add(id);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            LauncherLog.Write("plugins", $"禁用列表读取失败：{error.Message}");
        }
    }

    private void SaveDisabledList()
    {
        try
        {
            string path = DisabledListPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            System.Text.Json.JsonSerializer.Serialize(stream, _disabled.ToList(), PluginJson.Options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"禁用列表写入失败：{error.Message}");
        }
    }

    internal bool IsDisabled(string pluginId) => _disabled.Contains(pluginId);

    // ---- small on/off preferences shared by the plugin page ----------------------

    private readonly Dictionary<string, bool> _prefs = new(StringComparer.OrdinalIgnoreCase);

    private static string PreferencesPath() =>
        Path.Combine(LauncherPaths.DataDir, "plugins-prefs.json");

    private void LoadPreferences()
    {
        try
        {
            string path = PreferencesPath();
            if (!File.Exists(path))
                return;
            using var stream = File.OpenRead(path);
            if (System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, bool>>(stream,
                    PluginJson.Options) is { } stored)
            {
                foreach (var pair in stored)
                    _prefs[pair.Key] = pair.Value;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            LauncherLog.Write("plugins", $"插件偏好读取失败：{error.Message}");
        }
    }

    private void SavePreferences()
    {
        try
        {
            string path = PreferencesPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            System.Text.Json.JsonSerializer.Serialize(stream, _prefs, PluginJson.Options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"插件偏好写入失败：{error.Message}");
        }
    }

    internal bool GetPreference(string key, bool fallback) =>
        _prefs.TryGetValue(key, out bool value) ? value : fallback;

    internal void SetPreference(string key, bool value)
    {
        _prefs[key] = value;
        SavePreferences();
    }

    /// <summary>Preference key for "do not warn again before removing a plugin".</summary>
    internal const string SkipRemoveWarningKey = "skipRemoveWarning";

    /// <summary>Preference key for the built-in home canvas being switched on.</summary>
    internal const string CanvasEnabledKey = "canvasEnabled";

    /// <summary>
    /// Turn a plugin on or off. A disabled plugin contributes no widgets; the choice is
    /// remembered so it stays off on the next start. Turning one back on reloads it in
    /// place, so no restart is needed.
    /// </summary>
    internal bool SetEnabled(string pluginId, bool enabled)
    {
        var plugin = _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null)
            return false;

        if (enabled)
        {
            if (!_disabled.Remove(pluginId))
            {
                plugin.UserDisabled = false;
                return true;
            }
            SaveDisabledList();
            // Reload it from disk now: it was never instantiated while disabled.
            plugin.UserDisabled = false;
            if (plugin.Instance is null && !plugin.Enabled)
                Reload(plugin);
            return plugin.Enabled;
        }

        _disabled.Add(pluginId);
        SaveDisabledList();
        plugin.UserDisabled = true;
        plugin.Enabled = false;
        // Unload the assembly as well, so "disabled" also means "not resident".
        plugin.ReleaseReferences();
        return true;
    }

    private void Reload(LoadedPlugin plugin)
    {
        string folder = plugin.Folder;
        _plugins.Remove(plugin);
        LoadOne(folder);
    }

    /// <summary>Copy a plugin folder (or a folder containing one) into <c>plugins/</c>.</summary>
    internal (bool Ok, string Message) Install(string sourceDirectory)
    {
        try
        {
            if (!Directory.Exists(sourceDirectory))
                return (false, "目录不存在");

            // Accept either the plugin folder itself or a parent that contains it.
            string root = File.Exists(Path.Combine(sourceDirectory, PluginContract.ManifestFileName))
                ? sourceDirectory
                : FindManifestParent(sourceDirectory);
            if (root.Length == 0)
                return (false, $"没有找到 {PluginContract.ManifestFileName}");

            string name = Path.GetFileName(root);
            string target = Path.Combine(PluginRoot(), name);
            if (Directory.Exists(target))
                return (false, $"已存在同名插件目录：{name}");

            Directory.CreateDirectory(PluginRoot());
            CopyTree(root, target);
            ScanForNew();
            return (true, $"已安装：{Path.GetFileName(target)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, error.Message);
        }
    }

    private static string FindManifestParent(string directory)
    {
        try
        {
            foreach (string child in Directory.GetDirectories(directory))
            {
                if (File.Exists(Path.Combine(child, PluginContract.ManifestFileName)))
                    return child;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
        return string.Empty;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (string child in Directory.GetDirectories(source))
            CopyTree(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    /// <summary>
    /// Remove a plugin from disk.
    ///
    /// A loaded assembly cannot be deleted on Windows, so the folder is renamed out of
    /// the scan path and deleted on the next start. The entry disappears immediately.
    /// </summary>
    internal (bool Ok, string Message) Remove(string pluginId)
    {
        var plugin = _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null)
            return (false, "没有找到插件");

        try
        {
            // Drop the live plugin first: unloading frees the assembly so the files can be
            // deleted right away instead of waiting for the next start.
            string folder = plugin.Folder;
            plugin.ReleaseReferences();
            plugin.Enabled = false;

            _plugins.Remove(plugin);
            _disabled.Remove(pluginId);
            SaveDisabledList();
            _settings.Remove(pluginId);

            // Let the GC finish the unload before touching the files on disk.
            GC.Collect();
            GC.WaitForPendingFinalizers();

            try
            {
                Directory.Delete(folder, recursive: true);
                return (true, "已移除");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Still locked (a plugin may hold a file handle). Park the folder outside
                // the scan path and say so plainly.
                string? parent = Path.GetDirectoryName(folder);
                if (parent is not null)
                {
                    string marker = Path.Combine(parent,
                        $".removed-{Path.GetFileName(folder)}-{DateTime.Now:yyyyMMddHHmmss}");
                    try
                    {
                        Directory.Move(folder, marker);
                        return (true, "已移除（文件将在下次启动时清理）");
                    }
                    catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
                    {
                        return (true, $"已停用；文件被占用，重启启动器后会再尝试删除（{moveError.Message}）");
                    }
                }
                return (true, $"已停用；文件删除失败（{error.Message}）");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (false, error.Message);
        }
    }

    /// <summary>Delete folders left behind by an earlier <see cref="Remove"/>.</summary>
    internal void CleanupRemoved()
    {
        try
        {
            string root = PluginRoot();
            if (!Directory.Exists(root))
                return;
            foreach (string dir in Directory.GetDirectories(root, ".removed-*"))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    LauncherLog.Write("plugins", $"已清理残留插件目录：{Path.GetFileName(dir)}");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Still locked; try again next time.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static string PluginRootForManagement() => PluginRoot();

    internal static string PluginRoot()
    {
        string baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, PluginContract.PluginDirectoryName);
    }

    /// <summary>Discover, validate and initialize every plugin. Never throws.</summary>
    internal void Start()
    {
        if (_started)
            return;
        _started = true;
        ScanForNew();
        DisableAllOnFirstRun();
    }

    /// <summary>
    /// 首次启动把发现的插件全部关掉。
    ///
    /// 插件是"执行第三方代码"的能力，默认应该是**关着**的 —— 之前的默认是"装上就开"，
    /// 结果第一次进启动器，首页凭空多出几个组件，用户并不知道它们从哪来。
    /// 用「禁用列表文件是否存在」当判据：文件一旦写出来，之后就完全听用户的，
    /// 他开了哪个就一直是开的，不会再被这里覆盖。
    /// </summary>
    private void DisableAllOnFirstRun()
    {
        if (_disabledListExisted || _plugins.Count == 0)
            return;

        foreach (var plugin in _plugins)
        {
            _disabled.Add(plugin.Manifest.Id);
            plugin.UserDisabled = true;
            plugin.Enabled = false;
        }

        SaveDisabledList();
        LauncherLog.Write("plugins",
            $"首次启动：{_plugins.Count} 个插件默认全部关闭（可在 设置 → 插件 里逐个开启）");
    }

    /// <summary>
    /// Pick up plugin folders added while the launcher is running.
    ///
    /// This is what makes "drop the folder in and it works" true: the launcher re-scans
    /// whenever its window becomes active, so a plugin copied into <c>plugins/</c> shows
    /// up without restarting. Already loaded ids are skipped.
    /// </summary>
    internal List<LoadedPlugin> ScanForNew()
    {
        var added = new List<LoadedPlugin>();
        string root;
        try
        {
            root = PluginRoot();
            if (!Directory.Exists(root))
                return added;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            LauncherLog.Write("plugins", $"无法读取插件目录：{error.Message}");
            return added;
        }

        string[] folders;
        try
        {
            folders = Directory.GetDirectories(root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"枚举插件失败：{error.Message}");
            return added;
        }

        Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            int before = _plugins.Count;
            if (IsAlreadyLoaded(folder))
                continue;
            LoadOne(folder);
            if (_plugins.Count > before)
                added.Add(_plugins[^1]);
        }

        if (added.Count > 0)
            LauncherLog.Write("plugins",
                $"新增插件 {added.Count} 个，当前可用 {_plugins.Count(p => p.Enabled)} 个");
        return added;
    }

    private bool IsAlreadyLoaded(string folder)
    {
        string name = Path.GetFileName(folder);
        if (_plugins.Any(plugin => string.Equals(plugin.Folder, folder, StringComparison.OrdinalIgnoreCase)))
            return true;

        // A folder that has no manifest yet is not a plugin; leave it alone silently.
        string manifestPath = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!File.Exists(manifestPath))
            return true;

        try
        {
            using var stream = File.OpenRead(manifestPath);
            var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
            if (manifest is not null && manifest.Id.Length > 0 &&
                _plugins.Any(plugin => string.Equals(plugin.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or InvalidDataException)
        {
            // Fall through: LoadOne reports the parse error with the folder name.
        }

        _ = name;
        return false;
    }

    private void LoadOne(string folder)
    {
        string name = Path.GetFileName(folder);
        string manifestPath = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            LauncherLog.Write("plugins", $"{name}：缺少 {PluginContract.ManifestFileName}，已跳过");
            return;
        }

        PluginManifest manifest;
        try
        {
            using var stream = File.OpenRead(manifestPath);
            manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options)
                       ?? throw new InvalidDataException("清单为空");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or InvalidDataException)
        {
            LauncherLog.Write("plugins", $"{name}：清单解析失败 —— {error.Message}");
            return;
        }

        // 清单校验规则放在契约里（PluginManifest.IsLoadable），测试与宿主共用同一份判定。
        if (!manifest.IsLoadable(out string reason))
        {
            LauncherLog.Write("plugins", $"{name}：{reason}，已跳过");
            return;
        }
        if (_plugins.Any(p => string.Equals(p.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
        {
            LauncherLog.Write("plugins", $"{name}：插件 id {manifest.Id} 重复，已跳过");
            return;
        }

        var loaded = new LoadedPlugin(manifest, folder);

        // A plugin the player switched off is remembered by id and never instantiated.
        if (_disabled.Contains(manifest.Id))
        {
            loaded.UserDisabled = true;
            loaded.Enabled = false;
            _plugins.Add(loaded);
            return;
        }

        // A manifest-only plugin declares its widgets as data. It has no code to load,
        // which is what makes "drop the folder in and it works" true.
        if (manifest.EntryAssembly.Length == 0)
        {
            loaded.DeclarativeWidgets.AddRange(manifest.Widgets);
            loaded.Enabled = true;
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：已加载声明式插件（{manifest.Widgets.Count} 个组件）");
            return;
        }

        string assemblyPath = Path.GetFullPath(Path.Combine(folder, manifest.EntryAssembly));
        if (!File.Exists(assemblyPath))
        {
            loaded.Error = $"入口程序集不存在：{manifest.EntryAssembly}";
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：{loaded.Error}");
            return;
        }

        try
        {
            var context = new PluginLoadContext(assemblyPath);
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            string typeName = manifest.EntryType.Length > 0
                ? manifest.EntryType
                : assembly.GetTypes().FirstOrDefault(t => typeof(ILauncherPlugin).IsAssignableFrom(t))?.FullName
                  ?? string.Empty;
            if (typeName.Length == 0)
                throw new InvalidOperationException("没有找到实现 ILauncherPlugin 的类型");

            if (assembly.GetType(typeName) is not { } type)
                throw new InvalidOperationException($"找不到类型 {typeName}");

            // The plugin compiled against its own copy of the contract; if the load
            // context handed it a different Assembly, the instance fails this cast and
            // the mismatch is worth naming exactly.
            if (Activator.CreateInstance(type) is not ILauncherPlugin instance)
            {
                string contract = typeof(ILauncherPlugin).Assembly.GetName().Version?.ToString() ?? "?";
                throw new InvalidOperationException(
                    $"{typeName} 未实现本启动器加载的插件契约（契约程序集 v{contract}）。" +
                    "插件应当只引用 LauncherVI.PluginApi，且不要自带它的副本。");
            }

            loaded.Context = context;
            loaded.Instance = instance;
            loaded.Enabled = true;

            var widgetProvider = instance as IWidgetProvider;
            if (widgetProvider is not null)
            {
                foreach (var descriptor in widgetProvider.GetWidgets())
                    loaded.CodeWidgets.Add(descriptor);
            }
            if (instance is ICommandProvider commandProvider)
                loaded.Commands.AddRange(commandProvider.GetCommands());
            if (instance is ISurfaceProvider surfaceProvider)
                loaded.SurfaceProvider = surfaceProvider;

            instance.Initialize(new PluginHostFacade(manifest, _services, _settings, this));
            _plugins.Add(loaded);
            LauncherLog.Write("plugins",
                $"{name}：已加载（{loaded.CodeWidgets.Count} 个组件，{loaded.Commands.Count} 个命令）");
        }
        catch (Exception error)
        {
            loaded.Enabled = false;
            loaded.Error = error.Message;
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：加载失败 —— {error}");
        }
    }

    internal IPluginSettings SettingsFor(string pluginId)
    {
        if (_settings.TryGetValue(pluginId, out var existing))
            return existing;
        var created = new PluginSettingsStore(pluginId);
        _settings[pluginId] = created;
        return created;
    }

    /// <summary>Enabled plugins that provide a live UI surface.</summary>
    internal IEnumerable<LoadedPlugin> SurfacePlugins() =>
        _plugins.Where(plugin => plugin.Enabled && plugin.SurfaceProvider is not null);

    /// <summary>Every widget contributed by a working plugin, already namespaced.</summary>
    internal IEnumerable<(LoadedPlugin Plugin, WidgetDescriptor Descriptor)> AllWidgets()
    {
        foreach (var plugin in _plugins)
        {
            if (!plugin.Enabled)
                continue;
            foreach (var descriptor in plugin.CodeWidgets)
                yield return (plugin, descriptor);
        }
    }

    /// <summary>Runs a plugin callback so a faulty plugin cannot break the caller.</summary>
    internal T? Guard<T>(LoadedPlugin plugin, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception error)
        {
            plugin.Failures++;
            if (plugin.Failures <= 3)
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：回调失败 —— {error}");
            if (plugin.Failures == 3)
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：连续失败，后续错误不再记录");
            return default;
        }
    }

    internal void Shutdown()
    {
        foreach (var plugin in _plugins)
        {
            if (plugin.Instance is null)
                continue;
            try
            {
                plugin.Instance.Shutdown();
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：Shutdown 抛错 —— {error.Message}");
            }
        }
    }
}

/// <summary>One discovered plugin and its runtime state.</summary>
internal sealed class LoadedPlugin
{
    internal LoadedPlugin(PluginManifest manifest, string folder)
    {
        Manifest = manifest;
        Folder = folder;
    }

    internal PluginManifest Manifest { get; }
    internal string Folder { get; }
    internal bool Enabled { get; set; }

    /// <summary>True when the player switched it off in settings (not a load failure).</summary>
    internal bool UserDisabled { get; set; }

    internal string Error { get; set; } = string.Empty;
    internal int Failures { get; set; }
    internal AssemblyLoadContext? Context { get; set; }
    internal ILauncherPlugin? Instance { get; set; }

    /// <summary>Set when the plugin is an <see cref="ISurfaceProvider"/>; built lazily.</summary>
    internal ISurfaceProvider? SurfaceProvider { get; set; }

    /// <summary>
    /// Drop every reference into the plugin's load context so it can actually be
    /// unloaded: the instance, its contract objects and the delegates the canvas holds.
    /// </summary>
    internal void ReleaseReferences()
    {
        try
        {
            Instance?.Shutdown();
        }
        catch (Exception)
        {
            // A failing Shutdown must not block unloading.
        }

        Instance = null;
        SurfaceProvider = null;
        CodeWidgets.Clear();
        DeclarativeWidgets.Clear();
        Commands.Clear();

        if (Context is { IsCollectible: true } context)
        {
            context.Unload();
            Context = null;
        }
    }
    internal List<WidgetDescriptor> CodeWidgets { get; } = [];
    internal List<DeclarativeWidget> DeclarativeWidgets { get; } = [];
    internal List<PluginCommand> Commands { get; } = [];
}

/// <summary>
/// Isolates a plugin's dependencies. The contract assembly and the framework come from
/// the launcher so interface identity matches; everything else resolves from the
/// plugin's own folder first.
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    internal PluginLoadContext(string pluginAssemblyPath)
        : base($"plugin:{Path.GetFileNameWithoutExtension(pluginAssemblyPath)}", isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Share the contract, and share every WinUI / Windows SDK assembly with the host.
        //
        // WinUI cannot be loaded twice into one process, and a plugin that brought its own
        // copy would produce a second set of FrameworkElement types — every cast across the
        // boundary would fail. Returning null defers to the default context, which already
        // has the host's copies loaded.
        if (MustShareWithHost(assemblyName.Name))
            return null;

        string? path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    private static readonly string[] SharedPrefixes =
    [
        "Microsoft.WinUI",
        "Microsoft.UI.",
        "Microsoft.WindowsAppSDK",
        "Microsoft.Windows.SDK.NET",
        "Microsoft.Windows.SDK.BuildTools",
        "Microsoft.Web.WebView2",
        "WinRT.Runtime",
        "Microsoft.InteractiveExperiences",
        "WinRT.Interop",
    ];

    private static bool MustShareWithHost(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        if (string.Equals(name, typeof(ILauncherPlugin).Assembly.GetName().Name,
                StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string prefix in SharedPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        string? path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}