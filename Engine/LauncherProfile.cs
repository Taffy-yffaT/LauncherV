using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>One positional placeholder from a help page.</summary>
internal sealed class HelpPositional
{
    internal string Name { get; init; } = string.Empty;
    internal bool Required { get; init; } = true;
    internal bool Variadic { get; init; }
}

/// <summary>One <c>--flag</c> from a help page.</summary>
internal sealed class HelpOption
{
    internal string Flag { get; init; } = string.Empty;
    internal string Value { get; init; } = string.Empty;
    internal string About { get; init; } = string.Empty;
    internal List<string> Values { get; init; } = [];
    internal string Default { get; init; } = string.Empty;
}

internal sealed class HelpCommand
{
    internal string Name { get; init; } = string.Empty;
    internal string About { get; init; } = string.Empty;
    internal List<HelpPositional> Positionals { get; init; } = [];
    internal List<HelpOption> Options { get; init; } = [];
    internal bool Ok { get; init; }
}

internal sealed class HelpGrammar
{
    internal string Program { get; init; } = string.Empty;
    internal string? Subcommand { get; init; }
    internal List<HelpPositional> Positionals { get; init; } = [];
    internal List<HelpOption> Options { get; init; } = [];
    internal List<HelpCommand> Commands { get; init; } = [];
    internal bool Ok { get; init; }
}

internal sealed class LaunchShape
{
    internal List<string> Args { get; init; } = [];
    internal string Command { get; init; } = string.Empty;
    internal int Score { get; init; }
    internal int Unfillable { get; init; }
}

internal sealed class PreloadShape
{
    internal List<string> ArgsTemplate { get; init; } = [];
    internal string Mode { get; init; } = string.Empty;
    internal string Note { get; init; } = string.Empty;
}

