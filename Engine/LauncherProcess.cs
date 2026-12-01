using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace LauncherVI.Engine;

internal readonly record struct ProcessResult(int ExitCode, string Output, string Error)
{
    internal bool Ok => ExitCode == 0;
    internal string Combined => string.IsNullOrEmpty(Error) ? Output : $"{Output}{Environment.NewLine}{Error}";
}

/// <summary>
/// Process helpers shared by deploy, build, precompile and launch.
/// Arguments are always passed as an array (never a shell string), so a path with
/// spaces or quotes cannot turn into an injected command.
/// </summary>
internal static class LauncherProcess
{
    /// <param name="redirect">
    /// When false the child inherits the parent's handles and no stream encoding is set.
    /// Process.Start throws "StandardOutputEncoding is only supported when standard output
    /// is redirected" if an encoding is assigned while redirection is off, so the encoding
    /// must be omitted entirely rather than cleared afterwards.
    /// </param>
    internal static ProcessStartInfo StartInfo(string fileName, IEnumerable<string> arguments, string? workdir = null,
        IReadOnlyDictionary<string, string>? environment = null, bool redirect = true)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
        };
        if (redirect)
        {
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
        }
        if (!string.IsNullOrWhiteSpace(workdir))
            info.WorkingDirectory = workdir;
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                info.Environment[key] = value;
        }
        return info;
    }

    /// <summary>Run to completion with a timeout; captures stdout/stderr.</summary>
    internal static async Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments,
        TimeSpan timeout, string? workdir = null, CancellationToken cancellation = default,
        IReadOnlyDictionary<string, string>? environment = null, Action<string>? onLine = null)
    {
        try
        {
            using var process = new Process { StartInfo = StartInfo(fileName, arguments, workdir, environment) };
            var output = new StringBuilder();
            var error = new StringBuilder();
            var gate = new object();

            void Append(StringBuilder target, string? line)
            {
                if (line is null)
                    return;
                lock (gate)
                    target.AppendLine(line);
                onLine?.Invoke(line);
            }

            process.OutputDataReceived += (_, args) => Append(output, args.Data);
            process.ErrorDataReceived += (_, args) => Append(error, args.Data);

            if (!process.Start())
                return new ProcessResult(-1, string.Empty, "无法启动进程");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            attempt.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LauncherJob.KillTree(process);
                return new ProcessResult(-1, output.ToString(), error.ToString() + "（进程超时或已取消）");
            }

            process.WaitForExit();
            return new ProcessResult(process.ExitCode, output.ToString(), error.ToString());
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException
                                              or PlatformNotSupportedException)
        {
            return new ProcessResult(-1, string.Empty, exception.Message);
        }
    }

    internal static string? ResolveOnPath(string fileName)
    {
        if (Path.IsPathFullyQualified(fileName))
            return File.Exists(fileName) ? fileName : null;

        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable))
            return null;

        string[] extensions = [string.Empty, ".exe", ".cmd", ".bat", ".ps1"];
        foreach (string raw in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string directory = raw.Trim().Trim('"');
            if (directory.Length == 0)
                continue;
            foreach (string extension in extensions)
            {
                try
                {
                    string candidate = Path.Combine(directory, fileName + extension);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch (ArgumentException)
                {
                }
            }
        }
        return null;
    }

    /// <summary>Locate a system tool such as tar.exe without trusting the working directory.</summary>
    internal static string? SystemTool(string name)
    {
        string? windows = Environment.GetEnvironmentVariable("SystemRoot");
        if (!string.IsNullOrWhiteSpace(windows))
        {
            string candidate = Path.Combine(windows, "System32", name);
            if (File.Exists(candidate))
                return candidate;
        }
        return ResolveOnPath(name);
    }

    internal static string Version(string fileName, IEnumerable<string> arguments, TimeSpan? timeout = null)
    {
        try
        {
            using var process = new Process { StartInfo = StartInfo(fileName, arguments) };
            if (!process.Start())
                return string.Empty;
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            if (!process.WaitForExit((int)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds))
            {
                LauncherJob.KillTree(process);
                return string.Empty;
            }
            string first = FirstLine(output.Length > 0 ? output : error);
            return first.Length > 160 ? first[..160] : first;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    internal static string FirstLine(string text)
    {
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }
        return string.Empty;
    }

    internal static string Describe(int exitCode)
    {
        if (exitCode == 0)
            return "正常退出";
        if (exitCode < 0)
            return "进程被终止";
        return string.Create(CultureInfo.InvariantCulture, $"退出码 {exitCode}");
    }
}
