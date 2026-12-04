namespace LauncherVI.Plugins;

/// <summary>
/// The plugin contract version this assembly implements.
///
/// A plugin declares the contract it was built against in its manifest. The host
/// refuses to load a plugin that asks for a newer contract than it implements, so an
/// old launcher never half-loads a plugin written against a future API.
/// </summary>
public static class PluginContract
{
    /// <summary>Bumped whenever an existing interface changes shape.</summary>
    public const int Version = 1;

    /// <summary>File name every plugin entry assembly uses, so discovery is unambiguous.</summary>
    public const string ManifestFileName = "plugin.json";

    /// <summary>Folder scanned next to the launcher executable.</summary>
    public const string PluginDirectoryName = "plugins";
}

/// <summary>
/// What a plugin tells the launcher about itself, read from <c>plugin.json</c> before
/// the entry assembly is loaded. Everything here must be safe to display as-is.
/// </summary>
public sealed class PluginManifest
{
    /// <summary>Stable identity, e.g. <c>com.example.clock</c>. Used for settings and layout keys.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Human readable name shown in the plugin list.</summary>
    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = "1.0.0";

    public string Author { get; set; } = string.Empty;

    /// <summary>One line describing what the plugin adds.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Entry assembly file name, relative to the plugin folder.</summary>
    public string EntryAssembly { get; set; } = string.Empty;

    /// <summary>Fully qualified type implementing <see cref="ILauncherPlugin"/>.</summary>
    public string EntryType { get; set; } = string.Empty;

    /// <summary>Contract version the plugin was compiled against.</summary>
    public int ContractVersion { get; set; } = PluginContract.Version;

    /// <summary>Capabilities the plugin wants. Anything not listed is denied.</summary>
    public List<string> Capabilities { get; set; } = [];

    /// <summary>
    /// Declarative widgets. A plugin that only draws from host data can ship these and
    /// no code at all — the host renders them straight from JSON.
    /// </summary>
    public List<DeclarativeWidget> Widgets { get; set; } = [];

    /// <summary>
    /// Whether this manifest is worth trying to load, and if not, why.
    ///
    /// Kept here rather than in the host so the same rule can be exercised by tests
    /// without a UI: a manifest that fails this check must never take the launcher down
    /// with it, and that has to be provable.
    /// </summary>
    public bool IsLoadable(out string reason)
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            reason = "清单缺少 id";
            return false;
        }
        if (ContractVersion > PluginContract.Version)
        {
            reason = $"需要契约 v{ContractVersion}，当前启动器为 v{PluginContract.Version}";
            return false;
        }
        if (string.IsNullOrWhiteSpace(EntryAssembly))
        {
            reason = "清单缺少入口程序集";
            return false;
        }
        if (string.IsNullOrWhiteSpace(EntryType))
        {
            reason = "清单缺少入口类型";
            return false;
        }

        reason = string.Empty;
        return true;
    }
}

/// <summary>
/// A widget described entirely as data, so "drop the folder in and it works" holds
/// without compiling anything.
/// </summary>
public sealed class DeclarativeWidget
{
    /// <summary>Unique within the plugin.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Display name; may be a plain string or a localized map in <c>titles</c>.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Optional localized titles, keyed by language code (<c>zh-CN</c>, <c>en</c>, …).</summary>
    public Dictionary<string, string> Titles { get; set; } = [];

    public string Glyph { get; set; } = "\uE8A5";

    public double Width { get; set; } = 260;

    public double Height { get; set; } = 96;

    /// <summary>The body to render. Bindings inside use <c>{token}</c> placeholders.</summary>
    public UiNode Body { get; set; } = new();
}