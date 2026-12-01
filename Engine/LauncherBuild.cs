using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class BuildRecipe
{
    internal string Repo { get; init; } = string.Empty;
    internal string Upstream { get; init; } = "Marvisak/VIctory";
    internal bool IsVictoryFork { get; init; } = true;
    internal string Confidence { get; init; } = "guess";
    internal List<List<string>> PreCommands { get; init; } = [];
    internal List<string> Command { get; init; } = ["cargo", "build", "--locked", "--release", "-p", "victory"];
    internal string ProfileDir { get; init; } = "target/release";
    internal List<string> Artifacts { get; init; } = ["victory.exe"];
    internal List<string> ExtraFiles { get; init; } = [];
    internal string RunExe { get; init; } = "victory.exe";
    internal List<string> RunArgs { get; init; } = ["run", "{gameExe}", "--execute"];
    internal Dictionary<string, string> ExtraEnv { get; init; } = new(StringComparer.Ordinal);
    internal JsonObject? Preload { get; init; }
    internal string Note { get; init; } = string.Empty;
}

internal sealed class ToolchainReport
{
    internal bool RustOk { get; init; }
    internal string RustVersion { get; init; } = string.Empty;
    internal string RustToolchain { get; init; } = string.Empty;
    internal string RustError { get; init; } = string.Empty;
    internal bool MsvcOk { get; init; }
    internal string Vcvars { get; init; } = string.Empty;
    internal string MsvcYear { get; init; } = string.Empty;
    internal string MsvcEdition { get; init; } = string.Empty;
    internal string MsvcVersion { get; init; } = string.Empty;
    internal string MsvcError { get; init; } = string.Empty;
    internal bool SdkOk { get; init; }
    internal string SdkVersion { get; init; } = string.Empty;
    internal List<string> SdkVersions { get; init; } = [];
    internal string SdkError { get; init; } = string.Empty;
    internal bool GitOk { get; init; }
    internal string GitVersion { get; init; } = string.Empty;
    internal string GitError { get; init; } = string.Empty;
    internal bool Ready { get; init; }
    internal List<string> Missing { get; init; } = [];
    internal string TargetDir { get; init; } = string.Empty;

    internal string Summary => Ready
        ? $"Rust {RustVersion}｜MSVC {MsvcYear} {MsvcEdition}｜SDK {SdkVersion}"
        : $"缺少：{string.Join("、", Missing)}";
}

internal sealed class ForkReport
{
    internal bool IsFork { get; init; }
    internal string Confidence { get; init; } = "none";
    internal List<string> Evidence { get; init; } = [];
    internal int Score { get; init; }
}

internal sealed class SourceFetchResult
{
    internal bool Ok { get; init; }
    internal string Dir { get; init; } = string.Empty;
    internal string Method { get; init; } = string.Empty;
    internal string Branch { get; init; } = string.Empty;
    internal string Commit { get; init; } = string.Empty;
    internal string Error { get; init; } = string.Empty;
}

internal sealed class BuildOutcome
{
    internal bool Ok { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal InstalledPort? Port { get; init; }
    internal string Version { get; init; } = string.Empty;
}

internal sealed class BuildUpdateReport
{
    internal bool HasUpdate { get; init; }
    internal string Current { get; init; } = string.Empty;
    internal string Latest { get; init; } = string.Empty;
    internal string Reason { get; init; } = string.Empty;
    internal string Commit { get; init; } = string.Empty;
    internal string Date { get; init; } = string.Empty;
}

/// <summary>
/// Source build engine.
///
/// Some repositories publish no release at all and can only be compiled locally
/// (mostly VIctory forks). This covers the whole chain: pick a build recipe,
/// probe the toolchain, fetch the source, run cargo inside it (calling
/// vcvars64.bat first), copy only the runtime files into the port directory, and
/// record the version as <c>&lt;branch&gt;@&lt;short commit&gt;</c>.
/// </summary>
internal static class LauncherBuild
{
    private const string RecipesResource = "LauncherVI.Engine.build-recipes.json";

    private static readonly string[] VsEditions = ["Community", "Professional", "Enterprise", "BuildTools", "Preview"];
    private static readonly string[] VsYears = ["2022", "2019"];

    private static JsonObject? _recipes;
    private static readonly object RecipeGate = new();

    // ── recipes ───────────────────────────────────────────────────────────
    private static JsonObject? LoadRecipes(bool force = false)
    {
        lock (RecipeGate)
        {
            if (_recipes is not null && !force)
                return _recipes;
            try
            {
                _recipes = LauncherResources.ReadJson(RecipesResource) as JsonObject;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or IOException)
            {
                LauncherLog.Write("build", $"构建配方读取失败：{error.Message}");
                _recipes = null;
            }
            return _recipes;
        }
    }

    internal static (bool Ok, string Error, int Count) RecipesMeta()
    {
        var data = LoadRecipes();
        if (data is null)
            return (false, "构建配方文件缺失或损坏", 0);
        int count = data["recipes"] is JsonObject recipes ? recipes.Count : 0;
        return (true, string.Empty, count);
    }

    /// <summary>Generic fallback recipe: any VIctory fork builds with the upstream default command.</summary>
    private static BuildRecipe GuessRecipe(string repo)
    {
        var data = LoadRecipes();
        var common = data?["common"] as JsonObject;
        var command = ReadStrings(common?["defaultCommand"]);
        var extraFiles = ReadStrings(common?["extraFiles"]);

        return new BuildRecipe
        {
            Repo = repo,
            Confidence = "guess",
            Command = command.Count > 0 ? command : ["cargo", "build", "--locked", "--release", "-p", "victory"],
            ExtraFiles = extraFiles,
            Note = "未收录的 VIctory 分支，按上游默认 cargo 命令构建。",
        };
    }

    private static List<string> ReadStrings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item?.GetValue<string>() ?? string.Empty).Where(text => text.Length > 0).ToList()
            : [];

    private static List<List<string>> ReadCommandList(JsonNode? node)
    {
        var output = new List<List<string>>();
        if (node is not JsonArray array)
            return output;
        foreach (var item in array)
        {
            var command = ReadStrings(item);
            if (command.Count > 0)
                output.Add(command);
        }
        return output;
    }

