using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Process? _gameProcess;
    private CancellationTokenSource? _launchCancellation;
    private bool _launchInFlight;

    /// <summary>
    /// Point the repository selector at the current catalogue choice and render that
    /// project's icon, name and status on the shell button. The list itself lives in
    /// <see cref="LauncherRepositoryPickerPanel"/>, which draws the archive content.
    /// </summary>
    private void RefreshRepositoryList()
    {
        var settings = LauncherRuntime.Settings;
        string? priorId = RepositoryPicker.SelectedRepository;
        if (priorId is null && settings.Ui.SelectedRepo.Length > 0)
            priorId = settings.Ui.SelectedRepo;

        RepositoryPickerPanel.Load(priorId);
        string repo = RepositoryPickerPanel.SelectedRepo;
        RepositoryPicker.ShowSelection(repo, string.Empty, string.Empty, string.Empty, _text.Get("repository"));

        if (repo.Length > 0)
        {
            var project = LauncherRuntime.Catalog.Find(repo);
            RepositoryPicker.ShowSelection(repo,
                project?.Title ?? repo,
                DescribeRepositoryStatus(repo),
                project?.IconPath ?? string.Empty,
                _text.Get("repository"));
        }

        UpdateLaunchHint();
    }

    private string DescribeRepositoryStatus(string repo)
    {
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is not null)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), installed.Version);

        var project = LauncherRuntime.Catalog.Find(repo);
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (project is { Deployable: true })
            return project.Stars > 0
                ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowAvailable"), project.Stars)
                : _text.Get("repositoryRowAvailableNoStars");
        if (adapter is not null && LauncherBuild.IsBuildable(adapter))
            return _text.Get("repositoryRowBuildOnly");
        return _text.Get("repositoryRowUnavailable");
    }

    private string? SelectedRepository => RepositoryPicker.SelectedRepository;

    /// <summary>
    /// Real launch: resolve the port, optionally precompile, start the process with
    /// an explicit argv array and environment, then report how it exited.
    /// </summary>
    private async Task LaunchSelectedAsync()
    {
        if (_launchInFlight || _closed)
            return;
        if (SelectedRepository is not { Length: > 0 } repo)
        {
            SetLaunchHint(_text.Get("chooseRepository"));
            return;
        }

        var settings = LauncherRuntime.Settings;
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is null)
        {
            SetLaunchHint(_text.Get("launchNoAdapter"));
            return;
        }

        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is null)
        {
            SetLaunchHint(_text.Get("launchNotDeployed"));
            return;
        }

        if (settings.Launch.SingleInstance && _gameProcess is { HasExited: false })
        {
            SetLaunchHint(_text.Get("launchAlreadyRunning"));
            return;
        }

        string gameExe = LauncherRuntime.GameExePath();
        string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
        _launchInFlight = true;
        _seriesSRetryAttempted = false;
        _launchCancellation = new CancellationTokenSource();
        CancellationToken token = _launchCancellation.Token;
        await BeginGameLaunchLoadingAsync();

        var job = LauncherRuntime.Jobs.Start("launch", repo, repo);
        try
        {
            if (settings.Precompile.OnLaunch)
            {
                SetGameLaunchLoadingStatus(_text.Get("launchPrecompiling"), 0);
                var support = LauncherPrecompile.Support(adapter);
                if (support.Supported)
                {
                    var (ok, error, _) = await LauncherPrecompile.RunAsync(job, adapter, settings, installed, gameExe, token);
                    if (!ok && error.Length > 0)
                    {
                        job.Log("warn", error);
                        SetGameLaunchLoadingStatus(error, 100);
                    }
                }
                settings.Stats.LastPrecompileAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                LauncherRuntime.Save();
            }

            token.ThrowIfCancellationRequested();
            SetGameLaunchLoadingStatus(_text.Get("launchStarting"), 100);

            // Settings are shared by every port, but each port declares its own accepted
            // values. Fix anything the selected adapter would reject before building the
            // command line, otherwise the port exits immediately with a usage error and
            // the game never starts.
            var corrected = LauncherLaunch.ReconcileParams(adapter, settings.Params);
            if (corrected.Count > 0)
            {
                job.Log("warn", $"参数已按 {adapter.Repo} 的取值修正：{string.Join("；", corrected)}");
                LauncherRuntime.Save();
            }

            var plan = LauncherLaunch.BuildLaunch(adapter, settings, installed, gameExe, cacheDir);
            if (plan.Exe.Length == 0 || !File.Exists(plan.Exe))
            {
                await ReturnFromLaunchLoadingAsync();
                ShowLauncherNotice(_text.Get("launchFailedTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("launchMissingExeFormat"), installed.PortDir));
                return;
            }

            // Capture the port's output so a refusal ("invalid value for --res", a missing
            // DLL) shows up in the console and the log instead of vanishing.
            var gameJob = job;
            _gameProcess = LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir, plan.Env,
                line => gameJob.Log(line));
            settings.Stats.Launches++;
            settings.Stats.LastLaunchAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
            LauncherRuntime.Save();
            job.SetProgress(100, "started", plan.Exe);
            job.Finish();

            await ReturnFromLaunchLoadingAsync();
            SetLaunchHint(_text.Get("launchRunning"));
            _ = WatchGameExitAsync(_gameProcess, plan, repo);
        }
        catch (OperationCanceledException)
        {
            await ReturnFromLaunchLoadingAsync();
            SetLaunchHint(_text.Get("launchCancelled"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or System.ComponentModel.Win32Exception)
        {
            job.Finish(LauncherJobState.Failed, null, error.Message);
            await ReturnFromLaunchLoadingAsync();
            ShowLauncherNotice(_text.Get("launchFailedTitle"), error.Message);
        }
        finally
        {
            _launchInFlight = false;
            _launchCancellation?.Dispose();
            _launchCancellation = null;
        }
    }

    /// <summary>Wait for the game to exit, then explain the exit code when it is not 0.</summary>
    private async Task WatchGameExitAsync(Process process, LaunchPlan plan, string repo)
    {
        int code;
        try
        {
            await process.WaitForExitAsync(_lifetime.Token);
            // Read the exit code before disposing: Process throws
            // "No process is associated with this object" once it has been disposed.
            code = process.ExitCode;
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
        {
            return;
        }
        finally
        {
            process.Dispose();
            if (ReferenceEquals(_gameProcess, process))
                _gameProcess = null;
        }

        if (_closed)
            return;

        var diagnosis = LauncherLaunch.DescribeExitCode(code);
        if (code == 0)
        {
            SetLaunchHint(null);
            return;
        }

        // A startup crash on a Series S-capable port gets one automatic relaunch
        // with the Series S profile before we bother the user with a dialog.
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is not null && ShouldRetryWithSeriesS(code, plan, adapter, repo))
        {
            await RetryWithSeriesSAsync(plan, adapter, repo);
            return;
        }

        var evidence = LauncherLaunch.ScanVictoryLog(DateTime.Now.AddMinutes(-30), plan.Workdir);
        string detail = $"{diagnosis.Title} (0x{code:X8})";
        if (diagnosis.Hint.Length > 0)
            detail += $"\n{diagnosis.Hint}";
        if (evidence is { Error.Length: > 0 } found)
            detail += $"\n{found.Name}: {found.Error}";
        if (plan.Notes.Count > 0)
            detail += "\n" + string.Join("\n", plan.Notes);
        ShowLauncherNotice(_text.Get("launchExitTitle"), detail);
        SetLaunchHint(null);
    }

    /// <summary>Cancel a launch that is still in its precompile/startup phase.</summary>
    private void CancelPendingLaunch()
    {
        _launchCancellation?.Cancel();
    }

    private void UpdateLaunchAvailability()
    {
        if (LaunchLabel is null)
            return;
        bool ready = SelectedRepository is { Length: > 0 } repo && LauncherRuntime.InstalledFor(repo) is not null;
        LaunchLabel.Text = _text.Get(ready ? "launch" : "launchDeployFirst");
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
    }
}
