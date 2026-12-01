using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class PrecompilePlan
{
    internal string Exe { get; init; } = string.Empty;
    internal List<string> Args { get; init; } = [];
    internal Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    internal string Workdir { get; init; } = string.Empty;
    internal string CacheDir { get; init; } = string.Empty;
    internal string Notes { get; init; } = string.Empty;
}

/// <summary>
/// Precompile engine (shader / pipeline warm-up) with a cache folder the launch
/// step reuses. Ports without a precompile step report that instead of failing.
/// </summary>
internal static class LauncherPrecompile
{
    private static readonly Regex Placeholder = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex SinglePlaceholder = new(@"^\{[a-zA-Z0-9_]+\}$", RegexOptions.Compiled);
    private static readonly Regex FlagPrefix = new(@"^--?[a-zA-Z]", RegexOptions.Compiled);
    private static readonly HashSet<string> SingleValueFlags = new(StringComparer.Ordinal)
    {
        "--jobs", "--threads", "--console", "--mode",
    };

    /// <summary>Where the shared (or per-port) cache lives for these settings.</summary>
    internal static string ResolveCacheDir(LauncherSettings settings)
    {
        string baseDir = settings.Precompile.CacheDir.Length > 0
            ? settings.Precompile.CacheDir
            : LauncherPaths.CacheDir;
        return settings.Precompile.CacheMode == "perPort" ? Path.Combine(baseDir, "per-port") : baseDir;
    }

    internal static string PortCacheDir(LauncherSettings settings, string repo)
    {
        string baseDir = ResolveCacheDir(settings);
        if (settings.Precompile.CacheMode != "perPort")
            return baseDir;
        return Path.Combine(baseDir, LauncherPaths.Slugify(repo.Replace('/', '-').Replace('\\', '-')));
    }

    internal static (bool Supported, string Reason) Support(LauncherAdapter adapter)
    {
        var preload = adapter.Preload;
        if (preload is null)
            return (false, "该仓库没有提供预编译/着色器预热命令");
        if (preload.Exe.Length == 0)
            return (false, "该仓库没有预编译程序");
        return (true, string.Empty);
    }

    /// <summary>Build the precompile argv + environment without running it.</summary>
    internal static PrecompilePlan BuildPlan(LauncherAdapter adapter, LauncherSettings settings, InstalledPort? installed,
        string gameExe, string cacheDir)
    {
        var (supported, reason) = Support(adapter);
        if (!supported)
            throw new InvalidOperationException(reason);

        var preload = adapter.Preload!;
        string portDir = installed?.PortDir ?? string.Empty;
        string exe = Path.IsPathFullyQualified(preload.Exe) ? preload.Exe : Path.Combine(portDir, preload.Exe);
        string target = cacheDir.Length > 0 ? cacheDir : PortCacheDir(settings, adapter.Repo);

        int jobCount = settings.Precompile.Jobs;
        var context = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gameDir"] = settings.GameDir,
            ["gameExe"] = gameExe,
            ["portDir"] = portDir,
            ["cacheDir"] = target,
            ["dataDir"] = LauncherPaths.DataDir,
            ["repo"] = adapter.Repo,
            // 0 means "let the port decide": --jobs 0 is rejected outright, so an
            // unset count must expand to nothing and take its flag with it.
            ["jobs"] = jobCount > 0 ? jobCount.ToString(CultureInfo.InvariantCulture) : string.Empty,
            ["mode"] = settings.Precompile.Mode,
        };

        string Expand(string value) =>
            Placeholder.Replace(value, match => context.TryGetValue(match.Groups[1].Value, out var found) ? found : string.Empty);

        var args = new List<string>();
        foreach (var item in preload.ArgsTemplate)
        {
            string template = item.Literal ?? string.Empty;
            if (template.Length == 0)
                continue;
            string filled = Expand(template);
            if (filled.Length > 0)
            {
                args.Add(filled);
                continue;
            }
            // A placeholder that resolved to nothing must not leave its flag behind:
            // "--jobs" with no value makes clap exit with code 2.
            if (SinglePlaceholder.IsMatch(template) && args.Count > 0 && FlagPrefix.IsMatch(args[^1]))
                args.RemoveAt(args.Count - 1);
        }

        if (context["jobs"].Length > 0 && preload.SupportsJobs && !args.Contains("--jobs"))
            args.AddRange(["--jobs", context["jobs"]]);

        if (preload.SupportsMode)
        {
            if (context["mode"] == "used" && !args.Contains("--used"))
                args.Add("--used");
            else if (context["mode"] == "all" && !args.Contains("--all"))
                args.Add("--all");
        }

        foreach (string extra in settings.Precompile.ExtraArgs)
        {
            string filled = Expand(extra);
            if (filled.Length > 0)
                args.Add(filled);
        }