    private static BuildRecipe ParseRecipe(string repo, JsonObject obj) => new()
    {
        Repo = repo,
        Upstream = obj["upstream"]?.GetValue<string>() ?? "Marvisak/VIctory",
        IsVictoryFork = obj["isVictoryFork"]?.GetValue<bool>() ?? true,
        Confidence = obj["confidence"]?.GetValue<string>() ?? "guess",
        PreCommands = ReadCommandList(obj["preCommands"]),
        Command = ReadStrings(obj["command"]) is { Count: > 0 } command ? command : ["cargo", "build", "--locked", "--release", "-p", "victory"],
        ProfileDir = obj["profileDir"]?.GetValue<string>() ?? "target/release",
        Artifacts = ReadStrings(obj["artifacts"]) is { Count: > 0 } artifacts ? artifacts : ["victory.exe"],
        ExtraFiles = ReadStrings(obj["extraFiles"]),
        RunExe = obj["runExe"]?.GetValue<string>() ?? "victory.exe",
        RunArgs = ReadStrings(obj["runArgs"]) is { Count: > 0 } runArgs ? runArgs : ["run", "{gameExe}", "--execute"],
        ExtraEnv = ReadMap(obj["extraEnv"]),
        Preload = obj["preload"] as JsonObject,
        Note = obj["note"]?.GetValue<string>() ?? string.Empty,
    };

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

    /// <summary>The build recipe for a repo: exact match, else a generic VIctory fallback.</summary>
    internal static (BuildRecipe? Recipe, bool Exact) RecipeFor(string repo)
    {
        var data = LoadRecipes();
        var table = data?["recipes"] as JsonObject;
        if (table is not null)
        {
            foreach (var (name, value) in table)
            {
                if (!string.Equals(name, repo, StringComparison.OrdinalIgnoreCase) || value is not JsonObject obj)
                    continue;
                return (ParseRecipe(repo, obj), true);
            }
        }

        string nameOnly = repo.Contains('/') ? repo[(repo.LastIndexOf('/') + 1)..] : repo;
        var fingerprint = data?["victoryFingerprint"] as JsonObject;
        string pattern = fingerprint?["repoPattern"]?.GetValue<string>() ?? string.Empty;
        bool looksVictory = pattern.Length > 0 &&
                            (Regex.IsMatch(nameOnly, pattern, RegexOptions.IgnoreCase) ||
                             Regex.IsMatch(repo, pattern, RegexOptions.IgnoreCase));
        return looksVictory ? (GuessRecipe(repo), false) : (null, false);
    }

    internal static bool IsBuildable(LauncherAdapter? adapter) =>
        adapter is not null && (adapter.Buildable || adapter.Deploy.Strategy == "build-from-source");

    /// <summary>Translate a recipe into the launch contract the launch engine uses.</summary>
    internal static AdapterLaunch LaunchFromRecipe(BuildRecipe recipe)
    {
        var data = LoadRecipes();
        var fingerprint = data?["victoryFingerprint"] as JsonObject;
        var baseLaunch = fingerprint?["defaultLaunch"] as JsonObject;

        bool isVictoryExe = Regex.IsMatch(recipe.RunExe, @"(^|[\\/])victory\.exe$", RegexOptions.IgnoreCase);
        var argsTemplate = LaunchTemplateItem.Parse(
            new JsonArray([.. recipe.RunArgs.Select(part => (JsonNode)JsonValue.Create(part)!) ]));

        var envParams = isVictoryExe ? ReadMap(baseLaunch?["envParams"]) : [];
        var cacheKeys = ReadStrings(baseLaunch?["cacheEnvKeys"]);
        return new AdapterLaunch
        {
            Exe = recipe.RunExe,
            ArgsTemplate = argsTemplate,
            AlwaysArgs = [],
            SeriesArgs = isVictoryExe ? ReadStrings(baseLaunch?["seriesArgs"]) : [],
            EnvParams = envParams,
            SupportsSet = isVictoryExe && (baseLaunch?["supportsSet"]?.GetValue<bool>() ?? true),
            GuiOnly = false,
            CacheEnvKeys = cacheKeys.Count > 0 ? cacheKeys : ["VICTORY_CACHE_DIR"],
            // A recipe was checked per repository, so mark it verified: that stops
            // background probing from rewriting a .ps1 wrapper into something worse.
            Verified = true,
            Notes = $"源码编译产物（{recipe.Repo}，配方置信度 {recipe.Confidence}）",
        };
    }

    /// <summary>The preload step a recipe declares, or null.</summary>
    internal static AdapterPreload? PreloadFromRecipe(BuildRecipe recipe)
    {
        var preload = recipe.Preload;
        if (preload is null)
            return null;
        string exe = preload["exe"]?.GetValue<string>() ?? string.Empty;
        if (exe.Length == 0)
            return null;

        var template = LaunchTemplateItem.Parse(
            new JsonArray([.. ReadStrings(preload["argsTemplate"]).Select(part => (JsonNode)JsonValue.Create(part)!) ]));

        var cacheKeys = ReadStrings(preload["cacheEnvKeys"]);
        return new AdapterPreload
        {
            Exe = exe,
            ArgsTemplate = template,
            SupportsJobs = preload["supportsJobs"]?.GetValue<bool>() ?? true,
            SupportsMode = false,
            CacheEnvKeys = cacheKeys.Count > 0 ? cacheKeys : ["VICTORY_CACHE_DIR"],
            Env = ReadMap(preload["env"]),
            Notes = $"源码编译产物的预编译步骤（{recipe.Repo}）",
        };
    }

    // ── toolchain ─────────────────────────────────────────────────────────
    private static (string Bat, string Year, string Edition, string Version)? FindVcvars()
    {
        string[] roots =
        [
            Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files",
            Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)",
        ];