internal sealed class WrapperScript
{
    internal string Relative { get; init; } = string.Empty;
    internal string Absolute { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal List<string> Args { get; init; } = [];
    internal int Score { get; init; }
}

/// <summary>The launch contract the detector worked out for one port.</summary>
internal sealed class LaunchProfile
{
    internal const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    public string Repo { get; set; } = string.Empty;
    public string PortDir { get; set; } = string.Empty;
    public string ProbedAt { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public List<string> Evidence { get; set; } = [];
    public string Entry { get; set; } = string.Empty;
    public string ProbeTarget { get; set; } = string.Empty;
    public string ScriptEntry { get; set; } = string.Empty;
    public bool Guarded { get; set; }
    public bool Manual { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Prefix { get; set; } = string.Empty;
    public List<string> Commands { get; set; } = [];
    public List<string> Flags { get; set; } = [];
    public List<string> EnvNames { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);

    public AdapterLaunch? Launch { get; set; }
    public AdapterPreload? Preload { get; set; }
    public List<string> WrapperArgs { get; set; } = [];
}

/// <summary>
/// Launch-profile detection.
///
/// Every port is packaged differently: one wants <c>victory.exe play &lt;exe&gt;</c>,
/// one wants <c>leonida.exe run &lt;exe&gt; --execute</c>, one only reads
/// <c>LEONIDA_GAME_DIR</c>, and one is a GUI shell that needs no arguments at
/// all. Hand-writing an adapter for each of them does not scale, so this works
/// the port out instead.
///
/// Three independent signals are combined:
///   1. the layout — which .exe/.cmd under the port directory is the entry point
///   2. <c>--help</c> — the command grammar: subcommands, positionals, flags
///   3. binary text — the environment variable names baked into the program
///
/// Signal 3 is what makes this reliable: an emulator that reads
/// <c>LEONIDA_GAME_DIR</c> / <c>LEONIDA_CACHE_DIR</c> carries those literals in
/// its own image, so the launcher can learn a port's convention without a human
/// writing it down. Signal 2 supplies the argv shape, signal 1 picks the file.
/// </summary>
internal static class LauncherProfile
{
    private const int MaxScanBytes = 48 * 1024 * 1024;
    private const int MaxProbes = 4;
    private const int MaxAltProbes = 3;

    /// <summary>Harnesses that ship next to a real port but never start the title.</summary>
    private static readonly Regex ProbeExclude = new(
        @"^(test_|test-|sample_|bench_?|perf_?|demo_?|example_?)|(_test|_bench|_sample|_demo)\.exe$|^(dxc|fxc|dxil|dxcompiler|python|pythonw|node|npm|7z|unins|vc_redist|crash|report|setup|install|updater)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Environment variables that belong to the toolchain, not to the port.</summary>
    private static readonly Regex EnvNoise = new(
        "^(RUST|D3D12|D3DCOMPILER|COMMITTED|DXIL|VK_|VKD3D|NVAPI|AMD_|INTEL_|MESA_|WINE|PATH|TEMP|TMP|APPDATA|LOCALAPPDATA|PROGRAM|SYSTEM|USER|PROCESSOR|NUMBER|COMPUTER|COMSPEC|WINDIR|HOMEDRIVE|HOMEPATH|PATHEXT|PSMODULE|DRIVERDATA|ALLUSERSPROFILE|PROGRAMDATA|__)",
        RegexOptions.Compiled);

    /// <summary>Suffixes that name a directory the port needs to be told about.</summary>
    private static readonly Regex DirSuffix = new(
        @"^(.+)_(GAME_DIR|GAME_PATH|GAME_ROOT|GAME_FOLDER|CACHE_DIR|CACHE_PATH|DATA_DIR|DATA_PATH|TITLE_DIR)$",
        RegexOptions.Compiled);

    /// <summary>Subcommands that mean "start the title".</summary>
    private static readonly Regex RunWords = new(@"^(play|run|launch|start|boot|execute|exec|go)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Positional argument names that mean "the title's executable". Real help
    /// pages spell this many ways — <c>EXE</c>, <c>TITLE</c>,
    /// <c>package_dir_or_config_or_exe</c> — so the test is per token.
    /// </summary>
    private static readonly Regex ExeWords = new(@"^(exe|game|title|program|binary|app|target|image)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EnvNamePattern = new(@"\b([A-Z][A-Z0-9]{1,31}(?:_[A-Z0-9]{1,32}){1,5})\b",
        RegexOptions.Compiled);

    private static readonly Regex FlagPattern = new(
        "(?:^|[\\s\\x00\"'\\[=])(--[a-z][a-z0-9]*(?:-[a-z0-9]+){0,3})(?=[\\s\\x00\"'\\]<>.,=]|$)",
        RegexOptions.Compiled);

    private static readonly string[] ExecuteFlags = ["--execute", "--run", "--launch", "--start", "--go", "--now"];

    /// <summary>
    /// Some builds refuse to start unless their own launcher script prepared the
    /// environment. They say so in a literal string inside the image.
    /// </summary>
    private static readonly Regex GuardText = new(
        @"starts? only from (its|the|their) own launcher|must be (started|launched|run) (only )?(from|by|via)|launch(ed)? (it )?(from|via) (its|the) own|run (it )?(through|via) (its|the) own launcher|please (start|launch) (it )?(from|via) (its|the) own",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EntryBonus =
        new("runtime|core|headless|cli|boot|loader|console|server|agent", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EntryPenalty = new(
        "launcher|studio|gui|panel|setup|helper|probe|trace|sample|test|bench|report|crash|unins|updater",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ── reading a binary ──────────────────────────────────────────────────
    /// <summary>First <paramref name="bytes"/> of a file as Latin-1, or empty when unreadable.</summary>
    internal static string ReadHead(string absolute, int bytes = MaxScanBytes)
    {
        try
        {
            var info = new FileInfo(absolute);
            if (!info.Exists)
                return string.Empty;
            int take = (int)Math.Min(info.Length, bytes);
            if (take <= 0)
                return string.Empty;
            using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buffer = new byte[take];
            int read = stream.Read(buffer, 0, take);
            return Encoding.Latin1.GetString(buffer, 0, read);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    /// <summary>Every SCREAMING_SNAKE env-var-looking literal in the image.</summary>
    internal static HashSet<string> ScanEnvNames(string? text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
            return names;
        foreach (Match match in EnvNamePattern.Matches(text))
        {
            string name = match.Groups[1].Value;
            if (EnvNoise.IsMatch(name))
                continue;
            // A literal with three underscores is usually a constant, not a knob;
            // keep the ones whose tail looks like a path so `X_GAME_DIR` stays.
            if (!DirSuffix.IsMatch(name) && name.Split('_').Length > 4)
                continue;
            names.Add(name);
        }
        return names;
    }

    /// <summary>CLI flags embedded in the image, for ports whose --help prints nothing.</summary>
    internal static HashSet<string> ScanFlags(string? text)
    {
        var flags = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
            return flags;
        foreach (Match match in FlagPattern.Matches(text))
            flags.Add(match.Groups[1].Value);
        return flags;
    }

    // ── parsing --help ────────────────────────────────────────────────────
    /// <summary>Turn clap/argparse/plain help text into a small grammar.</summary>
    internal static HelpGrammar ParseHelp(string? text)
    {
        string source = text ?? string.Empty;
        var grammar = new HelpGrammar();
        if (source.Trim().Length == 0)
            return grammar;

        var lines = source.Split('\n').Select(line => line.TrimEnd('\r')).ToList();

        // --- Usage line(s): the argv shape of this invocation ---------------
        string? subcommand = null;
        var rootPositionals = new List<HelpPositional>();
        var rootOptions = new List<HelpOption>();
        var commands = new List<HelpCommand>();
        string program = string.Empty;
        bool ok = false;

        foreach (string line in lines)
        {
            var usage = Regex.Match(line, @"^\s*Usage:\s*(.+)$", RegexOptions.IgnoreCase);
            if (!usage.Success)
                continue;
            ok = true;
            var tokens = Regex.Split(usage.Groups[1].Value.Trim(), @"\s+").Where(t => t.Length > 0).ToList();
            program = tokens.Count > 0 ? tokens[0] : string.Empty;
            var rest = tokens.Skip(1).ToList();
            if (rest.Count > 0 && Regex.IsMatch(rest[0], @"^[a-z][\w-]*$"))
            {
                subcommand = rest[0];
                rootPositionals = ParsePositionals(rest.Skip(1));
            }
            else
            {
                rootPositionals = ParsePositionals(rest);
            }
            break;
        }

        // --- Indented usage table --------------------------------------------
        // Hand-rolled help sometimes prints a bare "Usage:" and then one indented
        // line per subcommand, each starting with the program name.
        if (commands.Count == 0)
        {
            int at = lines.FindIndex(line => Regex.IsMatch(line, @"^\s*Usage:\s*$", RegexOptions.IgnoreCase));
            if (at >= 0)
            {
                string tableProgram = string.Empty;
                foreach (string raw in lines.Skip(at + 1))
                {
                    if (raw.Trim().Length == 0)
                    {
                        if (tableProgram.Length > 0)
                            break;
                        continue;
                    }
                    if (!Regex.IsMatch(raw, @"^\s{2,}\S"))
                        break;
                    string line = raw.Trim();
                    var words = Regex.Split(line, @"\s+").Where(word => word.Length > 0).ToList();
                    if (tableProgram.Length == 0 && words.Count > 0)
                        tableProgram = words[0];
                    var rest = words.Count > 0 && words[0] == tableProgram ? words.Skip(1).ToList() : words;
                    string sub = rest.Count > 0 ? rest[0] : string.Empty;
                    if (!Regex.IsMatch(sub, @"^[a-z][\w-]*$"))
                        continue;
                    var positionals = ParsePositionals(rest.Skip(1)
                        .Where(word => !Regex.IsMatch(word, @"^\[?--")).ToList());
                    commands.Add(new HelpCommand { Name = sub, Positionals = positionals });
                    if (program.Length == 0)
                        program = tableProgram;
                    ok = true;
                }
            }
        }

        // --- "Commands:" table -----------------------------------------------
        bool inCommands = false;
        bool inOptions = false;
        foreach (string line in lines)
        {
            if (Regex.IsMatch(line, @"^\s*Commands:\s*$", RegexOptions.IgnoreCase))
            {
                inCommands = true;
                inOptions = false;
                continue;
            }
            if (Regex.IsMatch(line, @"^\s*(Options|Arguments|Global Options|Flags):\s*$", RegexOptions.IgnoreCase))
            {
                inOptions = true;
                inCommands = false;
                continue;
            }
            if (line.Trim().Length == 0)
                continue;

            if (inCommands)
            {
                var entry = Regex.Match(line, @"^\s{2,}([a-z][\w-]*)\s{2,}(\S.*)$");
                if (entry.Success && !Regex.IsMatch(entry.Groups[1].Value, "^(help|version)$", RegexOptions.IgnoreCase))
                {
                    commands.Add(new HelpCommand
                    {
                        Name = entry.Groups[1].Value,
                        About = entry.Groups[2].Value.Trim(),
                    });
                }
            }
            if (inOptions)
            {
                var option = ParseOptionLine(line);
                if (option is not null)
                    rootOptions.Add(option);
            }
        }

        return new HelpGrammar
        {
            Program = program,
            Subcommand = subcommand,
            Positionals = rootPositionals,
            Options = rootOptions,
            Commands = commands,
            Ok = ok,
        };
    }

    internal static List<HelpPositional> ParsePositionals(IEnumerable<string> tokens)
    {
        var output = new List<HelpPositional>();
        foreach (string token in tokens)
        {
            if (Regex.IsMatch(token, @"^\[OPTIONS\]$", RegexOptions.IgnoreCase))
                continue;
            if (token == "--" || token.StartsWith("--<", StringComparison.Ordinal))
                continue;

            if (token.Length > 0 && (token[0] == '[' || token[0] == '<'))
            {
                var match = Regex.Match(token, @"^([[<])([A-Za-z][\w-]*)([\]>])(\.\.\.)?$");
                if (!match.Success)
                    continue;
                output.Add(new HelpPositional
                {
                    Name = match.Groups[2].Value,
                    Required = match.Groups[1].Value == "<",
                    Variadic = match.Groups[4].Success,
                });
                continue;
            }

            // Hand-rolled help pages (xvboot) write positionals bare:
            // `xvboot exec TITLE`. An all-caps word with no punctuation is a
            // placeholder, not a literal.
            if (Regex.IsMatch(token, "^[A-Z][A-Z0-9_]{1,30}$"))
                output.Add(new HelpPositional { Name = token, Required = true });
        }
        return output;
    }

    internal static HelpOption? ParseOptionLine(string line)
    {
        // clap/clap-derive right-aligns the description column, but an option
        // without a description ends the line right after the value placeholder.
        var match = Regex.Match(line,
            @"^\s*(?:-[A-Za-z](?:,\s*|\s+))?(--[a-z][\w-]*)(?:[\s=]+<([A-Z_]+)>)?(?:\s{2,}(.*))?$");
        if (!match.Success)
            return null;

        string about = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
        var values = Regex.Match(about, @"\[possible values:\s*([^\]]+)\]");
        var fallback = Regex.Match(about, @"\[default:\s*([^\]]+)\]");
        return new HelpOption
        {
            Flag = match.Groups[1].Value,
            Value = match.Groups[2].Success ? match.Groups[2].Value : string.Empty,
            About = Regex.Replace(about, @"\[[^\]]*\]", string.Empty).Trim(),
            Values = values.Success
                ? values.Groups[1].Value.Split(',').Select(part => part.Trim()).Where(part => part.Length > 0).ToList()
                : [],
            Default = fallback.Success ? fallback.Groups[1].Value.Trim() : string.Empty,
        };
    }

    /// <summary>Sub-grammar for one subcommand, from <c>exe &lt;cmd&gt; --help</c>.</summary>
    internal static HelpCommand ParseSubHelp(string? text, string name)
    {
        var grammar = ParseHelp(text);
        return new HelpCommand
        {
            Name = name,
            Positionals = grammar.Positionals,
            Options = grammar.Options,
            Ok = grammar.Ok,
        };
    }

    internal static bool NamesTheTitle(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        var tokens = Regex.Split(name.ToLowerInvariant(), "[^a-z0-9]+").Where(token => token.Length > 0);
        return tokens.Any(token => ExeWords.IsMatch(token));
    }

    // ── wrapper scripts ───────────────────────────────────────────────────
    /// <summary>
    /// A .cmd/.bat wrapper hides the real program. Follow the script to the first
    /// executable it starts, so the env scan and the help probe see the engine
    /// rather than the wrapper.
    /// </summary>
    internal static (string Relative, string Absolute)? ResolveScriptEntry(string dir, string relative)
    {
        string absolute = Path.GetFullPath(Path.Combine(dir, relative.Replace('/', '\\')));
        string scriptDir = Path.GetDirectoryName(absolute) ?? dir;
        string text = ReadHead(absolute, 1024 * 1024);
        if (text.Length == 0)
            return null;

        // A batch file usually does `set "X=%~dp0bin\thing.exe"` and then starts
        // `"%X%"`. Expand those two forms before looking for a program name.
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(text, "set\\s+\"?([A-Za-z_][A-Za-z0-9_]*)=([^\"\\r\\n]*)\"?",
                     RegexOptions.IgnoreCase))
        {
            variables[match.Groups[1].Value] = match.Groups[2].Value.Trim();
        }

        string Expand(string raw, int depth = 0)
        {
            if (depth > 4)
                return raw;
            string output = Regex.Replace(raw, "%~dp0", scriptDir + "\\", RegexOptions.IgnoreCase);
            output = Regex.Replace(output, "%~dpn0", absolute, RegexOptions.IgnoreCase);
            bool changed = false;
            output = Regex.Replace(output, "%([A-Za-z_][A-Za-z0-9_]*)%", match =>
            {
                if (!variables.TryGetValue(match.Groups[1].Value, out string? hit))
                    return match.Value;
                changed = true;
                return hit;
            });
            return changed ? Expand(output, depth + 1) : output;
        }

        (string, string)? TryPath(string raw)
        {
            string cleaned = Expand(raw).Trim().Trim('"').TrimStart('\\', '/').Trim();
            if (cleaned.Length == 0 || !cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return null;

            IEnumerable<string> candidates = Path.IsPathRooted(cleaned)
                ? [cleaned]
                : [Path.GetFullPath(Path.Combine(scriptDir, cleaned)), Path.GetFullPath(Path.Combine(dir, cleaned))];
            foreach (string candidate in candidates)
            {
                try
                {
                    if (!File.Exists(candidate))
                        continue;
                    return (Path.GetRelativePath(dir, candidate).Replace('\\', '/'), candidate);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or ArgumentException)
                {
                }
            }
            return null;
        }

        // Direct mentions: `"%~dp0bin\x.exe"`, `"C:\path\x.exe"`, bare `x.exe`.
        foreach (Match match in Regex.Matches(text, "\"([^\"\\r\\n]+\\.exe)\"|([A-Za-z0-9_.\\\\/%~:-]+\\.exe)",
                     RegexOptions.IgnoreCase))
        {
            string raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            var hit = TryPath(raw);
            if (hit is not null)
                return hit;
        }

        // Indirect mentions: `start "" "%ENGINE%"`. Resolve every variable that
        // points at a program and prefer the one the script actually starts.
        foreach (var (name, value) in variables)
        {
            if (!value.Contains(".exe", StringComparison.OrdinalIgnoreCase))
                continue;
            bool started = Regex.IsMatch(text, $"%{Regex.Escape(name)}%", RegexOptions.IgnoreCase);
            var hit = TryPath(value);
            if (hit is not null && started)
                return hit;
        }
        foreach (var (_, value) in variables)
        {
            if (!value.Contains(".exe", StringComparison.OrdinalIgnoreCase))
                continue;
            var hit = TryPath(value);
            if (hit is not null)
                return hit;
        }
        return null;
    }

    /// <summary>
    /// A batch/PowerShell wrapper can carry arguments the engine's own help page
    /// never mentions. When the script names the engine and takes the game path
    /// as its first parameter, the script is the entry point.
    /// </summary>
    internal static (string Kind, List<string> Args)? ScriptTakesGameArg(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        // A preset name is not a game path: cool_fox's Play-VIctory.cmd compares
        // %~1 against "pareto-residency" and rejects anything else.
        if (Regex.IsMatch(text, "%~1\"?\\s*==\\s*\"[^\"]*\"", RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(text, "%~1\\s*\\\\[^\"\\r\\n]*\\.exe", RegexOptions.IgnoreCase))
            return null;

        // PercyScarlett's play.bat takes the dump FOLDER (`cd /d "%~1"` then
        // `"%~1\game_scarlett_master.exe"`); GTA6-BootTest's run.bat takes the EXE.
        bool dirish = Regex.IsMatch(text, "cd\\s+/d\\s+\"?%~1", RegexOptions.IgnoreCase) ||
                      Regex.IsMatch(text, "%~1\\s*\\\\[^\"\\r\\n]*\\.exe", RegexOptions.IgnoreCase);
        if (dirish)
            return ("dir", ["{gameDir}"]);

        if (Regex.IsMatch(text, "%[~]?1|%~dp0[^\\r\\n]*%1|\\$args\\b|Param\\(\\s*\\$Game|\\[string\\]\\$Game|\\$Game\\s*=",
                RegexOptions.IgnoreCase) ||
            Regex.IsMatch(text, "-Game\\b", RegexOptions.IgnoreCase))
            return ("exe", ["{gameExe}"]);

        return null;
    }

    internal static bool ScriptMentions(string? text, string relative)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        string baseName = relative.Contains('/') ? relative[(relative.LastIndexOf('/') + 1)..] : relative;
        string stem = Regex.Replace(baseName, "\\.exe$", string.Empty, RegexOptions.IgnoreCase);
        return Regex.IsMatch(text, Regex.Escape(stem), RegexOptions.IgnoreCase);
    }

    /// <summary>Every wrapper script under the port, PowerShell included.</summary>
    internal static List<(string Relative, string Absolute, string Name)> ListScripts(string dir, int maxDepth = 3)
    {
        var output = new List<(string, string, string)>();

        void Walk(string current, int depth)
        {
            if (depth > maxDepth)
                return;
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current).ToList();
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
                    if (Regex.IsMatch(name, "^(node_modules|\\.git|target|obj|bin64|debug|pdb)$", RegexOptions.IgnoreCase))
                        continue;
                    var info = new DirectoryInfo(absolute);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    Walk(absolute, depth + 1);
                    continue;
                }
                if (!Regex.IsMatch(name, "\\.(cmd|bat|ps1)$", RegexOptions.IgnoreCase))
                    continue;
                output.Add((Path.GetRelativePath(dir, absolute).Replace('\\', '/'), absolute, name));
            }
        }

        Walk(dir, 0);
        return output.OrderBy(item => item.Item1.Length).ToList();
    }

    /// <summary>PowerShell parameter blocks: <c>[string]$Game</c>, <c>[switch]$NoMenu</c>, …</summary>
    internal static (string Flag, string Kind)? Ps1GameParam(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var match = Regex.Match(text, @"\[string\]\$(Game|GameDir|GamePath|GameFolder)\b", RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;

        // The same parameter name means two different things: KLBF Lab's play.ps1
        // wants the dump folder and appends game_scarlett_master.exe itself, while
        // GTA6-BootTest's go.ps1 wants the executable and hands it straight to the
        // harness. Tell them apart by whether the script joins the parameter with
        // a title executable.
        string name = match.Groups[1].Value;
        bool dirish = Regex.IsMatch(text, $"Join-Path\\s+\\${Regex.Escape(name)}\\b[^\\r\\n]*\\.exe",
                          RegexOptions.IgnoreCase) ||
                      Regex.IsMatch(text, $"\\${Regex.Escape(name)}\\s*\\+\\s*['\"][^'\"]*\\.exe", RegexOptions.IgnoreCase);
        return ($"-{name}", dirish ? "dir" : "exe");
    }

    /// <summary>
    /// Pick the wrapper script a port expects. Preference order:
    ///  1. a script that names the engine and takes the game path itself,
    ///  2. a .ps1 with a <c>[string]$Game</c> parameter,
    ///  3. any script that names the engine.
    /// </summary>
    internal static WrapperScript? PickWrapper(string dir, string engineRelative,
        List<(string Relative, string Absolute, string Name)> scripts)
    {
        var scored = new List<WrapperScript>();
        foreach (var (relative, absolute, _) in scripts)
        {
            string text = ReadHead(absolute, 1024 * 1024);
            if (text.Length == 0)
                continue;

            bool names = engineRelative.Length > 0 && ScriptMentions(text, engineRelative);
            var gameArg = ScriptTakesGameArg(text);
            bool takesGame = gameArg is not null;
            bool isPs1 = relative.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);
            var gameSwitch = isPs1 ? Ps1GameParam(text) : null;

            int score = 0;
            if (names)
                score += 20;
            if (takesGame)
                score += 15;
            if (gameSwitch is not null)
                score += 12;
            if (isPs1)
                score += 2;
            if (score <= 0)
                continue;

            var args = gameSwitch is { } knob
                ? new List<string> { knob.Flag, knob.Kind == "dir" ? "{gameDir}" : "{gameExe}" }
                : gameArg is { } arg
                    ? new List<string>(arg.Args)
                    : [];

            // A script that offers a no-dialog switch gets it: the launcher runs it
            // hidden, so a setup window would look like a hang. -NoBuild is only
            // safe when the binary the script would build is already there.
            var quietNames = new List<string> { "NoMenu", "NoSetup", "SkipSetup", "Unattended" };
            if (engineRelative.Length > 0 && File.Exists(Path.Combine(dir, engineRelative.Replace('/', '\\'))))
                quietNames.Insert(0, "NoBuild");
            string? quiet = quietNames.FirstOrDefault(name =>
                Regex.IsMatch(text, $"\\[switch\\]\\${Regex.Escape(name)}\\b", RegexOptions.IgnoreCase));
            if (quiet is not null && args.Count > 0)
                args.Add($"-{quiet}");

            scored.Add(new WrapperScript
            {
                Relative = relative,
                Absolute = absolute,
                Args = args,
                Score = score,
            });
        }

        return scored.OrderByDescending(item => item.Score)
            .ThenBy(item => item.Relative.Length)
            .FirstOrDefault();
    }

    // ── deriving an adapter from the signals ──────────────────────────────
    /// <summary>Pick the environment prefix the port uses for its own paths.</summary>
    internal static string PickPrefix(HashSet<string> envNames)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string name in envNames)
        {
            var match = DirSuffix.Match(name);
            if (!match.Success)
                continue;
            string prefix = match.Groups[1].Value;
            counts[prefix] = counts.TryGetValue(prefix, out int hits) ? hits + 1 : 1;
        }
        if (counts.Count == 0)
            return string.Empty;

        string best = string.Empty;
        int bestScore = -1;
        foreach (var (prefix, hits) in counts)
        {
            // Prefer a prefix that also owns a lot of other knobs: that is the app's
            // own namespace rather than a one-off alias.
            int owned = envNames.Count(name => name.StartsWith(prefix + "_", StringComparison.Ordinal));
            int score = hits * 10 + Math.Min(owned, 50);
            if (score <= bestScore)
                continue;
            bestScore = score;
            best = prefix;
        }
        return best;
    }

    /// <summary>Which argv shape starts the title, given a parsed grammar.</summary>
    internal static LaunchShape? DeriveLaunchArgs(HelpGrammar grammar, List<HelpCommand> subGrammars)
    {
        var all = new List<LaunchShape>();

        if (grammar.Positionals.Any(item => NamesTheTitle(item.Name)))
        {
            // A hand-rolled usage line can spell the subcommand inline —
            // `Usage: xvboot exec TITLE` — in which case it is part of the argv.
            string inline = grammar.Subcommand is { Length: > 0 } sub && !sub.StartsWith('[') ? sub : string.Empty;
            all.Add(new LaunchShape
            {
                Command = inline,
                Args = [],
                Score = inline.Length > 0 ? 30 : 20,
                Unfillable = 0,
            });
            all[^1] = BuildShape(inline, grammar.Positionals, grammar.Options, all[^1].Score);
        }

        foreach (var sub in subGrammars)
        {
            if (!sub.Positionals.Any(item => NamesTheTitle(item.Name)))
                continue;
            int score = 30;
            if (RunWords.IsMatch(sub.Name))
                score += 20;
            // Not every "run the title" verb is equally good: `boot` in
            // kelvaroq-cli boots a boot animation, while `play` starts the title.
            if (Regex.IsMatch(sub.Name, "^(play|run|launch|execute|exec)$", RegexOptions.IgnoreCase))
                score += 10;
            if (Regex.IsMatch(sub.Name, "^(boot|start|go)$", RegexOptions.IgnoreCase))
                score -= 5;
            all.Add(BuildShape(sub.Name, sub.Positionals, sub.Options, score));
        }

        // A single "Usage:" table sometimes carries the positionals on the command
        // row itself, and the per-subcommand help is unavailable.
        if (all.Count == 0)
        {
            foreach (var command in grammar.Commands)
            {
                if (!command.Positionals.Any(item => NamesTheTitle(item.Name)))
                    continue;
                int score = 25;
                if (RunWords.IsMatch(command.Name))
                    score += 20;
                all.Add(BuildShape(command.Name, command.Positionals, command.Options, score));
            }
        }

        // A subcommand called `play`/`run` that takes no exe but prepares+binds is
        // still the right entry when the title sits beside the program.
        if (all.Count == 0)
        {
            foreach (var sub in subGrammars)
            {
                if (!RunWords.IsMatch(sub.Name))
                    continue;
                all.Add(BuildShape(sub.Name, sub.Positionals, sub.Options, 15));
            }
        }

        return all.OrderByDescending(item => item.Score).FirstOrDefault();
    }

    private static LaunchShape BuildShape(string command, List<HelpPositional> positionals, List<HelpOption> options,
        int score)
    {
        var args = new List<string>();
        if (command.Length > 0)
            args.Add(command);

        // Positionals the probe cannot fill. `harness <exe> <stubdir> <logdir>
        // <timeoutSec> <load|run>` needs four more values besides the title, so the
        // binary alone is not a usable command line even though it does take one.
        int unfillable = positionals.Count(item => item.Required && !NamesTheTitle(item.Name));
        if (positionals.Any(item => NamesTheTitle(item.Name)))
            args.Add("{gameExe}");
        foreach (string flag in ExecuteFlags)
        {
            if (!options.Any(option => option.Flag == flag))
                continue;
            args.Add(flag);
            break;
        }

        return new LaunchShape { Args = args, Command = command, Score = score, Unfillable = unfillable };
    }

    /// <summary>Series S switch, if the port has one.</summary>
    internal static List<string> DeriveSeriesArgs(List<HelpCommand> subGrammars, List<HelpOption> rootOptions)
    {
        var pools = subGrammars.Select(sub => sub.Options).Concat([rootOptions]).ToList();
        foreach (var options in pools)
        {
            if (options.Any(option => option.Flag == "--series-s"))
                return ["--series-s"];
        }
        foreach (var options in pools)
        {
            var console = options.FirstOrDefault(option => option.Flag == "--console");
            if (console is not null && console.Values.Contains("series-s"))
                return ["--console", "series-s"];
        }
        return [];
    }

    /// <summary>Preload command, if the port can fill its shader cache ahead of time.</summary>
    internal static PreloadShape? DerivePreload(List<HelpCommand> subGrammars)
    {
        var byName = subGrammars
            .GroupBy(sub => sub.Name.ToLowerInvariant())
            .ToDictionary(group => group.Key, group => group.First());

        if (byName.TryGetValue("preload", out var preload))
        {
            var args = new List<string> { "preload", "{gameDir}" };
            if (preload.Options.Any(option => option.Flag == "--jobs"))
                args.AddRange(["--jobs", "{jobs}"]);
            return new PreloadShape
            {
                ArgsTemplate = args,
                Mode = "preload",
                Note = "自带 preload 子命令：先翻译着色器再预热管线",
            };
        }

        if (byName.TryGetValue("shaders", out var shaders))
        {
            var args = new List<string> { "shaders", "{gameDir}" };
            if (shaders.Options.Any(option => option.Flag == "--jobs"))
                args.AddRange(["--jobs", "{jobs}"]);
            return new PreloadShape
            {
                ArgsTemplate = args,
                Mode = "shaders",
                Note = "自带 shaders 子命令：把着色器全部翻译进缓存",
            };
        }

        if (byName.TryGetValue("translate", out var translate))
        {
            if (translate.Options.Any(option => option.Flag == "--warm"))
            {
                var args = new List<string> { "translate", "--warm", "all", "{gameDir}" };
                if (translate.Options.Any(option => option.Flag == "--jobs"))
                    args.AddRange(["--jobs", "{jobs}"]);
                return new PreloadShape
                {
                    ArgsTemplate = args,
                    Mode = "translate",
                    Note = "translate --warm all：预翻译全部着色器（约数分钟）",
                };
            }

            // Newer victory builds dropped `--warm` and `shaders` in favour of
            // `translate --cache <dir>`: "only translate into the shader cache
            // `run` reads", i.e. exactly a prewarm. Same job, different spelling —
            // and it is the only spelling these builds accept.
            if (translate.Options.Any(option => option.Flag == "--cache"))
            {
                var args = new List<string> { "translate", "--cache", "{gameDir}" };
                if (translate.Options.Any(option => option.Flag == "--jobs"))
                    args.AddRange(["--jobs", "{jobs}"]);
                return new PreloadShape
                {
                    ArgsTemplate = args,
                    Mode = "translate-cache",
                    Note = "translate --cache：把着色器全部翻译进 run 读取的缓存（约数分钟）",
                };
            }
        }

        return null;
    }

    /// <summary>Panel value → environment variable mappings the binary itself confirms.</summary>
    internal static Dictionary<string, string> DeriveEnvParams(HashSet<string> envNames, string prefix)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        if (prefix.Length == 0)
            return output;

        string? Pick(string pattern) => envNames
            .Where(name => Regex.IsMatch(name, pattern))
            .OrderBy(name => name, StringComparer.Ordinal)
            .FirstOrDefault();

        string escaped = Regex.Escape(prefix);
        if (Pick($"^{escaped}_(FULLSCREEN_)?RES(OLUTION)?$") is { } res)
            output[res] = "{resLeonida}";
        if (Pick($"^{escaped}_DLSS(_MODE)?$") is { } dlss)
            output[dlss] = "{dlssLeonida}";
        if (Pick($"^{escaped}_FRAMEGEN$") is { } framegen)
            output[framegen] = "{framegenOn}";
        if (Pick($"^{escaped}_FSR_FRAMEGEN$") is { } fsr)
            output[fsr] = "{fsrFramegenOn}";
        if (Pick($"^{escaped}_FRAMEGEN_X$") is { } framegenX)
            output[framegenX] = "{framegen}";
        if (Pick($"^{escaped}_FRAME_INTERVAL_US$") is { } fps)
            output[fps] = "{fpsIntervalUs}";
        return output;
    }

    /// <summary>Entry-point scoring for the layout signal.</summary>
    internal static int RankEntry(EntryCandidate candidate)
    {
        int score = 0;
        if (EntryBonus.IsMatch(candidate.Name))
            score += 30;
        if (EntryPenalty.IsMatch(candidate.Name))
            score -= 40;
        if (Regex.IsMatch(candidate.Name, "\\.(cmd|bat)$", RegexOptions.IgnoreCase))
            score += 4;
        if (!candidate.Relative.Contains('/'))
            score += 6;
        score += Math.Max(0, 12 - candidate.Relative.Split('/').Length * 3);
        return score;
    }

    // ── probing ───────────────────────────────────────────────────────────
    private sealed class GrammarProbe
    {
        internal HelpGrammar Grammar { get; init; } = new();
        internal List<HelpCommand> SubGrammars { get; init; } = [];
        internal string Text { get; init; } = string.Empty;
        internal bool FromImage { get; init; }
    }

    /// <summary>Run <c>--help</c> and the run/preload subcommand helps for one executable.</summary>
    private static async Task<GrammarProbe> ProbeGrammarAsync(string absolute, CancellationToken cancellation)
    {
        var grammar = new HelpGrammar();
        var subGrammars = new List<HelpCommand>();

        var top = await LauncherHeadless.ProbeHelpAsync(absolute, cancellation).ConfigureAwait(false);
        // A windowed program answers nothing: it opens a window and waits. Read the
        // usage page out of the image instead, so no stray window is left behind.
        string text = top.Text.Length > 0
            ? top.Text
            : top.Skipped
                ? LauncherHeadless.ImageHelp(absolute)
                : string.Empty;
        if (text.Length == 0)
            return new GrammarProbe { Grammar = grammar, Text = string.Empty, FromImage = top.Skipped };

        var parsed = ParseHelp(text);
        if (parsed.Ok)
            grammar = parsed;

        // Subcommand help needs a real console program; a GUI image only carries
        // the top-level page, which is enough to learn its positional shape.
        if (top.Skipped)
            return new GrammarProbe { Grammar = grammar, Text = text, FromImage = true };

        // Rank before slicing: the run subcommand can sit far down the list (`play`
        // is seventh on victory.exe), and probing everything costs seconds per port.
        var names = grammar.Commands.Select(command => command.Name).ToList();
        var wanted = names.Where(name => RunWords.IsMatch(name))
            .Concat(names.Where(name => Regex.IsMatch(name, "^(preload|shaders|translate|warm)$", RegexOptions.IgnoreCase)))
            .Take(MaxProbes)
            .ToList();

        foreach (string name in wanted)
        {
            var sub = await LauncherHeadless
                .ProbeHelpAsync(absolute, cancellation, TimeSpan.FromSeconds(6), [name, "--help"])
                .ConfigureAwait(false);
            if (sub.Text.Length == 0)
                continue;
            var subGrammar = ParseSubHelp(sub.Text, name);
            if (subGrammar.Ok || subGrammar.Options.Count > 0)
                subGrammars.Add(subGrammar);
        }

        return new GrammarProbe { Grammar = grammar, SubGrammars = subGrammars, Text = text };
    }

    /// <summary>
    /// Some ports print no usage page but do complain about the arguments they got,
    /// and that complaint is as good as a help page. <c>loader.exe</c> is the shape
    /// that matters: run with no argv it says "Target executable not found: &lt;cwd&gt;",
    /// which tells us the title is its first positional.
    /// </summary>
    internal static (List<string> Args, string Source)? InferArgvFromError(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        string body = text.Length > 4000 ? text[..4000] : text;
        bool wantsExe = Regex.IsMatch(body,
            "target executable not found|no (game|title|executable|image) (given|specified|provided)|missing (game|title|executable)|(game|title) (path|exe(cutable)?) (is )?required|usage:\\s*\\S+\\s+<[^>]*(exe|title|game|image|path)",
            RegexOptions.IgnoreCase);
        if (!wantsExe)
            return null;

        // A usage line tells us the exact prefix; otherwise assume a bare positional.
        var usage = Regex.Match(body, @"usage:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        var words = usage.Success
            ? Regex.Split(usage.Groups[1].Value.Trim(), @"\s+")
                .Where(word => word.Length > 0 && !Regex.IsMatch(word, "^\\[?options?\\]?$", RegexOptions.IgnoreCase) &&
                               !word.StartsWith('-'))
                .Skip(1)
                .Where(word => word.StartsWith('<') || word.StartsWith('['))
                .ToList()
            : [];

        var prefix = words.Where(word => !word.StartsWith('[')).ToList();
        var flags = usage.Success
            ? Regex.Matches(usage.Groups[1].Value, "--[a-z][\\w-]*", RegexOptions.IgnoreCase)
                .Select(match => match.Value).ToList()
            : [];
        string executeFlag = flags.FirstOrDefault(flag =>
            Regex.IsMatch(flag, "^--(execute|run|launch|start|go|now)$", RegexOptions.IgnoreCase)) ?? string.Empty;

        var args = new List<string>(prefix) { "{gameExe}" };
        if (executeFlag.Length > 0)
            args.Add(executeFlag);
        return (args, "error");
    }

    private sealed class ProbeAttempt
    {
        internal string Relative { get; init; } = string.Empty;
        internal HashSet<string> EnvNames { get; init; } = new(StringComparer.Ordinal);
        internal HashSet<string> Flags { get; init; } = new(StringComparer.Ordinal);
        internal HelpGrammar? Grammar { get; init; }
        internal List<HelpCommand> SubGrammars { get; init; } = [];
        internal LaunchShape? Plan { get; init; }
        internal (List<string> Args, string Source)? ErrorArgv { get; init; }
    }

    /// <summary>Work out how to start a deployed port, and how to preload its caches.</summary>
    internal static async Task<LaunchProfile> DetectAsync(string portDir, string? exe, LauncherAdapter? adapter,
        string repo = "", bool deep = true, CancellationToken cancellation = default)
    {
        string dir = portDir ?? string.Empty;
        var profile = new LaunchProfile
        {
            Repo = repo,
            PortDir = dir,
            ProbedAt = DateTime.UtcNow.ToString("o"),
        };
        if (dir.Length == 0 || !Directory.Exists(dir))
        {
            profile.Reason = "端口目录不存在";
            return profile;
        }

        // ---- signal 1: the layout ----------------------------------------
        var candidates = LauncherHeadless.FindCandidates(dir)
            .Select(candidate => new { Candidate = candidate, Score = RankEntry(candidate) })
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Candidate.Relative.Length)
            .ToList();

        string declared = (adapter?.Launch?.Exe ?? string.Empty).Replace('\\', '/');
        string entry = string.Empty;
        if (declared.Length > 0 && File.Exists(Path.Combine(dir, declared.Replace('/', '\\'))))
        {
            entry = declared;
            profile.Evidence.Add($"适配清单声明的入口：{declared}");
        }
        if (entry.Length == 0 && !string.IsNullOrWhiteSpace(exe))
        {
            string relative = exe!.Replace('\\', '/');
            if (File.Exists(Path.Combine(dir, relative.Replace('/', '\\'))))
            {
                entry = relative;
                profile.Evidence.Add($"安装记录里的主程序：{relative}");
            }
        }
        if (entry.Length == 0 && candidates.Count > 0)
        {
            entry = candidates[0].Candidate.Relative;
            profile.Evidence.Add($"目录里评分最高的可执行文件：{entry}");
        }
        if (entry.Length == 0)
        {
            profile.Reason = "目录里没有可执行文件";
            return profile;
        }
        profile.Entry = entry;

        // A .cmd/.bat wrapper is not the program: follow it, because the real
        // engine is what carries the env names and the --help grammar.
        string probeTarget = entry;
        if (Regex.IsMatch(entry, "\\.(cmd|bat)$", RegexOptions.IgnoreCase))
        {
            var inner = ResolveScriptEntry(dir, entry);
            if (inner is not null)
            {
                profile.ScriptEntry = entry;
                probeTarget = inner.Value.Relative;
                profile.Evidence.Add($"命令行脚本 {entry} 启动的是 {inner.Value.Relative}");
                profile.Entry = inner.Value.Relative;
            }
        }
        profile.ProbeTarget = probeTarget;

        // ---- signals 2 and 3: grammar and image strings --------------------
        // The manifest's entry is often the vendor's GUI shell (Kelvaroq.exe,
        // KLBF Lab.exe, scarlett_studio.exe). That shell does not answer --help
        // and carries none of the env names, while a CLI sibling next to it does
        // all of the work. So probe the primary target first and, when it tells
        // us nothing useful, walk the other plausible executables.
        var probeOrder = new List<string> { probeTarget };
        foreach (var item in candidates)
        {
            if (probeOrder.Count >= 1 + MaxAltProbes)
                break;
            if (!item.Candidate.Relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ProbeExclude.IsMatch(item.Candidate.Name))
                continue;
            if (probeOrder.Any(item2 => string.Equals(item2, item.Candidate.Relative, StringComparison.OrdinalIgnoreCase)))
                continue;
            probeOrder.Add(item.Candidate.Relative);
        }

        var attempts = new List<ProbeAttempt>();
        foreach (string relative in probeOrder)
        {
            string absolute = Path.GetFullPath(Path.Combine(dir, relative.Replace('/', '\\')));
            if (!File.Exists(absolute))
                continue;

            bool isExe = absolute.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            string text = isExe ? ReadHead(absolute) : string.Empty;
            HelpGrammar? probeGrammar = null;
            var probeSubGrammars = new List<HelpCommand>();
            LaunchShape? probePlan = null;
            (List<string> Args, string Source)? errorArgv = null;

            if (deep && isExe)
            {
                var probed = await ProbeGrammarAsync(absolute, cancellation).ConfigureAwait(false);
                probeGrammar = probed.Grammar;
                probeSubGrammars = probed.SubGrammars;
                probePlan = DeriveLaunchArgs(probed.Grammar, probed.SubGrammars);
                errorArgv = InferArgvFromError(probed.Text);
            }

            var attempt = new ProbeAttempt
            {
                Relative = relative,
                EnvNames = ScanEnvNames(text),
                Flags = ScanFlags(text),
                Grammar = probeGrammar,
                SubGrammars = probeSubGrammars,
                Plan = probePlan,
                ErrorArgv = errorArgv,
            };
            attempts.Add(attempt);

            // A target that hands us a way to pass the game is the one we want; no
            // need to keep spawning its neighbours.
            if (probePlan?.Args.Contains("{gameExe}") == true || errorArgv is not null)
                break;
        }

        var chosen = attempts.FirstOrDefault(item => item.Plan?.Args.Contains("{gameExe}") == true)
                     ?? attempts.FirstOrDefault(item => item.ErrorArgv is not null)
                     ?? attempts.FirstOrDefault(item => item.Plan is not null)
                     ?? attempts.FirstOrDefault(item => item.Grammar?.Ok == true)
                     ?? attempts.FirstOrDefault(item => item.EnvNames.Count > 0)
                     ?? attempts.FirstOrDefault();
        if (chosen is null)
        {
            profile.Reason = "目录里没有可执行文件";
            return profile;
        }

        // The engine may refuse to run on its own. If its image says so, the entry
        // becomes the wrapper script instead of the binary.
        string chosenText = chosen.Relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? ReadHead(Path.Combine(dir, chosen.Relative.Replace('/', '\\')))
            : string.Empty;
        if (GuardText.IsMatch(chosenText))
        {
            string guardMessage = GuardText.Match(chosenText).Value;
            profile.Evidence.Add($"{chosen.Relative} 拒绝独立启动（镜像里写着“{guardMessage.Trim()}”）");
            profile.Guarded = true;
            var wrapper = PickWrapper(dir, chosen.Relative, ListScripts(dir));
            if (wrapper is not null)
            {
                profile.ScriptEntry = wrapper.Relative;
                profile.Entry = wrapper.Relative;
                profile.WrapperArgs = wrapper.Args;
                profile.Evidence.Add($"改用它自己的启动脚本 {wrapper.Relative}");
                if (wrapper.Args.Count > 0)
                    profile.Evidence.Add($"脚本用 {wrapper.Args[0]} 接收游戏位置");
            }
        }

        if (!string.Equals(chosen.Relative, probeTarget, StringComparison.OrdinalIgnoreCase))
        {
            profile.Evidence.Add($"声明的入口没有可用命令行，改用 {chosen.Relative}");
            probeTarget = chosen.Relative;
            profile.ProbeTarget = probeTarget;
            if (profile.ScriptEntry.Length == 0)
                profile.Entry = probeTarget;
        }

        // Even when the manifest names the binary directly, a wrapper script in the
        // same folder may be the intended entry point: GTA6-BootTest's run.bat adds
        // the stub folder, log folder, timeout and mode that harness.exe requires.
        // Only when the binary cannot start the title by itself, though.
        bool binaryCarriesTitle = chosen.Plan?.Args.Contains("{gameExe}") == true && chosen.Plan.Unfillable == 0;
        if (!profile.Guarded && profile.ScriptEntry.Length == 0 && !binaryCarriesTitle)
        {
            var wrapper = PickWrapper(dir, chosen.Relative, ListScripts(dir));
            if (wrapper is not null && wrapper.Args.Count > 0 && wrapper.Score >= 35)
            {
                profile.ScriptEntry = wrapper.Relative;
                profile.Entry = wrapper.Relative;
                profile.WrapperArgs = wrapper.Args;
                profile.Evidence.Add($"同名脚本 {wrapper.Relative} 负责补全参数，改用它启动");
            }
        }

        var envNames = chosen.EnvNames;
        var flags = chosen.Flags;
        profile.EnvNames = envNames.OrderBy(name => name, StringComparer.Ordinal).ToList();
        profile.Flags = flags.OrderBy(name => name, StringComparer.Ordinal).ToList();
        string prefix = PickPrefix(envNames);
        profile.Prefix = prefix;

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (prefix.Length > 0)
        {
            foreach (string suffix in new[] { "GAME_DIR", "GAME_PATH", "GAME_ROOT", "GAME_FOLDER", "TITLE_DIR" })
            {
                string name = $"{prefix}_{suffix}";
                if (!envNames.Contains(name))
                    continue;
                env[name] = "{gameDir}";
                profile.Evidence.Add($"镜像里读到 {name}");
                break;
            }
        }
        if (envNames.Contains("LAUNCHER_GAME_DIR"))
            env["LAUNCHER_GAME_DIR"] = "{gameDir}";

        var cacheKeys = new List<string>();
        if (prefix.Length > 0)
        {
            foreach (string suffix in new[] { "CACHE_DIR", "CACHE_PATH", "SHADER_CACHE_DIR" })
            {
                string name = $"{prefix}_{suffix}";
                if (!envNames.Contains(name))
                    continue;
                cacheKeys.Add(name);
                profile.Evidence.Add($"镜像里读到 {name}");
                break;
            }
        }

        // ---- assemble the launch shape ------------------------------------
        var grammar = chosen.Grammar ?? new HelpGrammar();
        var subGrammars = chosen.SubGrammars;
        if (grammar.Ok)
            profile.Evidence.Add($"--help 解析成功（{grammar.Commands.Count} 个子命令）");
        if (subGrammars.Count > 0)
            profile.Evidence.Add($"探测了 {string.Join('、', subGrammars.Select(item => item.Name))} 的用法");

        var plan = chosen.Plan
                   ?? (chosen.ErrorArgv is { } error ? new LaunchShape { Args = error.Args } : null)
                   ?? DeriveLaunchArgs(grammar, subGrammars);
        if (chosen.ErrorArgv is not null)
            profile.Evidence.Add("从入口程序的报错里推出它需要一个主程序参数");

        var seriesArgs = DeriveSeriesArgs(subGrammars, grammar.Options);
        bool supportsSet = subGrammars.Any(sub => sub.Options.Any(option => option.Flag == "--set")) ||
                           grammar.Options.Any(option => option.Flag == "--set");
        var envParams = DeriveEnvParams(envNames, prefix);

        var argsTemplate = plan is null ? [] : new List<string>(plan.Args);

        // A wrapper script already encodes the argv it wants (and any environment
        // it sets), so run the script itself rather than second-guessing it —
        // unless the script's real target turned out to have a usable grammar.
        bool scriptAsEntry = profile.ScriptEntry.Length > 0 &&
                             (profile.Guarded || profile.WrapperArgs.Count > 0);
        bool runScript = profile.ScriptEntry.Length > 0 && plan is null && !profile.Guarded;
        if (runScript)
            argsTemplate = [];

        bool hasExeArg = argsTemplate.Contains("{gameExe}");
        bool hasDirArg = argsTemplate.Contains("{gameDir}");
        if (!hasExeArg && !hasDirArg && prefix.Length > 0 && !env.ContainsKey($"{prefix}_GAME_DIR"))
        {
            // No argv can carry the game: the port must read a variable instead. If
            // the image did not name one, still pass the conventional
            // `<PREFIX>_GAME_DIR` when we know the prefix — it costs nothing and is
            // what the family uses.
            env[$"{prefix}_GAME_DIR"] = "{gameDir}";
        }

        var finalArgs = profile.Guarded && profile.WrapperArgs.Count > 0
            ? profile.WrapperArgs
            : scriptAsEntry && profile.WrapperArgs.Count > 0
                ? profile.WrapperArgs
                : argsTemplate;
        bool guiOnly = finalArgs.Count == 0 && !supportsSet;

        string launchExe = (profile.Guarded || scriptAsEntry) && profile.ScriptEntry.Length > 0
            ? profile.ScriptEntry
            : runScript
                ? profile.ScriptEntry
                : probeTarget;

        profile.Launch = new AdapterLaunch
        {
            Exe = launchExe,
            ArgsTemplate = LaunchTemplateItem.Parse(new JsonArray([.. finalArgs.Select(arg => (JsonNode)JsonValue.Create(arg)!) ])),
            AlwaysArgs = [],
            SupportsSet = supportsSet,
            GuiOnly = guiOnly,
            EnvParams = envParams,
            CacheEnvKeys = cacheKeys,
            SeriesArgs = seriesArgs,
            Notes = BuildNotes(plan, entry, prefix, guiOnly, env, cacheKeys, envParams),
        };
        profile.Env = env;

        // ---- preload ------------------------------------------------------
        var pre = DerivePreload(subGrammars);
        if (pre is not null)
        {
            profile.Preload = new AdapterPreload
            {
                Exe = entry,
                ArgsTemplate = LaunchTemplateItem.Parse(
                    new JsonArray([.. pre.ArgsTemplate.Select(arg => (JsonNode)JsonValue.Create(arg)!) ])),
                CacheEnvKeys = cacheKeys.Count > 0
                    ? cacheKeys
                    : prefix.Length > 0 ? [$"{prefix}_CACHE_DIR"] : [],
                SupportsMode = pre.Mode == "preload",
                SupportsJobs = pre.ArgsTemplate.Contains("{jobs}"),
                Notes = pre.Note,
            };
        }

        profile.Commands = (grammar.Subcommand is { Length: > 0 } sub ? new List<string> { sub } : new List<string>())
            .Concat(grammar.Commands.Select(command => command.Name))
            .ToList();

        // ---- confidence ---------------------------------------------------
        int score = 0;
        if (hasExeArg)
            score += 45;
        else if (hasDirArg)
            score += 35;
        else if (guiOnly && env.Count > 0)
            score += 25;
        if (grammar.Ok)
            score += 20;
        if (prefix.Length > 0)
            score += 15;
        if (cacheKeys.Count > 0)
            score += 10;
        if (subGrammars.Count > 0)
            score += 10;
        if (plan is not null && RunWords.IsMatch(plan.Command))
            score += 10;
        profile.Confidence = Math.Min(100, score) / 100.0;
        if (profile.Reason.Length == 0)
            profile.Reason = profile.Confidence >= 0.7 ? "信号充分" : "信号不足，建议人工确认";
        return profile;
    }

    private static string BuildNotes(LaunchShape? plan, string entry, string prefix, bool guiOnly,
        Dictionary<string, string> env, List<string> cacheKeys, Dictionary<string, string> envParams)
    {
        var bits = new List<string>();
        if (plan is not null && plan.Command.Length > 0)
            bits.Add($"子命令 {plan.Command}");
        if (plan is not null && plan.Args.Contains("{gameExe}"))
            bits.Add("主程序走命令行位置参数");
        if (guiOnly)
            bits.Add("没有命令行，只靠环境变量启动");
        if (prefix.Length > 0)
            bits.Add($"环境变量前缀 {prefix}");
        if (cacheKeys.Count > 0)
            bits.Add($"缓存变量 {string.Join('/', cacheKeys)}");
        if (envParams.Count > 0)
            bits.Add($"画面参数映射 {envParams.Count} 项");
        return bits.Count > 0 ? string.Join('；', bits) : $"入口 {entry}";
    }

    // ── merging a profile into an adapter ─────────────────────────────────
    /// <summary>
    /// Is the argv the manifest declares actually understood by this build?
    ///
    /// The victory forks are the reason this exists: newer builds gained a `play`
    /// subcommand, so the manifest templates them all with `play &lt;exe&gt;`. An
    /// older clone still only has `run`, and answers `play` with exit code 2 —
    /// "error: unrecognized subcommand 'play'".
    ///
    /// Returns null when the argv is fine or when we cannot tell (no grammar, or
    /// the program takes no subcommand at all), otherwise a short reason.
    /// </summary>
    internal static string? ValidateArgsTemplate(List<string> argsTemplate, LaunchProfile? profile)
    {
        if (argsTemplate.Count == 0 || profile is null)
            return null;
        string first = argsTemplate[0];
        if (!Regex.IsMatch(first, @"^[a-z][\w-]*$"))
            return null; // starts with a flag or a path

        var known = profile.Commands
            .Select(command => command.ToLowerInvariant())
            .Where(command => command.Length > 0)
            .ToList();
        if (known.Count == 0)
            return null; // no subcommands at all: nothing to contradict
        if (known.Contains(first.ToLowerInvariant()))
            return null;
        return $"该版本没有 `{first}` 子命令（只有 {string.Join('、', known.Take(6))}{(known.Count > 6 ? "…" : string.Empty)}）";
    }

    /// <summary>
    /// Fill an adapter's gaps with a detected profile. Declared values always win —
    /// the profile only supplies what the manifest left empty, so a curated entry
    /// never regresses because a probe guessed differently.
    /// </summary>
    internal static LauncherAdapter? EffectiveAdapter(LauncherAdapter? adapter, LaunchProfile? profile)
    {
        if (adapter?.Launch is null || profile?.Launch is null)
            return adapter;

        var launch = adapter.Launch;
        var detected = profile.Launch;

        // A verified contract was copied off a machine where this port actually ran.
        // It is not a guess, so a probe taken on someone else's PC must not
        // "correct" it back into one. A manual pin still wins.
        if (launch.Verified && !profile.Manual)
            return adapter;

        // A declared argv wins — unless this build demonstrably does not understand
        // it. Then the probed shape takes over, which is what turns `play` into
        // `run` on the older forks without touching the manifest.
        var declaredArgs = launch.ArgsTemplate
            .Where(item => item.Literal is not null)
            .Select(item => item.Literal!)
            .ToList();
        string? invalid = ValidateArgsTemplate(declaredArgs, profile);

        // A probed entry point that is a wrapper script is authoritative: the script
        // exists precisely because the binary cannot be started on its own.
        bool detectedIsScript = Regex.IsMatch(detected.Exe.Length > 0 ? detected.Exe : profile.Entry,
            "\\.(cmd|bat|ps1)$", RegexOptions.IgnoreCase);
        bool useDeclared = !profile.Manual && declaredArgs.Count > 0 && invalid is null && !detectedIsScript;

        // An argv shape belongs to the program that printed the help page. When the
        // probe followed a wrapper, taking the probed args while keeping the
        // declared exe would hand one program's command line to another.
        string detectedExe = detected.Exe.Length > 0 ? detected.Exe : profile.Entry;
        string declaredExe = launch.Exe;
        bool exeDiffers = detectedExe.Length > 0 && declaredExe.Length > 0 &&
                          !string.Equals(detectedExe, declaredExe, StringComparison.OrdinalIgnoreCase);
        string exe = useDeclared
            ? declaredExe.Length > 0 ? declaredExe : detectedExe
            : exeDiffers || declaredExe.Length == 0 ? detectedExe : declaredExe;

        var envParams = launch.EnvParams;
        if (envParams.Count == 0)
        {
            // Picture knobs arrive one of two ways: as argv switches (VIctory
            // family) or as environment variables (leonida). When the argv already
            // carries them, repeating them as env would be a second, possibly
            // conflicting, source of truth.
            var chosenArgs = useDeclared ? declaredArgs : detected.ArgsTemplate
                .Where(item => item.Literal is not null).Select(item => item.Literal!).ToList();
            string joined = string.Join(' ', chosenArgs);
            bool argvCarriesPicture = Regex.IsMatch(joined,
                "\\{res|\\{dlss|\\{framegen|\\{fps\\}|--res|--dlss|--framegen|--fps");
            envParams = argvCarriesPicture ? new Dictionary<string, string>(StringComparer.Ordinal) : detected.EnvParams;
        }

        string notes = launch.Notes.Length > 0 ? launch.Notes : detected.Notes;
        if (invalid is not null && !useDeclared && detected.ArgsTemplate.Count > 0)
        {
            var probed = detected.ArgsTemplate
                .Where(item => item.Literal is not null).Select(item => item.Literal!).ToList();
            notes = $"{invalid}，已改用探测到的启动方式：{string.Join(' ', probed)}";
        }

        var mergedLaunch = new AdapterLaunch
        {
            Exe = exe,
            ArgsTemplate = useDeclared ? launch.ArgsTemplate : detected.ArgsTemplate,
            AlwaysArgs = launch.AlwaysArgs.Count > 0 ? launch.AlwaysArgs : detected.AlwaysArgs,
            SupportsSet = launch.SupportsSet,
            GuiOnly = declaredArgs.Count > 0 ? launch.GuiOnly : detected.GuiOnly,
            CacheEnvKeys = launch.CacheEnvKeys.Count > 0 ? launch.CacheEnvKeys : detected.CacheEnvKeys,
            EnvParams = envParams,
            SeriesArgs = launch.SeriesArgs.Count > 0 ? launch.SeriesArgs : detected.SeriesArgs,
            Env = launch.Env,
            Verified = launch.Verified,
            Notes = notes,
        };

        var env = new Dictionary<string, string>(profile.Env, StringComparer.Ordinal);
        foreach (var (key, value) in adapter.Env)
            env[key] = value;

        var preload = adapter.Preload ?? profile.Preload;

        return new LauncherAdapter
        {
            Repo = adapter.Repo,
            Id = adapter.Id,
            Title = adapter.Title,
            Family = adapter.Family,
            FamilyLabel = adapter.FamilyLabel,
            Deployable = adapter.Deployable,
            Buildable = adapter.Buildable,
            SkipReason = adapter.SkipReason,
            Url = adapter.Url,
            Logo = adapter.Logo,
            Status = adapter.Status,
            StatusLabel = adapter.StatusLabel,
            Stars = adapter.Stars,
            Summary = adapter.Summary,
            Confidence = adapter.Confidence,
            Tags = adapter.Tags,
            Release = adapter.Release,
            Deploy = adapter.Deploy,
            Launch = mergedLaunch,
            Preload = preload,
            Params = adapter.Params,
            Env = env,
            Clone = adapter.Clone,
            BuildOverrides = adapter.BuildOverrides,
        };
    }
}

/// <summary>Cached launch profiles, keyed by repo.</summary>
internal sealed class LauncherProfileStore
{
    private readonly object _gate = new();
    private readonly string _file;
    private JsonObject _data = new() { ["version"] = LaunchProfile.CurrentVersion, ["profiles"] = new JsonObject() };

    internal LauncherProfileStore(string? file = null)
    {
        _file = file ?? Path.Combine(LauncherPaths.DataDir, "profiles.json");
        Load();
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_file))
                    return;
                if (JsonNode.Parse(File.ReadAllText(_file)) is not JsonObject parsed)
                    return;
                if (parsed["profiles"] is not JsonObject)
                    return;
                _data = parsed;
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                LauncherLog.Write("profile", $"启动配置缓存读取失败：{error.Message}");
            }
        }
    }

