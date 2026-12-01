using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;

namespace LauncherVI;

/// <summary>
/// Series S retry. Some ports crash on startup when they cannot find the Series S
/// profile the console expects. The source launcher watches for that crash and
/// relaunches once with the Series S flags; this mirrors it.
/// </summary>
public sealed partial class MainWindow
{
    private bool _seriesSRetryAttempted;

    /// <summary>Should this crash trigger a Series S relaunch?</summary>
    private bool ShouldRetryWithSeriesS(int exitCode, LaunchPlan plan, LauncherAdapter adapter, string repo)
    {
        if (_seriesSRetryAttempted || _closed || _gameProcess is not null)
            return false;
        if (!LauncherLaunch.SupportsSeriesS(adapter))
            return false;
        if (LauncherLaunch.HasSeriesS(plan.Args, adapter))
            return false;

        // Only the classic startup-crash codes are worth a retry; a clean exit or a
        // user cancellation must never relaunch the game behind their back.
        var diagnosis = LauncherLaunch.DescribeExitCode(exitCode);
        if (!diagnosis.IsCrash && exitCode != 1 && exitCode != -1)
            return false;

        // A fatal engine error in the log means the port is broken, not misconfigured.
        var evidence = LauncherLaunch.ScanVictoryLog(DateTime.Now.AddMinutes(-30), plan.Workdir);
        if (evidence is { Error.Length: > 0 })
            return false;

        var settings = LauncherRuntime.Settings;
        return settings.Launch.AutoRetrySeriesS && repo.Length > 0;
    }

    private async Task RetryWithSeriesSAsync(LaunchPlan plan, LauncherAdapter adapter, string repo)
    {
        _seriesSRetryAttempted = true;
        var args = LauncherLaunch.WithSeriesS(plan.Args, adapter);
        var retry = new LaunchPlan
        {
            Exe = plan.Exe,
            Args = args,
            Env = plan.Env,
            Context = plan.Context,
            Notes = plan.Notes,
            Workdir = plan.Workdir,
        };

        LauncherLog.Write("launch", $"Series S 重试：{repo} {LauncherLaunch.DescribeArgv(args)}");
        try
        {
            var process = LauncherExe.StartDetached(retry.Exe, retry.Args, retry.Workdir, retry.Env);
            _gameProcess = process;
            var settings = LauncherRuntime.Settings;
            settings.Stats.Launches++;
            settings.Stats.LastLaunchAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
            LauncherRuntime.Save();
            SetLaunchHint(_text.Get("launchSeriesSRetry"));
            _ = WatchGameExitAsync(process, retry, repo);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or System.ComponentModel.Win32Exception)
        {
            ShowLauncherNotice(_text.Get("launchFailedTitle"), error.Message);
            SetLaunchHint(null);
        }
        await Task.CompletedTask;
    }
}