        foreach (string root in roots)
        {
            foreach (string year in VsYears)
            {
                foreach (string edition in VsEditions)
                {
                    string baseDir = Path.Combine(root, "Microsoft Visual Studio", year, edition);
                    string bat = Path.Combine(baseDir, "VC", "Auxiliary", "Build", "vcvars64.bat");
                    if (!File.Exists(bat))
                        continue;

                    string msvcVersion = string.Empty;
                    try
                    {
                        string toolsDir = Path.Combine(baseDir, "VC", "Tools", "MSVC");
                        var versions = Directory.Exists(toolsDir)
                            ? Directory.EnumerateDirectories(toolsDir).Select(Path.GetFileName)
                                .Where(name => name is not null && Regex.IsMatch(name, @"^\d+\.\d+"))
                                .Select(name => name!).OrderBy(name => name, StringComparer.Ordinal).ToList()
                            : [];
                        msvcVersion = versions.Count > 0 ? versions[^1] : string.Empty;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                    }
                    return (bat, year, edition, msvcVersion);
                }
            }
        }
        return null;
    }

    private static (bool Ok, string Root, string Version, List<string> Versions) FindWindowsSdk()
    {
        string[] roots =
        [
            Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)",
                "Windows Kits", "10", "Include"),
            Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files",
                "Windows Kits", "10", "Include"),
        ];

        foreach (string root in roots)
        {
            if (!Directory.Exists(root))
                continue;
            try
            {
                var versions = Directory.EnumerateDirectories(root).Select(Path.GetFileName)
                    .Where(name => name is not null && Regex.IsMatch(name, @"^\d+\.\d+\.\d+"))
                    .Select(name => name!).OrderBy(name => name, StringComparer.Ordinal).ToList();
                if (versions.Count > 0)
                    return (true, root, versions[^1], versions);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return (false, string.Empty, string.Empty, []);
    }

    /// <summary>Probe Rust, MSVC, the Windows SDK and Git.</summary>
    internal static async Task<ToolchainReport> DetectToolchainAsync(CancellationToken cancellation)
    {
        var probe = await LauncherProcess.RunAsync("rustc", ["--version"], TimeSpan.FromSeconds(15), null, cancellation)
            .ConfigureAwait(false);
        string rustVersion = LauncherProcess.FirstLine(probe.Output.Length > 0 ? probe.Output : probe.Error);
        bool rustOk = probe.ExitCode == 0 && Regex.IsMatch(rustVersion, @"rustc\s+\d", RegexOptions.IgnoreCase);

        string toolchain = string.Empty;
        if (rustOk)
        {
            var show = await LauncherProcess.RunAsync("rustup", ["show", "active-toolchain"], TimeSpan.FromSeconds(15),
                null, cancellation).ConfigureAwait(false);
            toolchain = LauncherProcess.FirstLine(show.Output.Length > 0 ? show.Output : show.Error);
        }

        var vc = FindVcvars();
        var sdk = FindWindowsSdk();

        var gitProbe = await LauncherProcess.RunAsync("git", ["--version"], TimeSpan.FromSeconds(15), null, cancellation)
            .ConfigureAwait(false);
        string gitVersion = LauncherProcess.FirstLine(gitProbe.Output.Length > 0 ? gitProbe.Output : gitProbe.Error);
        bool gitOk = gitProbe.ExitCode == 0 && Regex.IsMatch(gitVersion, "git version", RegexOptions.IgnoreCase);

        var missing = new List<string>();
        if (!rustOk)
            missing.Add("rust");
        if (vc is null)
            missing.Add("msvc");
        if (!sdk.Ok)
            missing.Add("sdk");
        if (!gitOk)
            missing.Add("git");

        return new ToolchainReport
        {
            RustOk = rustOk,
            RustVersion = rustVersion,
            RustToolchain = toolchain,
            RustError = rustOk ? string.Empty : rustVersion.Length > 0 ? rustVersion : "未安装 Rust（rustup）",
            MsvcOk = vc is not null,
            Vcvars = vc?.Bat ?? string.Empty,
            MsvcYear = vc?.Year ?? string.Empty,
            MsvcEdition = vc?.Edition ?? string.Empty,
            MsvcVersion = vc?.Version ?? string.Empty,
            MsvcError = vc is null ? "未找到 vcvars64.bat（缺 Visual Studio C++ 桌面开发工作负载）" : string.Empty,
            SdkOk = sdk.Ok,
            SdkVersion = sdk.Version,
            SdkVersions = sdk.Versions,
            SdkError = sdk.Ok ? string.Empty : "未找到 Windows 10/11 SDK",
            GitOk = gitOk,
            GitVersion = gitVersion,
            GitError = gitOk ? string.Empty : "未安装 Git",
            Ready = rustOk && vc is not null && sdk.Ok,
            Missing = missing,
            TargetDir = DefaultTargetDir(),
        };
    }

    /// <summary>
    /// Default CARGO_TARGET_DIR: a short path on the drive root. blake3's assembly
    /// step goes through ml64.exe, which fails with "A1009: line too long" when the
    /// target path is long — the community fix is to put target under C:\.
    /// </summary>
    internal static string DefaultTargetDir()
    {
        string dataDir = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA") ?? LauncherPaths.DataDir;
        string root = Path.GetPathRoot(Path.GetFullPath(dataDir)) ?? @"C:\";
        return Path.Combine(root, "vi-build");
    }

    /// <summary>The winget command that installs a missing toolchain piece.</summary>
    internal static (string Label, List<string> Args, string Url, string Command)? InstallCommand(string id)
    {
        var data = LoadRecipes();
        var toolchain = data?["toolchain"] as JsonObject;
        if (toolchain?[id] is not JsonObject entry)
            return null;
        var args = ReadStrings(entry["install"]);
        if (args.Count == 0)
            return null;
        string label = entry["label"]?.GetValue<string>() ?? id;
        string url = entry["url"]?.GetValue<string>() ?? string.Empty;
        string command = string.Join(' ', args.Select(part => part.Any(c => char.IsWhiteSpace(c) || c == '"') ? $"\"{part}\"" : part));
        return (label, args, url, command);
    }

    /// <summary>
    /// Read the environment vcvars64.bat sets.
    /// Writing a temporary .cmd and letting cmd parse it is required:
    /// <c>cmd /s /c "call vcvars64.bat && set"</c> treats the whole string as one
    /// quoted command, so &amp;&amp; and the redirect stop working and it exits 1
    /// with no output.
    /// </summary>
    internal static async Task<(bool Ok, Dictionary<string, string> Env, string Error)> VcvarsEnvAsync(string bat,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(bat) || !File.Exists(bat))
            return (false, [], "缺少 vcvars64.bat");

        string tempDir = Path.Combine(Path.GetTempPath(), "vi-launcher-build");
        LauncherPaths.EnsureDir(tempDir);
        string script = Path.Combine(tempDir, $"vcvars-{Environment.ProcessId}-{DateTime.UtcNow.Ticks}.cmd");
        string body = string.Join("\r\n",
            "@echo off",
            $"call \"{bat}\" >nul 2>nul",
            "echo __VI_VCVARS_EXIT__=%ERRORLEVEL%",
            "set",
            string.Empty);

        try
        {
            await File.WriteAllTextAsync(script, body, cancellation).ConfigureAwait(false);
            var result = await LauncherProcess.RunAsync("cmd.exe", ["/d", "/c", script], TimeSpan.FromSeconds(90), null,
                cancellation).ConfigureAwait(false);

            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int exitCode = result.ExitCode;
            foreach (string line in result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                int marker = line.IndexOf("__VI_VCVARS_EXIT__=", StringComparison.Ordinal);
                if (marker >= 0)
                {
                    if (int.TryParse(line[(marker + 20)..].Trim(), out int parsed))
                        exitCode = parsed;
                    continue;
                }
                int index = line.IndexOf('=');
                if (index <= 0)
                    continue;
                env[line[..index]] = line[(index + 1)..];
            }

            if (exitCode != 0)
                return (false, [], $"vcvars64.bat 退出码 {exitCode}");

            bool ok = env.ContainsKey("VCToolsInstallDir") || env.ContainsKey("VCINSTALLDIR") || env.ContainsKey("WindowsSdkDir");
            return (ok, env, ok ? string.Empty : "vcvars64.bat 未导出 VC 环境变量");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (false, [], error.Message);
        }
        finally
        {
            try { File.Delete(script); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    // ── source ────────────────────────────────────────────────────────────
    internal static async Task<string> DefaultBranchAsync(string repo, CancellationToken cancellation)
    {
        try
        {
            var body = await GithubApi.RepoAsync(repo, string.Empty, cancellation).ConfigureAwait(false);
            string branch = body?["default_branch"]?.GetValue<string>() ?? string.Empty;
            if (branch.Length > 0)
                return branch;
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or JsonException
                                          or OperationCanceledException)
        {
        }
        return "main";
    }

    /// <summary>Read the remote HEAD commit, used to tell whether upstream moved.</summary>
    internal static async Task<(bool Ok, string Sha, string Date, string Message, string Error)> RemoteHeadAsync(string repo,
        string branch, CancellationToken cancellation)
    {
        try
        {
            var body = await GithubApi.GetAsync(
                $"/repos/{repo}/commits?per_page=1&sha={Uri.EscapeDataString(branch)}", string.Empty, cancellation)
                .ConfigureAwait(false);
            if (body is JsonArray array && array.Count > 0 && array[0] is JsonObject item)
            {
                return (true,
                    item["sha"]?.GetValue<string>() ?? string.Empty,
                    item["commit"]?["committer"]?["date"]?.GetValue<string>() ?? string.Empty,
                    LauncherProcess.FirstLine(item["commit"]?["message"]?.GetValue<string>() ?? string.Empty),
                    string.Empty);
            }
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or JsonException
                                          or OperationCanceledException)
        {
        }

        // When the API is unreachable (rate limit, certificate, proxy), read the
        // same branch head with git ls-remote: no API quota, needs local Git.
        try
        {
            var result = await LauncherProcess.RunAsync("git",
                ["ls-remote", "--heads", $"https://github.com/{repo}.git", branch],
                TimeSpan.FromSeconds(30), null, cancellation).ConfigureAwait(false);
            foreach (string line in result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || !trimmed.Contains("refs/heads/", StringComparison.Ordinal))
                    continue;
                string sha = trimmed.Split('\t', ' ')[0];
                if (Regex.IsMatch(sha, "^[0-9a-f]{40}$", RegexOptions.IgnoreCase))
                    return (true, sha, string.Empty, string.Empty, string.Empty);
            }
            return (false, string.Empty, string.Empty, string.Empty, "无法读取上游提交");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, string.Empty, string.Empty, string.Empty, error.Message);
        }
    }

    private static Dictionary<string, string> ProxyEnv()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var settings = LauncherSettingsStore.Current;
        string proxy = settings.Cloud.Proxy;
        if (string.IsNullOrWhiteSpace(proxy))
            return env;
        foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
            env[key] = proxy;
        return env;
    }

    /// <summary>Fetch the source into <paramref name="dir"/> (git clone first, zip fallback).</summary>
    internal static async Task<SourceFetchResult> FetchSourceAsync(LauncherJob job, string repo, string dir,
        string? sourceMode, string? branch, CancellationToken cancellation)
    {
        string mode = sourceMode ?? "auto";
        string target = string.IsNullOrWhiteSpace(branch) ? await DefaultBranchAsync(repo, cancellation).ConfigureAwait(false) : branch;

        if (Directory.Exists(dir))
            LauncherPaths.DeleteTree(dir);
        LauncherPaths.EnsureDir(dir);

        if (mode != "zip")
        {
            job.Log($"拉取源码：git clone {repo}（分支 {target}）");
            var clone = await LauncherProcess.RunAsync("git",
                ["clone", "--depth", "1", "--single-branch", "--branch", target, "--", $"https://github.com/{repo}.git", dir],
                Timeout.InfiniteTimeSpan, null, cancellation, ProxyEnv()).ConfigureAwait(false);
            if (clone.ExitCode == 0)
            {
                var head = await LauncherProcess.RunAsync("git", ["rev-parse", "HEAD"], TimeSpan.FromSeconds(20), dir,
                    cancellation).ConfigureAwait(false);
                return new SourceFetchResult
                {
                    Ok = true,
                    Dir = dir,
                    Method = "git",
                    Branch = target,
                    Commit = LauncherProcess.FirstLine(head.Output),
                };
            }

            string detail = LauncherProcess.FirstLine(clone.Error) is { Length: > 0 } first
                ? first
                : LauncherProcess.FirstLine(clone.Output) is { Length: > 0 } second
                    ? second
                    : $"exit {clone.ExitCode}";
            job.Log($"git clone 失败：{detail}", "warn");
            if (mode == "git")
                return new SourceFetchResult { Dir = dir, Method = "git", Branch = target, Error = detail };
        }

        job.Log($"回退为源码压缩包下载：{repo}@{target}");
        string zipFile = Path.Combine(Path.GetDirectoryName(dir) ?? dir, $"{Path.GetFileName(dir)}.zip");
        string url = $"https://codeload.github.com/{repo}/zip/refs/heads/{Uri.EscapeDataString(target)}";
        try
        {
            var progress = new Progress<(long Received, long Total)>(pair =>
            {
                if (pair.Total <= 0)
                    return;
                double percent = (double)pair.Received / pair.Total * 100;
                job.SetProgress(Math.Min(20, 10 + percent * 0.1), "下载源码", $"{percent:F0}%");
            });
            await LauncherNet.DownloadAsync(url, zipFile, 2L * 1024 * 1024 * 1024, progress, cancellation)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                                          or OperationCanceledException)
        {
            return new SourceFetchResult { Dir = dir, Method = "zip", Branch = target, Error = $"下载源码失败：{error.Message}" };
        }

        string staging = dir + ".unzip";
        if (Directory.Exists(staging))
            LauncherPaths.DeleteTree(staging);
        try
        {
            await LauncherArchive.ExtractAsync(zipFile, staging, null, cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                                          or NotSupportedException or OperationCanceledException)
        {
            LauncherPaths.DeleteTree(zipFile);
            return new SourceFetchResult { Dir = dir, Method = "zip", Branch = target, Error = $"解压源码失败：{error.Message}" };
        }

        // GitHub zips carry one <repo>-<sha> folder; strip it.
        string inner = staging;
        try
        {
            var entries = Directory.EnumerateFileSystemEntries(staging).ToList();
            if (entries.Count == 1 && Directory.Exists(entries[0]))
                inner = entries[0];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            Directory.Move(inner, dir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherPaths.CopyTree(inner, dir);
        }
        if (Directory.Exists(staging))
            LauncherPaths.DeleteTree(staging);
        try { File.Delete(zipFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        return new SourceFetchResult { Ok = true, Dir = dir, Method = "zip", Branch = target };
    }

    /// <summary>Decide whether a source folder really is a VIctory fork.</summary>
    internal static ForkReport DetectVictoryFork(string dir, string repo)
    {
        var evidence = new List<string>();
        int score = 0;

        string ReadSafe(string file)
        {
            try
            {
                return File.Exists(file) ? File.ReadAllText(file) : string.Empty;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }

        string rootCargo = ReadSafe(Path.Combine(dir, "Cargo.toml"));
        if (rootCargo.Length > 0)
        {
            if (rootCargo.Contains("[workspace]", StringComparison.Ordinal) &&
                Regex.IsMatch(rootCargo, @"members\s*=\s*\[[^\]]*victory", RegexOptions.IgnoreCase))
            {
                evidence.Add("Cargo.toml 工作区包含 victory");
                score += 3;
            }
            if (Regex.IsMatch(rootCargo, @"^\s*name\s*=\s*""victory""", RegexOptions.Multiline))
            {
                evidence.Add("Cargo.toml 包名为 victory");
                score += 2;
            }
        }

        foreach (string relative in new[] { "crates/victory/Cargo.toml", "victory/Cargo.toml", "src/victory/Cargo.toml" })
        {
            if (!File.Exists(Path.Combine(dir, relative)))
                continue;
            evidence.Add($"存在 {relative}");
            score += 3;
            break;
        }

        foreach (string relative in new[] { "README.md", "readme.md", "README.MD" })
        {
            string text = ReadSafe(Path.Combine(dir, relative));
            if (text.Length == 0)
                continue;
            if (text.Contains("VIctory", StringComparison.Ordinal))
            {
                evidence.Add("README 提到 VIctory");
                score += 2;
            }
            if (text.Contains("game_scarlett_master.exe", StringComparison.OrdinalIgnoreCase))
            {
                evidence.Add("README 提到 game_scarlett_master.exe");
                score += 2;
            }
            break;
        }

        foreach (string relative in new[] { "scripts", "victory.example.toml", "rust-toolchain.toml", "rust-toolchain" })
        {
            if (!File.Exists(Path.Combine(dir, relative)) && !Directory.Exists(Path.Combine(dir, relative)))
                continue;
            evidence.Add($"存在 {relative}");
            score += 1;
        }

        string name = repo.Contains('/') ? repo[(repo.LastIndexOf('/') + 1)..] : repo;
        if (Regex.IsMatch(name, "victory|victoria|scarlett|vice-tay|yuk1|lnx-victory", RegexOptions.IgnoreCase))
        {
            evidence.Add($"仓库名 {name} 匹配 VIctory 命名");
            score += 2;
        }

        bool isFork = score >= 4;
        return new ForkReport
        {
            IsFork = isFork,
            Confidence = score >= 8 ? "high" : score >= 5 ? "medium" : isFork ? "low" : "none",
            Evidence = evidence,
            Score = score,
        };
    }

    // ── build ─────────────────────────────────────────────────────────────
    private static string ProfileName(BuildRecipe recipe)
    {
        string dir = recipe.ProfileDir.Replace('\\', '/');
        string name = dir.Contains('/') ? dir[(dir.LastIndexOf('/') + 1)..] : dir;
        return name.Length > 0 ? name : "release";
    }

    private static List<string> StripFlag(IEnumerable<string> command, string flag) =>
        command.Where(part => !string.Equals(part, flag, StringComparison.Ordinal)).ToList();

    private static async Task<(bool Ok, int Code, string Output, List<string> Command)> SpawnBuildAsync(LauncherJob job,
        string dir, List<string> command, Dictionary<string, string> env, CancellationToken cancellation,
        Action<string>? onLine = null)
    {
        if (command.Count == 0)
            return (false, -1, "构建命令为空", []);

        string file = command[0];
        var args = command.Skip(1).ToList();
        job.Log($"执行：{string.Join(' ', command)}");

        var output = new System.Text.StringBuilder();
        void Line(string text)
        {
            string trimmed = text.TrimEnd();
            if (trimmed.Length == 0)
                return;
            output.AppendLine(trimmed);
            onLine?.Invoke(trimmed);
            job.Log(trimmed);
        }

        var result = await LauncherProcess.RunAsync(file, args, Timeout.InfiniteTimeSpan, dir, cancellation, env, Line)
            .ConfigureAwait(false);
        if (result.Error.Length > 0)
            output.AppendLine(result.Error);
        return (result.ExitCode == 0, result.ExitCode, output.ToString(), command);
    }

    /// <summary>Plain-Chinese explanation for the common build failures.</summary>
    internal static string DescribeBuildFailure(string output)
    {
        if (Regex.IsMatch(output, @"link\.exe.*not found|linker.*not found", RegexOptions.IgnoreCase))
            return "找不到链接器 link.exe：需要安装 Visual Studio「使用 C++ 的桌面开发」工作负载（含 MSVC 与 Windows SDK）。";
        if (Regex.IsMatch(output, "A1009|line too long", RegexOptions.IgnoreCase))
            return @"汇编器报路径过长（ml64.exe A1009）：请把「构建输出目录」改成 C:\vi-build 这类短路径后重试。";
        if (Regex.IsMatch(output, @"failed to get.*rustup|toolchain.*not installed|not installed, try", RegexOptions.IgnoreCase))
            return "缺少 rust-toolchain.toml 指定的 Rust 工具链：执行 rustup toolchain install 后重试（启动器会自动安装）。";
        if (Regex.IsMatch(output, @"Cargo\.lock needs to be updated|--locked", RegexOptions.IgnoreCase))
            return "仓库的 Cargo.lock 与依赖不一致：启动器已自动去掉 --locked 重试，若仍失败请检查上游仓库。";
        if (Regex.IsMatch(output, @"error: could not compile|error\[E\d+\]", RegexOptions.IgnoreCase))
            return "源码编译失败：上游代码本身无法通过编译，请查看控制台日志。";
        if (Regex.IsMatch(output, "error: no matching package named|did not match any packages", RegexOptions.IgnoreCase))
            return "构建参数与仓库不匹配（找不到 victory 包）：该分支的包名不同，请在构建配方里自定义命令。";
        if (Regex.IsMatch(output, "error: failed to download|failed to fetch|network|timed out", RegexOptions.IgnoreCase))
            return "拉取 Rust 依赖失败：检查网络或代理设置后重试。";
        return string.Empty;
    }

    private static (bool Ok, List<string> Copied, string Exe) CollectArtifacts(string workDir, string outDir,
        BuildRecipe recipe, string targetDir)
    {
        string profile = ProfileName(recipe);
        string artifactRoot = Path.Combine(targetDir, profile);
        var copied = new List<string>();

        void CopyFile(string source, string destination)
        {
            LauncherPaths.EnsureDir(Path.GetDirectoryName(destination) ?? outDir);
            File.Copy(source, destination, overwrite: true);
            copied.Add(Path.GetRelativePath(outDir, destination).Replace('\\', '/'));
        }

        void CopyDirectory(string source, string destination)
        {
            LauncherPaths.EnsureDir(destination);
            foreach (string entry in Directory.EnumerateFileSystemEntries(source))
            {
                string target = Path.Combine(destination, Path.GetFileName(entry));
                if (Directory.Exists(entry))
                    CopyDirectory(entry, target);
                else
                    CopyFile(entry, target);
            }
        }

        bool CopyPath(string source, string destination)
        {
            try
            {
                if (!File.Exists(source) && !Directory.Exists(source))
                    return false;
                if (Directory.Exists(source))
                    CopyDirectory(source, destination);
                else
                    CopyFile(source, destination);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        LauncherPaths.EnsureDir(outDir);

        // 1. the executables the recipe declares
        var artifacts = recipe.Artifacts.Count > 0 ? recipe.Artifacts : ["victory.exe"];
        foreach (string relative in artifacts)
        {
            if (CopyPath(Path.Combine(artifactRoot, relative), Path.Combine(outDir, relative)))
                continue;
            // Script-style builds sometimes leave the product at the source root.
            CopyPath(Path.Combine(workDir, relative), Path.Combine(outDir, relative));
        }

        // 2. every dll next to the product (Windows deps, D3D12 Agility)
        try
        {
            if (Directory.Exists(artifactRoot))
            {
                foreach (string file in Directory.EnumerateFiles(artifactRoot))
                {
                    string name = Path.GetFileName(file);
                    if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        continue;
                    CopyFile(file, Path.Combine(outDir, name));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }

        // 3. the D3D12 folder (Agility SDK must sit next to the exe)
        CopyPath(Path.Combine(artifactRoot, "D3D12"), Path.Combine(outDir, "D3D12"));
        CopyPath(Path.Combine(workDir, "D3D12"), Path.Combine(outDir, "D3D12"));

        // 4. extra files the recipe lists (scripts, sample configs, …)
        foreach (string relative in recipe.ExtraFiles)
        {
            foreach (string candidate in new[] { Path.Combine(artifactRoot, relative), Path.Combine(workDir, relative) })
            {
                if (CopyPath(candidate, Path.Combine(outDir, relative)))
                    break;
            }
        }

        // 5. a build manifest, for troubleshooting and update checks
        var manifest = new JsonObject
        {
            ["repo"] = recipe.Repo,
            ["recipe"] = recipe.Confidence,
            ["upstream"] = recipe.Upstream,
            ["profile"] = profile,
            ["artifacts"] = new JsonArray([.. artifacts.Select(item => (JsonNode)JsonValue.Create(item)!) ]),
            ["copied"] = new JsonArray([.. copied.Select(item => (JsonNode)JsonValue.Create(item)!) ]),
            ["builtAt"] = DateTime.UtcNow.ToString("o"),
        };
        LauncherPaths.WriteAllTextAtomic(Path.Combine(outDir, "vi-build.json"),
            manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var executables = copied.Where(relative => relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        string hint = artifacts.FirstOrDefault(relative => relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                      ?? executables.FirstOrDefault()
                      ?? string.Empty;
        return (executables.Count > 0, copied, hint);
    }

    /// <summary>Compile and deploy a source-only port.</summary>
    internal static async Task<BuildOutcome> BuildPortAsync(LauncherJob job, LauncherAdapter adapter,
        CancellationToken cancellation)
    {
        if (adapter is null || adapter.Repo.Length == 0)
            return new BuildOutcome { Error = "缺少适配条目" };

        string repo = adapter.Repo;
        var settings = LauncherSettingsStore.Current;
        var buildOptions = settings.Build;
        var (recipe, exact) = RecipeFor(repo);
        if (recipe is null)
            return new BuildOutcome { Error = $"没有可用的源码构建配方：{repo}" };

        string segment = LauncherPaths.RepoSegment(repo);
        string portDir = Path.Combine(settings.EffectivePortsDir, segment);
        string workRoot = Path.Combine(LauncherPaths.DataDir, "build");
        string workDir = Path.Combine(workRoot, segment);
        string targetDir = buildOptions.TargetDir.Length > 0 ? buildOptions.TargetDir : DefaultTargetDir();

        job.Log($"源码构建：{repo}（配方 {(exact ? "仓库专属" : "通用回退")}，置信度 {recipe.Confidence}）");
        if (!exact)
            job.Log("提示：该仓库未收录专属配方，将按上游 VIctory 默认命令构建。", "warn");
        job.SetProgress(1, "准备工具链");

        // 1. toolchain
        var toolchain = await DetectToolchainAsync(cancellation).ConfigureAwait(false);
        if (!toolchain.RustOk)
            return new BuildOutcome { Error = toolchain.RustError };
        if (!toolchain.MsvcOk)
            return new BuildOutcome { Error = toolchain.MsvcError };
        if (!toolchain.SdkOk)
            return new BuildOutcome { Error = toolchain.SdkError };

        job.Log($"Rust：{toolchain.RustVersion}{(toolchain.RustToolchain.Length > 0 ? $"（{toolchain.RustToolchain}）" : string.Empty)}");
        job.Log($"MSVC：{toolchain.MsvcYear} {toolchain.MsvcEdition}（{(toolchain.MsvcVersion.Length > 0 ? toolchain.MsvcVersion : "未知版本")}）");
        job.Log($"Windows SDK：{toolchain.SdkVersion}");
        job.Log($"构建输出目录：{targetDir}");
        LauncherPaths.EnsureDir(targetDir);
        LauncherPaths.EnsureDir(workRoot);

        // 2. source
        job.SetProgress(5, "拉取源码");
        var source = await FetchSourceAsync(job, repo, workDir, buildOptions.SourceMode, null, cancellation)
            .ConfigureAwait(false);
        if (!source.Ok)
            return new BuildOutcome { Error = source.Error.Length > 0 ? source.Error : "拉取源码失败" };
        job.Log(source.Method == "git"
            ? $"源码就绪：git {source.Branch}@{source.Commit[..Math.Min(7, source.Commit.Length)]}"
            : $"源码就绪：zip {source.Branch}");

        // 3. fork detection
        job.SetProgress(22, "识别项目特征");
        var fork = DetectVictoryFork(workDir, repo);
        job.Log($"VIctory 分支识别：{(fork.IsFork ? "是" : "不确定")}（{fork.Confidence}，score {fork.Score}）");
        if (fork.Evidence.Count > 0)
            job.Log($"特征：{string.Join("；", fork.Evidence)}");
        if (!fork.IsFork && recipe.Confidence == "guess")
            return new BuildOutcome { Error = "无法确认该仓库是 VIctory 分支，且没有专属构建配方；已中止以避免编译出不可用的产物。" };

        // 4. build environment
        job.SetProgress(26, "准备编译环境");
        var (vcOk, vcEnv, vcError) = await VcvarsEnvAsync(toolchain.Vcvars, cancellation).ConfigureAwait(false);
        if (!vcOk)
            return new BuildOutcome { Error = $"准备 MSVC 环境失败：{vcError}" };

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            if (variable.Key is string key && variable.Value is string value)
                env[key] = value;
        }
        foreach (var (key, value) in vcEnv)
            env[key] = value;
        foreach (var (key, value) in ProxyEnv())
            env[key] = value;
        env["CARGO_TARGET_DIR"] = targetDir;
        env["CARGO_TERM_COLOR"] = "never";
        env["RUST_BACKTRACE"] = "1";
        if (buildOptions.Rustflags.Length > 0)
            env["RUSTFLAGS"] = buildOptions.Rustflags;
        foreach (var (key, value) in recipe.ExtraEnv)
            env[key] = value.Replace("{gameDir}", string.Empty).Replace("{gameExe}", string.Empty);
        if (buildOptions.Jobs > 0)
            env["CARGO_BUILD_JOBS"] = buildOptions.Jobs.ToString(CultureInfo.InvariantCulture);

        // 5. pre-commands
        for (int index = 0; index < recipe.PreCommands.Count; index += 1)
        {
            var command = recipe.PreCommands[index];
            job.SetProgress(28 + index * 2, "执行前置步骤", command.Count > 0 ? command[0] : string.Empty);
            var result = await SpawnBuildAsync(job, workDir, command, env, cancellation).ConfigureAwait(false);
            if (result.Ok)
                continue;
            string hint = DescribeBuildFailure(result.Output);
            return new BuildOutcome
            {
                Error = $"前置步骤失败（{string.Join(' ', command)}）{(hint.Length > 0 ? $"：{hint}" : string.Empty)}",
            };
        }

        // 6. cargo build
        job.SetProgress(32, "编译中");
        var buildCommand = new List<string>(recipe.Command);
        if (buildOptions.Jobs > 0 && buildCommand.Count > 0 && buildCommand[0] == "cargo")
        {
            buildCommand.Add("-j");
            buildCommand.Add(buildOptions.Jobs.ToString(CultureInfo.InvariantCulture));
        }

        int compiled = 0;
        void OnLine(string line)
        {
            if (Regex.IsMatch(line, @"^\s*(Compiling|Building|Checking)\s"))
            {
                compiled += 1;
                double percent = Math.Min(78, 32 + Math.Min(46, compiled * 0.9));
                job.SetProgress(percent, "编译中", line.TrimStart()[..Math.Min(80, line.TrimStart().Length)]);
            }
            else if (Regex.IsMatch(line, @"^\s*Finished\s"))
            {
                job.SetProgress(80, "编译完成", string.Empty);
            }
        }

        var build = await SpawnBuildAsync(job, workDir, buildCommand, env, cancellation, OnLine).ConfigureAwait(false);

        // 6.1 retries: --locked mismatch, -p package mismatch
        if (!build.Ok && Regex.IsMatch(build.Output, @"--locked|Cargo\.lock needs to be updated", RegexOptions.IgnoreCase) &&
            buildCommand.Contains("--locked"))
        {
            job.Log("Cargo.lock 与依赖不一致，去掉 --locked 重试。", "warn");
            buildCommand = StripFlag(buildCommand, "--locked");
            build = await SpawnBuildAsync(job, workDir, buildCommand, env, cancellation, OnLine).ConfigureAwait(false);
        }
        if (!build.Ok && Regex.IsMatch(build.Output, "did not match any packages|no matching package named", RegexOptions.IgnoreCase) &&
            buildCommand.Contains("-p"))
        {
            int index = buildCommand.IndexOf("-p");
            job.Log("找不到 -p victory 包，去掉包名参数重试。", "warn");
            buildCommand = [.. buildCommand.Take(index), .. buildCommand.Skip(index + 2)];
            build = await SpawnBuildAsync(job, workDir, buildCommand, env, cancellation, OnLine).ConfigureAwait(false);
        }
        if (!build.Ok)
        {
            string hint = DescribeBuildFailure(build.Output);
            return new BuildOutcome
            {
                Error = $"编译失败（exit {build.Code}）{(hint.Length > 0 ? $"：{hint}" : "，请查看控制台日志")}",
            };
        }

        // 7. collect artifacts
        job.SetProgress(82, "收集运行文件");
        string staging = portDir + ".staging";
        if (Directory.Exists(staging))
            LauncherPaths.DeleteTree(staging);
        LauncherPaths.EnsureDir(staging);

        var collected = CollectArtifacts(workDir, staging, recipe, targetDir);
        if (!collected.Ok)
        {
            LauncherPaths.DeleteTree(staging);
            return new BuildOutcome { Error = "编译成功但没有找到可执行文件，请检查构建配方里的 artifacts 配置。" };
        }
        job.Log($"已收集运行文件：{string.Join('、', collected.Copied)}");

        // 8. swap into the port directory
        job.SetProgress(88, "写入端口目录");
        if (Directory.Exists(portDir))
            LauncherPaths.DeleteTree(portDir);
        try
        {
            Directory.Move(staging, portDir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherPaths.CopyTree(staging, portDir);
            LauncherPaths.DeleteTree(staging);
        }

        // 9. clean the source (only the runtime files are kept by default)
        if (!buildOptions.KeepSource)
        {
            job.SetProgress(92, "清理源码");
            LauncherPaths.DeleteTree(workDir);
            job.Log("已清理源码目录，仅保留运行文件。");
        }
        else
        {
            job.Log($"已保留源码目录：{workDir}");
        }

        // 10. record the version
        job.SetProgress(95, "记录版本");
        var preload = PreloadFromRecipe(recipe);
        if (preload is null)
        {
            job.Log("预编译：该产物没有可识别的着色器预热命令，跳过。");
        }

        string commit = source.Commit;
        string shortCommit = commit.Length > 7 ? commit[..7] : commit;
        string version = shortCommit.Length > 0
            ? $"{source.Branch}@{shortCommit}"
            : $"{source.Branch}@{LauncherPaths.Slugify(DateTime.UtcNow.ToString("o"))}";

        var entry = new InstalledPort
        {
            Repo = repo,
            PortDir = portDir,
            Exe = collected.Exe.Replace('\\', '/'),
            Version = version,
            DeployedAt = DateTime.UtcNow.ToString("o"),
            SizeBytes = LauncherPaths.DirSize(portDir),
            AdapterId = adapter.Id.Length > 0 ? adapter.Id : segment,
            Source = "build",
            Launch = LaunchFromRecipe(recipe),
            Preload = preload,
        };

        settings.MarkInstalled(entry);
        settings.SeenVersions[repo] = version;
        LauncherSettingsStore.Save(settings);

        job.SetProgress(100, "完成");
        job.Log($"构建完成：{version}，端口目录 {portDir}");
        return new BuildOutcome { Ok = true, Port = entry, Version = version };
    }

    /// <summary>Check whether a compiled port's upstream has a newer commit.</summary>
    internal static async Task<BuildUpdateReport> CheckBuildUpdateAsync(string repo, InstalledPort? entry,
        CancellationToken cancellation)
    {
        string current = entry?.Version ?? string.Empty;
        string branch = entry?.BuildBranch.Length > 0 ? entry.BuildBranch : "main";
        var head = await RemoteHeadAsync(repo, branch, cancellation).ConfigureAwait(false);
        if (!head.Ok)
            return new BuildUpdateReport { Current = current, Latest = current, Reason = head.Error.Length > 0 ? head.Error : "无法检查更新" };

        string shortSha = head.Sha.Length > 7 ? head.Sha[..7] : head.Sha;
        string latest = shortSha.Length > 0 ? $"{branch}@{shortSha}" : current;

        bool same = entry?.BuildCommit.Length > 0 && head.Sha.Length > 0 &&
                    string.Equals(entry.BuildCommit, head.Sha, StringComparison.OrdinalIgnoreCase);
        if (same)
            return new BuildUpdateReport { Current = current, Latest = latest, Reason = "已是最新", Commit = head.Sha, Date = head.Date };
        if (entry is null || entry.BuildCommit.Length == 0)
            return new BuildUpdateReport { Current = current, Latest = latest, Reason = "首次记录版本", Commit = head.Sha, Date = head.Date };

        return new BuildUpdateReport
        {
            HasUpdate = true,
            Current = current,
            Latest = latest,
            Reason = "上游有新提交",
            Commit = head.Sha,
            Date = head.Date,
        };
    }
}
