using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// 崩溃脱敏诊断报告生成器：剥离个人路径与凭据，保留参数透传证据（命令行、环境变量、GPU 与尾部日志）。
/// </summary>
internal static class LauncherDiagnostics
{
    private static readonly Regex BearerTokenPattern = new(
        @"Bearer\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CliSecretPattern = new(
        @"(--?(?:token|secret|password|api[-_]?key)\s*[=:]\s*)(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KeyValueSecretPattern = new(
        @"((?:token|authorization|cookie)\s*[=:]\s*)([^\r\n;&]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string SanitizeText(
        string? text,
        string? gameDir = null,
        string? localAppData = null,
        string? userProfile = null,
        string? tempDir = null,
        string? userName = null)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        string result = text;

        var replacements = new List<(string Raw, string Token)>();
        void AddPath(string? path, string token)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            string trimmed = path.Trim().TrimEnd('\\', '/');
            if (trimmed.Length == 0)
                return;
            replacements.Add((trimmed, token));
            string slash = trimmed.Replace('\\', '/');
            if (!string.Equals(slash, trimmed, StringComparison.Ordinal))
                replacements.Add((slash, token));
        }

        AddPath(gameDir, "<GAME_DIR>");
        AddPath(localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "<LOCALAPPDATA>");
        AddPath(tempDir ?? Path.GetTempPath(), "<TEMP>");
        AddPath(userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<USER_PROFILE>");

        foreach (var (raw, token) in replacements
                     .OrderByDescending(pair => pair.Raw.Length)
                     .DistinctBy(pair => pair.Raw, StringComparer.OrdinalIgnoreCase))
        {
            result = result.Replace(raw, token, StringComparison.OrdinalIgnoreCase);
        }

        string effectiveUser = string.IsNullOrWhiteSpace(userName) ? Environment.UserName : userName.Trim();
        if (effectiveUser.Length >= 2)
        {
            result = result.Replace($"\\{effectiveUser}\\", "\\<USER>\\", StringComparison.OrdinalIgnoreCase);
            result = result.Replace($"/{effectiveUser}/", "/<USER>/", StringComparison.OrdinalIgnoreCase);
        }

        result = BearerTokenPattern.Replace(result, "Bearer <REDACTED>");
        result = CliSecretPattern.Replace(result, "$1<REDACTED>");
        result = KeyValueSecretPattern.Replace(result, "$1<REDACTED>");
        return result;
    }

    internal static string BuildCrashReport(
        string launcherVersion,
        string repo,
        string portVersion,
        int exitCode,
        string diagnosisSummary,
        string? exePath,
        IReadOnlyList<string>? args,
        IReadOnlyDictionary<string, string>? env,
        IReadOnlyList<string>? notes,
        string gpuSummary,
        IReadOnlyList<string>? recentLogLines,
        string? gameDir = null)
    {
        string Sanitize(string? value) => SanitizeText(value, gameDir);

        var sb = new StringBuilder();
        sb.AppendLine("=== Launcher VI Diagnostic Report ===");
        sb.AppendLine($"Time (UTC): {DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Launcher: {launcherVersion}");
        sb.AppendLine($"OS: {Environment.OSVersion}");
        sb.AppendLine($"GPU: {(string.IsNullOrWhiteSpace(gpuSummary) ? "Unknown" : gpuSummary)}");
        sb.AppendLine($"Repository: {(string.IsNullOrWhiteSpace(repo) ? "(none)" : repo)}");
        sb.AppendLine($"Port Version: {(string.IsNullOrWhiteSpace(portVersion) ? "(none)" : portVersion)}");
        sb.AppendLine($"Exit Code: 0x{exitCode:X8} ({exitCode.ToString(CultureInfo.InvariantCulture)})");
        sb.AppendLine();

        sb.AppendLine("[Diagnosis]");
        sb.AppendLine(Sanitize(diagnosisSummary));
        sb.AppendLine();

        sb.AppendLine("[Launch Command]");
        string exeDisplay = string.IsNullOrWhiteSpace(exePath) ? "(unknown)" : $"\"{Sanitize(exePath)}\"";
        string argsDisplay = args is { Count: > 0 }
            ? string.Join(' ', args.Select(arg => QuoteArg(Sanitize(arg))))
            : string.Empty;
        sb.AppendLine(argsDisplay.Length > 0 ? $"{exeDisplay} {argsDisplay}" : exeDisplay);
        sb.AppendLine();

        sb.AppendLine("[Launch Environment]");
        if (env is { Count: > 0 })
        {
            foreach (var pair in env.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"{pair.Key}={Sanitize(pair.Value)}");
        }
        else
        {
            sb.AppendLine("(none)");
        }
        sb.AppendLine();

        if (notes is { Count: > 0 })
        {
            sb.AppendLine("[Notes]");
            foreach (string note in notes)
                sb.AppendLine($"- {Sanitize(note)}");
            sb.AppendLine();
        }

        sb.AppendLine("[Recent Launcher Log]");
        if (recentLogLines is { Count: > 0 })
        {
            foreach (string line in recentLogLines.TakeLast(50))
                sb.AppendLine(Sanitize(line));
        }
        else
        {
            sb.AppendLine("(empty)");
        }

        return sb.ToString().TrimEnd();
    }

    private static string QuoteArg(string value) =>
        value.Length > 0 && !value.Any(char.IsWhiteSpace) ? value : $"\"{value}\"";
}
