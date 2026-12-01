using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class SilentPlan
{
    internal bool Ok { get; init; }
    internal string Strategy { get; init; } = string.Empty;
    internal string Exe { get; init; } = string.Empty;
    internal List<string> Args { get; init; } = [];
    internal string Note { get; init; } = string.Empty;
    internal string Reason { get; init; } = string.Empty;
}

internal sealed class HelpProbe
{
    internal bool Ok { get; init; }
    internal int? Code { get; init; }
    internal string Text { get; init; } = string.Empty;
    internal string Error { get; init; } = string.Empty;
    internal bool Skipped { get; init; }
}

internal sealed class EntryCandidate
{
    internal string Relative { get; init; } = string.Empty;
    internal string Absolute { get; init; } = string.Empty;
    internal string Extension { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal int Score { get; init; }
}

/// <summary>
/// Silent-launch detection.
///
/// Every port is packaged differently: some ship a pure CLI, some a GUI shell
/// with the real engine next to it, some are GUI only. This works out whether
/// there is a way to skip the window. It never launches a game — the only
/// processes it starts are short <c>--help</c> probes, and a windowed program is
/// read from its image instead of being run.
/// </summary>
internal static class LauncherHeadless
{
    private const int ProbeTimeoutMs = 6000;
    private const int MaxProbes = 5;
    private const int MaxHelpChars = 8000;
    private const int MaxImageBytes = 8 * 1024 * 1024;

    private static readonly Regex CandidateSkip = new(
        "unins|setup|install|crash|report|vc_?redist|dxsetup|updater?|elevate|notification",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> DirectorySkip = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "target", "obj", "bin64", "debug", "pdb",
    };

