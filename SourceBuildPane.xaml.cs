using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LauncherVI;

/// <summary>
/// Source build settings: the toolchain probe, the recipe that will be used for
/// the selected repository, the build options, and the build job itself.
/// </summary>
public sealed partial class SourceBuildPane : UserControl
{
    private Storyboard? _entranceStoryboard;

    private static readonly (string Key, string Value)[] SourceModes =
    [
        ("sourceBuildModeAuto", "auto"),
        ("sourceBuildModeGit", "git"),
        ("sourceBuildModeZip", "zip"),
    ];

    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    private LauncherJob? _job;
    private CancellationTokenSource? _cancellation;
    private ToolchainReport? _toolchain;

    public SourceBuildPane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _loc = text.Get;
        ToolchainTitle.Text = _loc("sourceBuildToolchainTitle");
        ToolchainHint.Text = _loc("sourceBuildToolchainHint");
        DetectButton.Content = _loc("sourceBuildDetect");
        RecipeTitle.Text = _loc("sourceBuildRecipeTitle");
        OptionsTitle.Text = _loc("sourceBuildOptionsTitle");
        OptionsHint.Text = _loc("sourceBuildOptionsHint");
        SourceLabel.Text = _loc("sourceBuildSourceLabel");
        JobsLabel.Text = _loc("sourceBuildJobsLabel");
        TargetLabel.Text = _loc("sourceBuildTargetLabel");
        TargetBrowseButton.Content = _loc("gameDirBrowse");
        RustflagsLabel.Text = _loc("sourceBuildRustflagsLabel");
        KeepSourceToggle.Header = _loc("sourceBuildKeepSource");
        AutoUpdateToggle.Header = _loc("sourceBuildAutoUpdate");
        RunTitle.Text = _loc("sourceBuildRunTitle");
        RunHint.Text = _loc("sourceBuildRunHint");
        BuildButton.Content = _loc("sourceBuildStart");
        CheckUpdateButton.Content = _loc("sourceBuildCheckUpdate");
        OpenTargetButton.Content = _loc("sourceBuildOpenTarget");
        LogExpander.Header = _loc("sourceBuildLog");
        FillSelectors();
        Refresh();
    }

    private void FillSelectors()
    {
        _loading = true;
        SourceSelector.Items.Clear();
        foreach (var (key, value) in SourceModes)
            SourceSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        _loading = false;
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [DetectButton, SourceSelector, JobsBox, TargetDirBox, TargetBrowseButton,
            RustflagsBox, KeepSourceToggle, AutoUpdateToggle, BuildButton, CheckUpdateButton, OpenTargetButton];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        var build = settings.Build;
        _loading = true;
        SelectByValue(SourceSelector, build.SourceMode);
        JobsBox.Value = build.Jobs;
        TargetDirBox.Text = build.TargetDir.Length > 0 ? build.TargetDir : LauncherBuild.DefaultTargetDir();
        RustflagsBox.Text = build.Rustflags;
        KeepSourceToggle.IsOn = build.KeepSource;
        AutoUpdateToggle.IsOn = build.AutoUpdate;
        _loading = false;
        UpdateRecipe();
        UpdateToolchainText();
        BuildStatus.Text = string.Empty;
        UpdateStatus.Text = string.Empty;
    }

    private static void SelectByValue(ComboBox selector, string value)
    {
        for (int index = 0; index < selector.Items.Count; index += 1)
        {
            if (selector.Items[index] is ComboBoxItem item && item.Tag is string tag
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                selector.SelectedIndex = index;
                return;
            }
        }
        selector.SelectedIndex = 0;
    }

    private void UpdateRecipe()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is null)
        {
            RecipeNameValue.Text = _loc("sourceBuildNoRepo");
            RecipeForkValue.Text = string.Empty;
            RecipeTargetValue.Text = string.Empty;
            BuildButton.IsEnabled = false;
            CheckUpdateButton.IsEnabled = false;
            return;
        }

        bool buildable = LauncherBuild.IsBuildable(adapter);
        var (recipe, exact) = LauncherBuild.RecipeFor(repo);
        RecipeNameValue.Text = recipe is null
            ? string.Format(_loc("sourceBuildNoRecipe"), repo)
            : string.Format(_loc(exact ? "sourceBuildRecipeExact" : "sourceBuildRecipeGuess"),
                recipe.Repo, recipe.Confidence);
        RecipeForkValue.Text = recipe is null
            ? string.Empty
            : string.Format(_loc("sourceBuildRecipeFork"), recipe.Upstream,
                recipe.IsVictoryFork ? _loc("sourceBuildForkYes") : _loc("sourceBuildForkNo"));
        RecipeTargetValue.Text = recipe is null ? string.Empty : string.Join(' ', recipe.Command);
        BuildButton.IsEnabled = buildable && recipe is not null && _job is null;
        CheckUpdateButton.IsEnabled = LauncherRuntime.InstalledFor(repo) is { IsBuilt: true } && _job is null;
    }

    private void UpdateToolchainText()
    {
        if (_toolchain is null)
        {
            ToolchainStatus.Text = _loc("sourceBuildToolchainUnknown");
            return;
        }
        var report = _toolchain;
        var lines = new List<string>
        {
            $"{_loc("sourceBuildRust")}: {(report.RustOk ? report.RustVersion : report.RustError)}",
            $"{_loc("sourceBuildMsvc")}: {(report.MsvcOk ? $"{report.MsvcYear} {report.MsvcEdition} {report.MsvcVersion}".Trim() : report.MsvcError)}",
            $"{_loc("sourceBuildSdk")}: {(report.SdkOk ? report.SdkVersion : report.SdkError)}",
            $"{_loc("sourceBuildGit")}: {(report.GitOk ? report.GitVersion : report.GitError)}",
        };
        if (!report.Ready && report.Missing.Count > 0)
            lines.Add(string.Format(_loc("sourceBuildToolchainMissing"), string.Join("、", report.Missing)));
        ToolchainStatus.Text = string.Join(Environment.NewLine, lines.Where(line => line.Length > 0));
        RebuildToolchainInstallers();
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (SourceSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Build.SourceMode = tag;
        LauncherRuntime.Save();
    }

    private void Jobs_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        LauncherRuntime.Settings.Build.Jobs = (int)Math.Clamp(args.NewValue, 0, 128);
        LauncherRuntime.Save();
    }

    private void TargetDir_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        string cleaned = (TargetDirBox.Text ?? string.Empty).Trim();
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                BuildStatus.Text = error.Message;
                return;
            }
        }
        LauncherRuntime.Settings.Build.TargetDir = cleaned;
        LauncherRuntime.Save();
        BuildStatus.Text = string.Empty;
    }

    private void Rustflags_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Build.Rustflags = (RustflagsBox.Text ?? string.Empty).Trim();
        LauncherRuntime.Save();
    }

    private void KeepSource_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Build.KeepSource = KeepSourceToggle.IsOn;
        LauncherRuntime.Save();
    }

    private void AutoUpdate_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Build.AutoUpdate = AutoUpdateToggle.IsOn;
        LauncherRuntime.Save();
    }

    private async void TargetBrowse_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
                return;
            TargetDirBox.Text = folder.Path;
            TargetDir_LostFocus(TargetDirBox, new RoutedEventArgs());
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            BuildStatus.Text = error.Message;
        }
    }

    private void OpenTarget_Click(object sender, RoutedEventArgs args)
    {
        string dir = LauncherRuntime.Settings.Build.TargetDir;
        if (dir.Length == 0)
            dir = LauncherBuild.DefaultTargetDir();
        try
        {
            LauncherPaths.EnsureDir(dir);
            LauncherPaths.RevealInExplorer(dir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            BuildStatus.Text = error.Message;
        }
    }

    private async void Detect_Click(object sender, RoutedEventArgs args)
    {
        DetectButton.IsEnabled = false;
        ToolchainStatus.Text = _loc("sourceBuildDetecting");
        try
        {
            _toolchain = await LauncherBuild.DetectToolchainAsync(CancellationToken.None).ConfigureAwait(true);
            UpdateToolchainText();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            ToolchainStatus.Text = error.Message;
        }
        finally
        {
            DetectButton.IsEnabled = true;
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is null)
            return;

        CheckUpdateButton.IsEnabled = false;
        UpdateStatus.Text = _loc("sourceBuildChecking");
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var report = await LauncherBuild.CheckBuildUpdateAsync(repo, installed, cancellation.Token).ConfigureAwait(true);
            UpdateStatus.Text = report.HasUpdate
                ? string.Format(_loc("sourceBuildUpdateAvailable"), report.Current, report.Latest, report.Date)
                : string.Format(_loc("sourceBuildUpToDate"), report.Current, report.Reason);
        }
        catch (OperationCanceledException)
        {
            UpdateStatus.Text = _loc("sourceBuildCheckTimeout");
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidOperationException
                                          or System.Text.Json.JsonException)
        {
            UpdateStatus.Text = error.Message;
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void Build_Click(object sender, RoutedEventArgs args)
    {
        if (_job is not null)
            return;

        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is null)
            return;

        _cancellation = new CancellationTokenSource();
        _job = LauncherRuntime.Jobs.Start("build", repo, repo);
        BuildButton.IsEnabled = false;
        CheckUpdateButton.IsEnabled = false;
        BuildProgress.Visibility = Visibility.Visible;
        BuildProgress.Value = 0;
        BuildStatus.Text = _loc("sourceBuildStarting");
        LogValue.Text = string.Empty;
        var logLines = new List<string>();

        var job = _job;
        job.Changed += changed => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_job, changed))
                return;
            var snapshot = changed.Snapshot();
            var progress = snapshot.Progress;
            BuildProgress.Value = Math.Clamp(progress.Percent, 0, 100);
            string detail = progress.Detail.Length > 0 ? progress.Detail : progress.Phase;
            BuildStatus.Text = detail.Length > 0 ? $"{progress.Percent}% · {detail}" : _loc("sourceBuildStarting");

            int last = snapshot.Logs.Count - 1;
            if (last >= 0 && snapshot.Logs[last].Text != (logLines.Count > 0 ? logLines[^1] : string.Empty))
            {
                logLines.Add(snapshot.Logs[last].Text);
                if (logLines.Count > 200)
                    logLines.RemoveRange(0, logLines.Count - 200);
                LogValue.Text = string.Join(Environment.NewLine, logLines);
            }
        });

        try
        {
            var outcome = await LauncherBuild.BuildPortAsync(job, adapter, _cancellation.Token).ConfigureAwait(true);
            if (ReferenceEquals(_job, job))
            {
                BuildStatus.Text = outcome.Ok
                    ? string.Format(_loc("sourceBuildDone"), outcome.Version, outcome.Port?.PortDir ?? string.Empty)
                    : outcome.Error;
                BuildProgress.Value = outcome.Ok ? 100 : 0;
            }
            if (outcome.Ok)
            {
                LauncherRuntime.Save();
                UpdateRecipe();
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_job, job))
                BuildStatus.Text = _loc("sourceBuildCancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(_job, job))
                BuildStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_job, job))
            {
                job.Finish();
                _job = null;
                _cancellation?.Dispose();
                _cancellation = null;
                BuildProgress.Visibility = Visibility.Collapsed;
                UpdateRecipe();
            }
        }
    }

    internal void CancelPendingBuild()
    {
        _cancellation?.Cancel();
    }

    internal void AnimateEntrance(bool reduceMotion)
    {
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }
}
