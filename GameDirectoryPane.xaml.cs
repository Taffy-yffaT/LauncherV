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
/// Game directory settings: point the launcher at the title, validate it, scan
/// the local drives for an existing copy, and choose where deployed ports live.
/// </summary>
public sealed partial class GameDirectoryPane : UserControl
{
    private Storyboard? _entranceStoryboard;

    private LauncherText? _text;
    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    private CancellationTokenSource? _scanCancellation;
    // 校验结果的代次号：切页 / 重新刷新时自增，过期的后台结果据此丢弃。
    private int _validationGeneration;

    public GameDirectoryPane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => _validationGeneration++;
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _loc = text.Get;
        DetectTitle.Text = _loc("gameDirDetectTitle");
        DetectHint.Text = _loc("gameDirDetectHint");
        BrowseButton.Content = _loc("gameDirBrowse");
        ScanButton.Content = _loc("gameDirScan");
        RevealButton.Content = _loc("gameDirReveal");
        ValidateTitle.Text = _loc("gameDirValidateTitle");
        ExeLabel.Text = _loc("gameDirExeLabel");
        TomlLabel.Text = _loc("gameDirTomlLabel");
        StorageTitle.Text = _loc("gameDirStorageTitle");
        StorageHint.Text = _loc("gameDirStorageHint");
        PortsBrowseButton.Content = _loc("gameDirBrowse");
        OpenDataButton.Content = _loc("gameDirOpenData");
        AutomationProperties.SetName(GameDirBox, DetectTitle.Text);
        AutomationProperties.SetName(PortsDirBox, StorageTitle.Text);
        AutomationProperties.SetName(BrowseButton, $"{DetectTitle.Text} · {BrowseButton.Content}");
        AutomationProperties.SetName(PortsBrowseButton, $"{StorageTitle.Text} · {PortsBrowseButton.Content}");
        Refresh();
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
        Control[] stops = [GameDirBox, BrowseButton, ScanButton, RevealButton, PortsDirBox, PortsBrowseButton, OpenDataButton];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        _loading = true;
        GameDirBox.Text = settings.GameDir;
        PortsDirBox.Text = settings.DeployRoot;
        DataDirValue.Text = LauncherPaths.DataDir;
        _loading = false;
        UpdateValidation();
        UpdateDetected();
    }

    private void UpdateValidation()
    {
        var settings = LauncherRuntime.Settings;
        string gameDir = settings.GameDir;
        int generation = ++_validationGeneration;
        // 目录存在性与可执行文件路径都是单次 File.Exists，很廉价，同步给出即时反馈。
        string exePath = LauncherRuntime.GameExePath();
        ExeValue.Text = exePath.Length > 0 ? exePath : _loc("gameDirExeUnset");
        RevealButton.IsEnabled = gameDir.Length > 0 && Directory.Exists(gameDir);

        if (gameDir.Length == 0)
        {
            TomlValue.Text = _loc("gameDirTomlUnset");
            ValidateStatus.Text = _loc("gameDirStatusUnset");
            return;
        }
        if (!Directory.Exists(gameDir))
        {
            TomlValue.Text = _loc("gameDirTomlUnset");
            ValidateStatus.Text = _loc("gameDirStatusMissing");
            return;
        }

        // 读取 victory.toml 与枚举游戏目录里的 *.exe 是真正的同步磁盘 IO，
        // 放到后台线程执行，避免切页时卡住 UI。
        // 控件还没进可视树（启动阶段 ApplyLocalization 就会调到这里）时不启动校验：
        // Loaded 之后还会再 Refresh 一次，那时才真正读盘。
        if (!IsLoaded)
        {
            TomlValue.Text = _loc("gameDirTomlUnset");
            return;
        }
        _ = ValidateGameDirAsync(gameDir, generation);
    }

    private async Task ValidateGameDirAsync(string gameDir, int generation)
    {
        (string Toml, bool Ok, string Error, string Exe) result;
        try
        {
            result = await Task.Run(() =>
            {
                string toml = LauncherScan.ReadVictoryToml(gameDir);
                var (ok, error, exe) = LauncherScan.ValidateGameDir(gameDir);
                return (toml, ok, error, exe);
            }).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation == _validationGeneration)
                ValidateStatus.Text = error.Message;
            return;
        }

        // 页面已切走、控件已卸载（Unloaded 会自增代次）或又发起了新的校验时，丢弃这次结果。
        if (generation != _validationGeneration)
            return;
        TomlValue.Text = result.Toml.Length > 0 ? result.Toml : _loc("gameDirTomlUnset");
        ValidateStatus.Text = result.Ok
            ? string.Format(_loc("gameDirStatusOk"), Path.GetFileName(result.Exe))
            : result.Error;
    }

    private void UpdateDetected()
    {
        DetectedList.Children.Clear();
        var settings = LauncherRuntime.Settings;
        var others = settings.Installed.Values
            .Where(entry => entry.PortDir.Length > 0 && Directory.Exists(entry.PortDir))
            .OrderBy(entry => entry.Repo, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
        if (others.Count == 0)
        {
            DetectedList.Visibility = Visibility.Collapsed;
            return;
        }

        DetectedList.Visibility = Visibility.Visible;
        foreach (var entry in others)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock
            {
                Text = $"{entry.Repo} · {entry.Version}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Resources["PaneMutedBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var reveal = new Button
            {
                Content = _loc("gameDirReveal"),
                MinHeight = 30,
                Padding = new Thickness(10, 4, 10, 4),
            };
            string dir = entry.PortDir;
            reveal.Click += (_, _) => LauncherPaths.RevealInExplorer(dir);
            Grid.SetColumn(reveal, 1);
            row.Children.Add(label);
            row.Children.Add(reveal);
            DetectedList.Children.Add(row);
        }
    }

    private async void Browse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is null)
            return;
        GameDirBox.Text = picked;
        ApplyGameDir(picked);
    }

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            ScanStatus.Text = error.Message;
            return null;
        }
    }

    private void GameDirBox_LostFocus(object sender, RoutedEventArgs args) => ApplyGameDir(GameDirBox.Text);

    private void ApplyGameDir(string value)
    {
        if (_loading)
            return;
        string cleaned = (value ?? string.Empty).Trim();
        var settings = LauncherRuntime.Settings;
        if (cleaned.Length > 0 && !Directory.Exists(cleaned))
        {
            ScanStatus.Text = _loc("gameDirStatusMissing");
            return;
        }
        settings.GameDir = cleaned;
        settings.GameExe = cleaned.Length > 0 ? LauncherScan.GameExeName : string.Empty;
        LauncherRuntime.Save();
        ScanStatus.Text = string.Empty;
        UpdateValidation();
    }

    private void PortsDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        string cleaned = (PortsDirBox.Text ?? string.Empty).Trim();
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                ScanStatus.Text = error.Message;
                return;
            }
        }
        LauncherRuntime.Settings.DeployRoot = cleaned;
        LauncherRuntime.Save();
        ScanStatus.Text = string.Empty;
        UpdateDetected();
    }

    private async void PortsBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is null)
            return;
        PortsDirBox.Text = picked;
        PortsDirBox_LostFocus(PortsDirBox, new RoutedEventArgs());
    }

    private void Reveal_Click(object sender, RoutedEventArgs args)
    {
        string dir = LauncherRuntime.Settings.GameDir;
        if (dir.Length > 0 && Directory.Exists(dir))
            LauncherPaths.RevealInExplorer(dir);
    }

    private void OpenData_Click(object sender, RoutedEventArgs args) => LauncherPaths.RevealInExplorer(LauncherPaths.DataDir);

    private async void Scan_Click(object sender, RoutedEventArgs args)
    {
        if (_scanCancellation is not null)
        {
            _scanCancellation.Cancel();
            return;
        }

        _scanCancellation = new CancellationTokenSource();
        ScanButton.Content = _loc("gameDirScanCancel");
        ScanProgress.Visibility = Visibility.Visible;
        ScanStatus.Text = _loc("gameDirScanRunning");
        DetectedList.Children.Clear();
        DetectedList.Visibility = Visibility.Collapsed;
        var token = _scanCancellation.Token;

        try
        {
            var result = await Task.Run(() => LauncherScan.FindGameDirs(2, 6000, TimeSpan.FromSeconds(20), null, token), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                ScanStatus.Text = _loc("gameDirScanCancelled");
                return;
            }

            if (result.Found.Count == 0)
            {
                ScanStatus.Text = result.TimedOut ? _loc("gameDirScanTimeout") : _loc("gameDirScanEmpty");
                return;
            }

            ScanStatus.Text = string.Format(_loc("gameDirScanFound"), result.Found.Count);
            DetectedList.Visibility = Visibility.Visible;
            foreach (string dir in result.Found.Take(20))
            {
                var button = new Button
                {
                    Content = dir,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    MinHeight = 32,
                    Padding = new Thickness(10, 4, 10, 4),
                };
                button.Click += (_, _) =>
                {
                    GameDirBox.Text = dir;
                    ApplyGameDir(dir);
                };
                DetectedList.Children.Add(button);
            }
        }
        catch (OperationCanceledException)
        {
            ScanStatus.Text = _loc("gameDirScanCancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ScanStatus.Text = error.Message;
        }
        finally
        {
            _scanCancellation.Dispose();
            _scanCancellation = null;
            ScanButton.Content = _loc("gameDirScan");
            ScanProgress.Visibility = Visibility.Collapsed;
        }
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
