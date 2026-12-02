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
/// Precompile settings: run the shader/pipeline warm-up the selected port ships,
/// choose the cache layout, and watch the job it starts.
/// </summary>
public sealed partial class PrecompilePane : UserControl
{
    private Storyboard? _entranceStoryboard;

    private static readonly (string Key, string Value)[] Modes =
    [
        ("precompileModeAuto", "auto"),
        ("precompileModeFull", "full"),
        ("precompileModeFast", "fast"),
    ];

    private static readonly (string Key, string Value)[] CacheModes =
    [
        ("precompileCacheShared", "shared"),
        ("precompileCachePerPort", "perPort"),
    ];

    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    private LauncherJob? _job;
    private CancellationTokenSource? _cancellation;
    // 缓存目录统计的代际号：每次刷新自增，过期的后台结果据此丢弃。
    private int _cacheSizeGeneration;

    public PrecompilePane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => CancelPendingCacheSize();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _loc = text.Get;
        ModeTitle.Text = _loc("precompileModeTitle");
        ModeHint.Text = _loc("precompileModeHint");
        ModeLabel.Text = _loc("precompileModeLabel");
        JobsLabel.Text = _loc("precompileJobsLabel");
        CacheTitle.Text = _loc("precompileCacheTitle");
        CacheHint.Text = _loc("precompileCacheHint");
        CacheModeLabel.Text = _loc("precompileCacheModeLabel");
        CacheBrowseButton.Content = _loc("gameDirBrowse");
        ClearToggle.Header = _loc("precompileClearOnVersion");
        RunTitle.Text = _loc("precompileRunTitle");
        RunHint.Text = _loc("precompileRunHint");
        RunButton.Content = _loc("precompileRun");
        ClearButton.Content = _loc("precompileClearCache");
        ArgsTitle.Text = _loc("precompileArgsTitle");
        ArgsHint.Text = _loc("precompileArgsHint");
        FillSelectors();
        Refresh();
    }

    private void FillSelectors()
    {
        _loading = true;
        ModeSelector.Items.Clear();
        foreach (var (key, value) in Modes)
            ModeSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        CacheModeSelector.Items.Clear();
        foreach (var (key, value) in CacheModes)
            CacheModeSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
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
        Control[] stops = [OnLaunchToggle, ModeSelector, JobsBox, CacheModeSelector, CacheDirBox,
            CacheBrowseButton, ClearToggle, RunButton, ClearButton, ArgsBox];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        var precompile = settings.Precompile;
        _loading = true;
        OnLaunchToggle.IsOn = precompile.OnLaunch;
        SelectByValue(ModeSelector, precompile.Mode);
        JobsBox.Value = precompile.Jobs;
        SelectByValue(CacheModeSelector, precompile.CacheMode);
        CacheDirBox.Text = precompile.CacheDir;
        ClearToggle.IsOn = precompile.ClearOnVersionChange;
        ArgsBox.Text = string.Join(Environment.NewLine, precompile.ExtraArgs);
        _loading = false;
        UpdateCacheSize();
        UpdateSupport();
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

    /// <summary>
    /// 刷新缓存目录与占用大小。
    /// UI 线程上只做零 IO 的赋值（先显示目录路径），目录遍历放到后台线程，
    /// 否则切到本页时会同步递归遍历最多 20 万个文件，卡住界面约 1 秒。
    /// </summary>
    private void UpdateCacheSize()
    {
        string dir = LauncherPrecompile.ResolveCacheDir(LauncherRuntime.Settings);
        int generation = ++_cacheSizeGeneration;
        // 统计期间先只显示路径，避免把上一次的大小留在界面上误导用户。
        CacheSizeValue.Text = $"{dir} · …";
        // 控件还没进可视树（启动阶段 ApplyLocalization 就会调到这里）时不启动遍历：
        // Loaded 之后还会再 Refresh 一次，那时才真正统计，避免启动时白跑一遍磁盘。
        if (!IsLoaded)
            return;
        _ = MeasureCacheSizeAsync(dir, generation);
    }

    private async Task MeasureCacheSizeAsync(string dir, int generation)
    {
        long bytes;
        try
        {
            // DirSize 是同步递归遍历，必须离开 UI 线程执行。
            bytes = await Task.Run(() => Directory.Exists(dir) ? LauncherPaths.DirSize(dir) : 0)
                .ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _cacheSizeGeneration)
                CacheSizeValue.Text = dir;
            return;
        }

        // 页面已切走、控件已卸载（Unloaded 会自增代次）或又发起了新的统计时，丢弃这次结果。
        if (generation != _cacheSizeGeneration)
            return;
        CacheSizeValue.Text = $"{dir} · {LauncherPaths.FormatBytes(bytes)}";
    }

    /// <summary>丢弃尚未完成的缓存统计结果（切页 / 卸载时调用）。</summary>
    private void CancelPendingCacheSize() => _cacheSizeGeneration++;

    private void UpdateSupport()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is null)
        {
            SupportStatus.Text = _loc("precompileNoRepo");
            RunButton.IsEnabled = false;
            ClearButton.IsEnabled = false;
            return;
        }

        var (supported, reason) = LauncherPrecompile.Support(adapter);
        SupportStatus.Text = supported ? string.Format(_loc("precompileSupported"), repo) : reason;
        bool installed = LauncherRuntime.InstalledFor(repo) is not null;
        RunButton.IsEnabled = supported && installed && _job is null;
        ClearButton.IsEnabled = Directory.Exists(LauncherPrecompile.ResolveCacheDir(settings));
    }

    private void OnLaunch_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.OnLaunch = OnLaunchToggle.IsOn;
        LauncherRuntime.Save();
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (ModeSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Precompile.Mode = tag;
        LauncherRuntime.Save();
    }

    private void CacheMode_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (CacheModeSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Precompile.CacheMode = tag;
        LauncherRuntime.Save();
        UpdateCacheSize();
        UpdateSupport();
    }

    private void Jobs_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        LauncherRuntime.Settings.Precompile.Jobs = (int)Math.Clamp(args.NewValue, 0, 128);
        LauncherRuntime.Save();
    }

    private void Clear_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.ClearOnVersionChange = ClearToggle.IsOn;
        LauncherRuntime.Save();
    }

    private void CacheDir_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        string cleaned = (CacheDirBox.Text ?? string.Empty).Trim();
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                RunStatus.Text = error.Message;
                return;
            }
        }
        LauncherRuntime.Settings.Precompile.CacheDir = cleaned;
        LauncherRuntime.Save();
        RunStatus.Text = string.Empty;
        UpdateCacheSize();
    }

    private async void CacheBrowse_Click(object sender, RoutedEventArgs args)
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
            CacheDirBox.Text = folder.Path;
            CacheDir_LostFocus(CacheDirBox, new RoutedEventArgs());
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            RunStatus.Text = error.Message;
        }
    }

    private void Args_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.ExtraArgs = (ArgsBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        LauncherRuntime.Save();
    }

    private void Clear_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo.Length == 0)
            return;
        try
        {
            LauncherPrecompile.ClearCache(settings, repo);
            RunStatus.Text = _loc("precompileCleared");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RunStatus.Text = error.Message;
        }
        UpdateCacheSize();
        UpdateSupport();
    }

    private async void Run_Click(object sender, RoutedEventArgs args)
    {
        if (_job is not null)
            return;

        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var adapter = LauncherRuntime.AdapterFor(repo);
        var installed = LauncherRuntime.InstalledFor(repo);
        if (adapter is null || installed is null)
            return;

        _cancellation = new CancellationTokenSource();
        _job = LauncherRuntime.Jobs.Start("precompile", repo);
        RunButton.IsEnabled = false;
        RunProgress.Visibility = Visibility.Visible;
        RunProgress.Value = 0;
        RunStatus.Text = _loc("precompileRunning");

        var job = _job;
        job.Changed += changed => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_job, changed))
                return;
            var progress = changed.Snapshot().Progress;
            RunProgress.Value = Math.Clamp(progress.Percent, 0, 100);
            string detail = progress.Detail.Length > 0 ? progress.Detail : progress.Phase;
            RunStatus.Text = detail.Length > 0 ? $"{progress.Percent}% · {detail}" : _loc("precompileRunning");
        });

        try
        {
            var (ok, error, cacheDir) = await LauncherPrecompile.RunAsync(job, adapter, settings, installed,
                LauncherRuntime.GameExePath(), _cancellation.Token).ConfigureAwait(true);
            if (ReferenceEquals(_job, job))
            {
                RunStatus.Text = ok ? string.Format(_loc("precompileDone"), cacheDir) : error;
                RunProgress.Value = ok ? 100 : 0;
            }
            if (ok)
            {
                settings.Stats.LastPrecompileAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                LauncherRuntime.Save();
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_job, job))
                RunStatus.Text = _loc("precompileCancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (ReferenceEquals(_job, job))
                RunStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_job, job))
            {
                job.Finish();
                _job = null;
                _cancellation?.Dispose();
                _cancellation = null;
                RunProgress.Visibility = Visibility.Collapsed;
                UpdateCacheSize();
                UpdateSupport();
            }
        }
    }

    internal void CancelPendingRun()
    {
        _cancellation?.Cancel();
        // 切走预编译页时，尚未完成的缓存统计也没有意义了。
        CancelPendingCacheSize();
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