    private static readonly (Regex Test, string Relative, string[] Args, string Note)[] Known =
    [
        (new Regex("scarlettport", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "runtime/ScarlettPort-Runtime.exe", ["run", "{gameExe}", "--execute"],
            "ScarlettPort.exe 只是窗口，runtime/ScarlettPort-Runtime.exe 才能无界面运行"),
        (new Regex("leonida", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "leonida/leonida.exe", ["run", "{gameExe}", "--execute"],
            "leonida.exe run <exe> --execute"),
        (new Regex("xsemu", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "XSEmu.exe", ["run", "{gameExe}", "--execute"],
            "XSEmu 自带命令行运行器"),
        (new Regex("percyscarlett", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "PercyScarlett-runtime/victory.exe", ["play", "{gameExe}"],
            "PercyScarlett 的运行时是 victory 同源 CLI"),
        (new Regex("victory|cool[_-]?fox|victory-nvidia", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "victory.exe", ["play", "{gameExe}"],
            "victory play <exe>"),
    ];

    /// <summary>Run <c>&lt;exe&gt; --help</c> and collect both streams. Never throws.</summary>
    internal static async Task<HelpProbe> ProbeHelpAsync(string exe, CancellationToken cancellation = default,
        TimeSpan? timeout = null, IEnumerable<string>? args = null)
    {
        // A windowed program does not write to a pipe: probing it opens its
        // window and blocks until the timeout, which is never worth it.
        if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && LauncherExe.IsGuiExecutable(exe))
            return new HelpProbe { Ok = false, Error = "gui", Skipped = true };

        var arguments = args?.ToList() ?? ["--help"];
        var result = await LauncherProcess.RunAsync(exe, arguments, timeout ?? TimeSpan.FromMilliseconds(ProbeTimeoutMs),
            Path.GetDirectoryName(exe), cancellation).ConfigureAwait(false);

        string text = result.Combined;
        if (text.Length > MaxHelpChars)
            text = text[..MaxHelpChars];
        return new HelpProbe
        {
            Ok = result.ExitCode == 0,
            Code = result.ExitCode,
            Text = text,
            Error = result.ExitCode < 0 ? result.Error : string.Empty,
        };
    }

    /// <summary>
    /// Recover a usage page from a windowed program without running it.
    /// Rust and Go builds embed their help text as plain literals, so the image
    /// can be searched — that is how a GUI-only port still contributes a grammar.
    /// </summary>
    internal static string ImageHelp(string file, int bytes = MaxImageBytes)
    {
        string text;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return string.Empty;
            int size = (int)Math.Min(info.Length, bytes);
            if (size <= 0)
                return string.Empty;
            byte[] buffer = new byte[size];
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = stream.Read(buffer, 0, size);
            text = Encoding.Latin1.GetString(buffer, 0, read);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }

        var match = Regex.Match(text, @"Usage:\s*\S");
        if (!match.Success)
            return string.Empty;

        int at = match.Index;
        int end = at;
        while (end < text.Length && end - at < MaxHelpChars)
        {
            char code = text[end];
            if (code == '\0' || (code < 9) || (code > 13 && code < 32))
                break;
            end += 1;
        }
        return text[at..end].Replace("\0", string.Empty);
    }

    private static int ScoreCandidate(string relative, string name)
    {
        int score = 0;
        if (Regex.IsMatch(name, "runtime|core|headless|cli|boot|loader|console|server|agent", RegexOptions.IgnoreCase))
            score += 30;
        if (Regex.IsMatch(name, "launcher|studio|gui|panel|setup|helper", RegexOptions.IgnoreCase))
            score -= 25;
        if (Regex.IsMatch(relative.Replace('\\', '/'), @"^(runtime|bin|core)/", RegexOptions.IgnoreCase))
            score += 10;
        if (name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            score += 5;
        if (!relative.Contains('/') && !relative.Contains('\\'))
            score += 5;
        return score;
    }

    /// <summary>Every plausible entry point under <paramref name="portDir"/>, best first.</summary>
    internal static List<EntryCandidate> FindCandidates(string portDir, int maxDepth = 3)
    {
        var output = new List<EntryCandidate>();

        void Walk(string dir, int depth)
        {
            if (depth > maxDepth)
                return;
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir).ToList();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return;
            }

            foreach (string absolute in entries)
            {
                string name = Path.GetFileName(absolute);
                if (Directory.Exists(absolute))
                {
                    if (DirectorySkip.Contains(name))
                        continue;
                    var info = new DirectoryInfo(absolute);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    Walk(absolute, depth + 1);
                    continue;
                }

                string extension = Path.GetExtension(name).ToLowerInvariant();
                if (extension is not (".exe" or ".cmd" or ".bat"))
                    continue;
                if (CandidateSkip.IsMatch(name))
                    continue;

                string relative = Path.GetRelativePath(portDir, absolute).Replace('\\', '/');
                output.Add(new EntryCandidate
                {
                    Relative = relative,
                    Absolute = absolute,
                    Extension = extension,
                    Name = name,
                    Score = ScoreCandidate(relative, name),
                });
            }
        }

        Walk(portDir, 0);
        return output.OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Relative.Length)
            .ToList();
    }

    /// <summary>Read a run's flags out of its help text.</summary>
    internal static (List<string> Args, string Why)? PlanFromHelp(string? text)
    {
        string lower = text ?? string.Empty;
        if (lower.Length == 0)
            return null;

        bool hasExecute = lower.Contains("--execute", StringComparison.Ordinal);
        bool hasRun = Regex.IsMatch(lower, @"(^|\s)run(\s|$)", RegexOptions.Multiline);
        if (hasRun && (hasExecute || lower.Contains("--console", StringComparison.Ordinal)))
            return (["run", "{gameExe}", "--execute"], "help 里有 run + --execute");

        if (Regex.IsMatch(lower, @"--game[-_]dir"))
            return (["--game-dir", "{gameDir}"], "help 里有 --game-dir");

        if (Regex.IsMatch(lower, @"(^|\s)play(\s|$)", RegexOptions.Multiline) && Regex.IsMatch(lower, "<EXE>|EXE>"))
            return (["play", "{gameExe}"], "help 里有 play <EXE>");

        foreach (string flag in new[] { "--silent", "--headless", "--no-gui", "--nogui", "--quiet", "--batch" })
        {
            if (lower.Contains(flag, StringComparison.Ordinal))
                return ([flag], $"help 里有 {flag}");
        }
        return null;
    }

    private static string Existing(string portDir, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return string.Empty;
        try
        {
            string absolute = Path.GetFullPath(Path.Combine(portDir,
                relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
            if (!LauncherPaths.IsInside(portDir, absolute))
                return string.Empty;
            return File.Exists(absolute) ? absolute : string.Empty;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    /// <summary>Work out how to start this port without its window.</summary>
    internal static async Task<SilentPlan> DetectAsync(string portDir, string exe, LauncherAdapter adapter,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
            return new SilentPlan { Reason = "端口目录不存在" };

        string baseName = Path.GetFileName(portDir);

        foreach (var (test, relative, args, note) in Known)
        {
            if (!test.IsMatch(baseName))
                continue;
            if (Existing(portDir, relative).Length == 0)
                continue;
            return new SilentPlan
            {
                Ok = true,
                Strategy = "known",
                Exe = relative,
                Args = [.. args],
                Note = note,
            };
        }

        int probes = 0;

        async Task<(string Absolute, List<string> Args, string Why)?> TryOneAsync(string relative)
        {
            if (probes >= MaxProbes)
                return null;
            string absolute = Existing(portDir, relative);
            if (absolute.Length == 0 || !absolute.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return null;

            probes += 1;
            var probe = await ProbeHelpAsync(absolute, cancellation).ConfigureAwait(false);
            // A windowed program never answers; read its usage page out of the image.
            string text = probe.Text.Length > 0 ? probe.Text : probe.Skipped ? ImageHelp(absolute) : string.Empty;
            if (text.Length == 0)
                return null;

            var plan = PlanFromHelp(text);
            return plan is null ? null : (absolute, plan.Value.Args, plan.Value.Why);
        }

        // The program the launcher already points at may itself be the CLI.
        if (exe.Length > 0)
        {
            var hit = await TryOneAsync(exe.Replace('\\', '/')).ConfigureAwait(false);
            if (hit is not null)
            {
                return new SilentPlan
                {
                    Ok = true,
                    Strategy = "self",
                    Exe = exe.Replace('\\', '/'),
                    Args = hit.Value.Args,
                    Note = $"端口主程序本身就是命令行工具（{hit.Value.Why}）",
                };
            }
        }

        foreach (var candidate in FindCandidates(portDir).Take(6))
        {
            if (candidate.Extension == ".exe")
            {
                var hit = await TryOneAsync(candidate.Relative).ConfigureAwait(false);
                if (hit is not null)
                {
                    return new SilentPlan
                    {
                        Ok = true,
                        Strategy = "probed",
                        Exe = candidate.Relative,
                        Args = hit.Value.Args,
                        Note = $"探测到可静默运行的入口（{hit.Value.Why}）",
                    };
                }
            }
            else if (probes < MaxProbes)
            {
                // A .cmd/.bat wrapper is worth a try without probing it.
                return new SilentPlan
                {
                    Ok = true,
                    Strategy = "script",
                    Exe = candidate.Relative,
                    Args = [],
                    Note = "使用自带的命令行脚本启动",
                };
            }
        }

        return new SilentPlan { Reason = "未找到可静默启动的入口（可能只有图形界面）" };
    }

    /// <summary>One-line Chinese summary for logs and the settings UI.</summary>
    internal static string FormatPlan(SilentPlan? plan)
    {
        if (plan is null || !plan.Ok)
            return $"没有可静默运行的入口：{(plan is null ? "未知原因" : plan.Reason)}";
        string args = string.Join(' ', plan.Args);
        return $"静默启动：{plan.Exe}{(args.Length > 0 ? $" {args}" : string.Empty)}（{plan.Strategy}）";
    }

    /// <summary>Kill a probe and everything it started.</summary>
    internal static void KillTree(Process? process) => LauncherJob.KillTree(process);
}