        // Extra args are appended blindly, so typing "--jobs 8" there would
        // resurrect the duplicate this function exists to avoid.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var deduped = new List<string>(args.Count);
        for (int index = 0; index < args.Count; index += 1)
        {
            string arg = args[index];
            if (SingleValueFlags.Contains(arg))
            {
                if (!seen.Add(arg))
                {
                    if (index + 1 < args.Count && !args[index + 1].StartsWith('-'))
                        index += 1;
                    continue;
                }
            }
            deduped.Add(arg);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in preload.Env)
            env[key] = Expand(value);
        var cacheKeys = preload.CacheEnvKeys.Count > 0 ? preload.CacheEnvKeys : ["VICTORY_CACHE_DIR"];
        foreach (string key in cacheKeys)
            env[key] = target;

        return new PrecompilePlan
        {
            Exe = exe,
            Args = deduped,
            Env = env,
            Workdir = portDir,
            CacheDir = target,
            Notes = preload.Notes,
        };
    }

    /// <summary>
    /// Translate one line of a port's output into a percentage.
    /// Each family reports differently and only some lines carry a total, so
    /// unrecognised lines return null and the caller keeps the bar alive with a
    /// slow time ramp instead of inventing precision.
    /// </summary>
    internal static (double Percent, string Note)? ParseProgress(string text)
    {
        var bytesPercent = Regex.Match(text, @"\(\s*\d+(?:\.\d+)?\s*%\s*,\s*(\d+(?:\.\d+)?)\s*%\s*of\s+bytes\s*\)",
            RegexOptions.IgnoreCase);
        var fileOf = Regex.Match(text, @"file\s+(\d+)\s+of\s+(\d+)", RegexOptions.IgnoreCase);
        if (fileOf.Success && int.TryParse(fileOf.Groups[2].Value, out int totalFiles) && totalFiles > 0)
        {
            int done = int.TryParse(fileOf.Groups[1].Value, out int parsedDone) ? parsedDone : 0;
            if (bytesPercent.Success &&
                double.TryParse(bytesPercent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double byBytes))
                return (byBytes, $"文件 {done}/{totalFiles}（按字节 {Math.Round(byBytes)}%）");
            double percent = done * 100.0 / totalFiles;
            return (percent, $"文件 {done}/{totalFiles}（{Math.Round(percent)}%）");
        }

        var translated = Regex.Match(text, @"(\d+)\s+translated", RegexOptions.IgnoreCase);
        var containers = Regex.Match(text, @"(\d+)\s+of\s+(\d+)\s+containers", RegexOptions.IgnoreCase);
        if (translated.Success || containers.Success)
        {
            int count = translated.Success && int.TryParse(translated.Groups[1].Value, out int parsed) ? parsed : 0;
            if (count > 0)
                return (Ramp(count, 9000) * 100, $"已翻译 {count} 个容器");
            if (containers.Success && int.TryParse(containers.Groups[2].Value, out int totalContainers) && totalContainers > 0)
            {
                int doneContainers = int.TryParse(containers.Groups[1].Value, out int parsedContainers) ? parsedContainers : 0;
                return (Math.Min(5, doneContainers * 5.0 / totalContainers), $"容器 {doneContainers}/{totalContainers}");
            }
        }

        var cached = Regex.Match(text, @"(\d+)\s+shaders in the cache", RegexOptions.IgnoreCase);
        if (cached.Success && int.TryParse(cached.Groups[1].Value, out int cachedCount))
            return (Ramp(cachedCount, 9000) * 100, $"{cachedCount} 个着色器已入缓存");

        var warmUp = Regex.Match(text, @"(\d+)\s+shaders so far", RegexOptions.IgnoreCase);
        if (warmUp.Success && int.TryParse(warmUp.Groups[1].Value, out int warmCount))
            return (Ramp(warmCount, 18000) * 100, $"{warmCount} 个着色器");

        var step = Regex.Match(text, @"prepare step\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase);
        if (step.Success && int.TryParse(step.Groups[2].Value, out int stepTotal) && stepTotal > 0)
        {
            int index = int.TryParse(step.Groups[1].Value, out int parsedStep) ? parsedStep - 1 : 0;
            return (index * 100.0 / stepTotal, $"阶段 {index + 1}/{stepTotal}");
        }

        var exact = Regex.Match(text, @"(\d+)\s*/\s*(\d+)");
        if (exact.Success && int.TryParse(exact.Groups[2].Value, out int exactTotal) && exactTotal > 0)
        {
            int done = int.TryParse(exact.Groups[1].Value, out int parsedExact) ? parsedExact : 0;
            return (done * 100.0 / exactTotal, $"{done}/{exactTotal}");
        }

        return null;
    }

    /// <summary>Asymptotic curve: keeps the bar moving without ever claiming completion.</summary>
    private static double Ramp(int count, double scale) => 1 - Math.Exp(-count / scale);

    /// <summary>Run the precompile step for one deployed port.</summary>
    internal static async Task<(bool Ok, string Error, string CacheDir)> RunAsync(LauncherJob job, LauncherAdapter adapter,
        LauncherSettings settings, InstalledPort installed, string gameExe, CancellationToken cancellation)
    {
        PrecompilePlan plan;
        try
        {
            plan = BuildPlan(adapter, settings, installed, gameExe, PortCacheDir(settings, adapter.Repo));
        }
        catch (InvalidOperationException error)
        {
            return (false, error.Message, string.Empty);
        }

        if (!File.Exists(plan.Exe))
            return (false, $"预编译程序不存在：{plan.Exe}", plan.CacheDir);

        LauncherPaths.EnsureDir(plan.CacheDir);
        job.Log($"预编译：{plan.Exe}");
        job.Log($"参数：{LauncherLaunch.DescribeArgv(plan.Args)}");
        job.Log($"缓存目录：{plan.CacheDir}");
        if (plan.Notes.Length > 0)
            job.Log(plan.Notes);
        job.SetProgress(2, "预编译着色器与管线", Path.GetFileName(plan.Exe));

        var startInfo = LauncherProcess.StartInfo(plan.Exe, plan.Args, plan.Workdir, plan.Env);
        using var process = new System.Diagnostics.Process { StartInfo = startInfo, EnableRaisingEvents = true };
        job.Attach(process);

        double lastPercent = 0;
        int lines = 0;
        var errorLines = new List<string>();
        var startedAt = DateTime.UtcNow;

        void OnLine(string? raw)
        {
            if (raw is null)
                return;
            string text = raw.TrimEnd();
            if (text.Length == 0)
                return;
            job.Log(text, "debug");
            lines += 1;

            // clap writes its complaints as "error: ..." lines; surfacing them
            // beats a bare exit code the user cannot act on.
            if (Regex.IsMatch(text, "^(error|warning):", RegexOptions.IgnoreCase))
            {
                errorLines.Add(text.Trim());
                if (errorLines.Count > 6)
                    errorLines.RemoveAt(0);
            }

            var parsed = ParseProgress(text);
            if (parsed is { } progress)
            {
                // Ports reprint older counters; the bar must never move backwards.
                lastPercent = Math.Max(lastPercent, progress.Percent);
                job.SetProgress(Math.Min(92, 4 + lastPercent / 100 * 88), "预编译着色器与管线", progress.Note);
                return;
            }

            double elapsed = (DateTime.UtcNow - startedAt).TotalSeconds;
            lastPercent = Math.Max(lastPercent, Ramp2(elapsed) * 100);
            job.SetProgress(Math.Min(92, Math.Max(4 + lines * 0.4, 4 + lastPercent / 100 * 88)),
                "预编译着色器与管线", text.Length > 120 ? text[..120] : text);
        }

        process.OutputDataReceived += (_, args) => OnLine(args.Data);
        process.ErrorDataReceived += (_, args) => OnLine(args.Data);

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LauncherJob.KillTree(process);
            return (false, "已取消", plan.CacheDir);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, $"无法启动预编译程序：{error.Message}", plan.CacheDir);
        }
        finally
        {
            job.Detach(process);
        }

        if (process.ExitCode != 0)
        {
            string detail = errorLines.Count > 0 ? $"：{errorLines[^1]}" : string.Empty;
            return (false, $"预编译进程退出（代码 {process.ExitCode}）{detail}", plan.CacheDir);
        }

        job.SetProgress(100, "预编译完成", plan.CacheDir);
        job.Log("预编译完成，缓存已就绪");
        return (true, string.Empty, plan.CacheDir);
    }

    private static double Ramp2(double elapsedSeconds) => 1 - Math.Exp(-elapsedSeconds / 180);

    /// <summary>Remove a port's shader cache (used when the port version changes).</summary>
    internal static void ClearCache(LauncherSettings settings, string repo)
    {
        string dir = PortCacheDir(settings, repo);
        if (!Path.IsPathFullyQualified(dir))
            return;

        // Only ever delete inside the data dir or inside a cache dir the user chose.
        bool insideData = LauncherPaths.IsInside(LauncherPaths.DataDir, dir);
        bool insideCustom = settings.Precompile.CacheDir.Length > 0 &&
                            Path.IsPathFullyQualified(settings.Precompile.CacheDir) &&
                            LauncherPaths.IsInside(settings.Precompile.CacheDir, dir);
        if (!insideData && !insideCustom)
            return;
        if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(LauncherPaths.DataDir), StringComparison.OrdinalIgnoreCase))
            return;

        LauncherPaths.DeleteTree(dir);
    }
}
