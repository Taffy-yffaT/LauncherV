using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
namespace LauncherVI.Prereq;

/// <summary>Checks and installs system dependencies not bundled with the self-contained app, such as VC++ runtime.</summary>
internal static class Program
{
    private const string VcRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe";
    private static readonly StringBuilder Log = new();

    private static async Task<int> Main(string[] args)
    {
        bool quiet = args.Any(argument => argument.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
        // 只体检不安装：安装器在补完之后用它复核，补不上就明确告诉用户，
        // 而不是让他装完启动、再被 WinAppSDK 的弹窗拦一次。
        bool checkOnly = args.Any(argument => argument.Equals("--check", StringComparison.OrdinalIgnoreCase));
        var missing = new List<string>();

        if (!HasVcRuntime())
            missing.Add("vc");

        Write($"缺失组件：{(missing.Count == 0 ? "无" : string.Join(", ", missing))}");
        if (checkOnly || missing.Count == 0)
        {
            Flush(quiet);
            return missing.Count == 0 ? 0 : 1;
        }

        string work = Path.Combine(Path.GetTempPath(), "launcher-vi-prereq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        int failures = 0;
        try
        {
            if (missing.Contains("vc"))
                failures += await EnsureAsync(VcRedistUrl, Path.Combine(work, "vc_redist.x64.exe"),
                    "/install /quiet /norestart", "VC++ 2015-2022 运行库", quiet).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Log.AppendLine("异常：" + error);
            if (!quiet)
                Console.Error.WriteLine(error.Message);
            failures++;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                    Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清不掉不影响结果。
            }
        }

        Write(failures == 0 ? "运行库补齐完成" : $"有 {failures} 项没装上");
        Flush(quiet);
        return failures == 0 ? 0 : 1;
    }

    private static async Task<int> EnsureAsync(string url, string path, string arguments, string name, bool quiet)
    {
        if (!quiet)
            Console.WriteLine($"正在下载 {name}…");
        Write("下载 " + url);

        try
        {
            await DownloadAsync(url, path).ConfigureAwait(false);
            (int exitCode, string output) = await InstallAsync(path, arguments).ConfigureAwait(false);
            Write($"安装 {name}：退出码 {exitCode}");
            // Microsoft redistributables may ask for a restart after successful installation.
            if (exitCode is 0 or 3010)
                return 0;
            Write($"{name} 安装失败：{output}");
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException
                                      or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Write($"{name} 自动补装失败：{error.Message}。手动下载：{url}");
        }
        return 1;
    }

    private static bool HasVcRuntime()
    {
        const string key = @"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64";
        try
        {
            using var opened = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key);
            return opened?.GetValue("Installed") is int installed && installed == 1;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException
                                          or IOException)
        {
            return true;
        }
    }

    private static void Write(string line)
    {
        Log.AppendLine($"{DateTime.Now:HH:mm:ss} {line}");
    }

    /// <summary>把结果写到 %LOCALAPPDATA%\LauncherVI\prereq.log —— 装机失败时才有据可查。</summary>
    private static void Flush(bool quiet)
    {
        if (!quiet)
            Console.WriteLine(Log.ToString());
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LauncherVI");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "prereq.log"), Log.ToString() + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 写不出日志不影响安装。
        }
    }

    private static async Task DownloadAsync(string url, string targetPath)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherVI.Prereq/0.1");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var target = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await source.CopyToAsync(target, timeout.Token).ConfigureAwait(false);
    }

    private static async Task<(int ExitCode, string Output)> InstallAsync(string installerPath, string arguments)
    {
        var start = new ProcessStartInfo(installerPath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装程序。");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        string text = (await output.ConfigureAwait(false)) + (await error.ConfigureAwait(false));
        return (process.ExitCode, text.Length > 2000 ? text[^2000..] : text);
    }
}