    private bool Save()
    {
        try
        {
            LauncherPaths.EnsureDir(Path.GetDirectoryName(_file) ?? LauncherPaths.DataDir);
            LauncherPaths.WriteAllTextAtomic(_file, _data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            LauncherLog.Write("profile", $"启动配置缓存写入失败：{error.Message}");
            return false;
        }
    }

    private static string Key(string repo) => (repo ?? string.Empty).ToLowerInvariant();

    internal LaunchProfile? Get(string repo)
    {
        lock (_gate)
        {
            var table = _data["profiles"] as JsonObject;
            if (table?[Key(repo)] is not JsonObject node)
                return null;
            try
            {
                return node.Deserialize<LaunchProfile>(JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    internal LaunchProfile Set(string repo, LaunchProfile profile)
    {
        lock (_gate)
        {
            if (_data["profiles"] is not JsonObject table)
            {
                table = new JsonObject();
                _data["profiles"] = table;
            }
            table[Key(repo)] = JsonSerializer.SerializeToNode(profile, JsonOptions);
            Save();
            return profile;
        }
    }

    internal void Remove(string repo)
    {
        lock (_gate)
        {
            if (_data["profiles"] is JsonObject table)
                table.Remove(Key(repo));
            Save();
        }
    }

    internal List<LaunchProfile> List()
    {
        lock (_gate)
        {
            if (_data["profiles"] is not JsonObject table)
                return [];
            var output = new List<LaunchProfile>();
            foreach (var (_, node) in table)
            {
                if (node is null)
                    continue;
                try
                {
                    var profile = node.Deserialize<LaunchProfile>(JsonOptions);
                    if (profile is not null)
                        output.Add(profile);
                }
                catch (JsonException)
                {
                }
            }
            return output;
        }
    }

    /// <summary>A cached profile is stale when the entry file changed size or vanished.</summary>
    internal bool IsFresh(string repo, string portDir)
    {
        var profile = Get(repo);
        if (profile is null || profile.Entry.Length == 0 || profile.PortDir.Length == 0)
            return false;
        // A profile produced by an older detector is not trustworthy: the parser
        // learned new shapes and its output would keep a port on a bad argv forever.
        if (profile.Version != LaunchProfile.CurrentVersion)
            return false;
        try
        {
            if (!string.Equals(Path.GetFullPath(profile.PortDir), Path.GetFullPath(portDir ?? string.Empty),
                    StringComparison.OrdinalIgnoreCase))
                return false;
            var info = new FileInfo(Path.GetFullPath(Path.Combine(profile.PortDir, profile.Entry.Replace('/', '\\'))));
            return info.Exists && info.Length > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
