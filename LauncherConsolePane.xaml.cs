using System.IO;
using System.Text;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using Color = Windows.UI.Color;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

/// <summary>
/// 运行日志的二级界面（与设置面板同级的应用内覆盖页），由标题栏右侧的日志按钮打开。
/// 布局参考 Electron 版启动器的控制台页：标题 + 工具行（自动滚动 / 清空 / 关闭）、
/// 状态条、深色等宽日志正文（按级别着色）、底栏路径与复制。
/// 关闭只影响视图，永远不会停止它正在观察的任务。
/// </summary>
public sealed partial class LauncherConsolePane : UserControl
{
    private const double PaneWidthValue = 660;
    /// <summary>正文最多保留的行数：超过就从头丢弃，避免长跑任务把 UI 树撑爆。</summary>
    private const int MaxRenderedLines = 4000;

    private readonly List<TextBlock> _lines = [];
    /// <summary>上次渲染的总行数（不是面板里的行数）：用来判断「行数没变、只刷新末行」。</summary>
    private int _lastRenderedCount = -1;
    private DispatcherQueueTimer? _fileTimer;
    private DispatcherQueueTimer? _pollTimer;
    private Storyboard? _activeStoryboard;
    private LauncherJob? _job;
    private long _fileOffset;
    private bool _isOpen;
    private bool _isClosing;
    private bool _reduceMotion;
    private int _animationGeneration;
    private Func<string, string> _text = key => key;

    private Brush _logTextBrush = new SolidColorBrush(Colors.White);
    private Color _levelInfo;
    private Color _levelWarn;
    private Color _levelError;
    private Color _levelDebug;

    /// <summary>True once the user picks a source by hand; auto-attach stops overriding it.</summary>
    private bool _sourceChosenByUser;
    /// <summary>Set while we move the picker ourselves so it is not recorded as a user choice.</summary>
    private bool _switchingSource;

    private Control? _returnFocus;

    public LauncherConsolePane()
    {
        InitializeComponent();
        // 构造期还没有文案，来源项先建空壳占位，等 ApplyLocalization 填真实文案。
        _switchingSource = true;
        try
        {
            SourcePicker.Items.Add(string.Empty);
            SourcePicker.Items.Add(string.Empty);
            SourcePicker.SelectedIndex = 0;
        }
        finally
        {
            _switchingSource = false;
        }
        FollowCheck.IsChecked = true;
        FollowCheck.Checked += (_, _) => ScrollToEnd();
        FollowCheck.Unchecked += (_, _) => { };
        PaneTranslation.X = PaneWidthValue;
        Loaded += (_, _) =>
        {
            if (_isOpen)
                StartTimers();
        };
        Unloaded += (_, _) => StopTimers();
    }

    internal event EventHandler? Dismissed;

    internal bool IsOpen => _isOpen;

    private string Text(string key) => _text(key);

    /// <summary>应用文案与调色板。外壳在初始化与主题切换时调用。</summary>
    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        PaneHeading.Text = Text("consoleHeading");
        PaneSubtitle.Text = Text("consoleSubtitle");
        ClearButton.Content = Text("consoleClear");
        CancelAllButton.Content = Text("moreCancelAll");
        CloseButton.Content = Text("consoleClose");
        CopyButton.Content = Text("consoleCopy");
        FollowCheck.Content = Text("consoleFollow");
        AutomationProperties.SetName(BackButton, Text("close"));
        AutomationProperties.SetName(CloseButton, Text("consoleClose"));
        AutomationProperties.SetName(ClearButton, Text("consoleClear"));
        AutomationProperties.SetName(CancelAllButton, Text("moreCancelAll"));
        AutomationProperties.SetName(FollowCheck, Text("consoleFollow"));
        AutomationProperties.SetName(SourcePicker, Text("consoleSource"));
        AutomationProperties.SetName(CopyButton, Text("consoleCopy"));
        RebuildSourceItems();
        // 文案变化后已渲染的行不会重画，重新渲染一次当前来源。
        if (_isOpen)
            RenderCurrent();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush logSurface, Brush logText)
    {
        // 必须原地改 Color，不能替换 Resources 里的条目：
        // XAML 里的 {StaticResource} 在加载时就把 brush 对象抓走了，
        // 换字典条目只会让它们继续指向最初那个透明 brush，日志正文就看不见了。
        SetBrushColor("ConsoleSurfaceBrush", surface);
        SetBrushColor("ConsoleLineBrush", line);
        SetBrushColor("ConsoleTitleBrush", title);
        SetBrushColor("ConsoleTextBrush", text);
        SetBrushColor("ConsoleMutedBrush", muted);
        SetBrushColor("ConsoleAccentBrush", accent);
        SetBrushColor("ConsoleAccentSoftBrush", accentSoft);
        SetBrushColor("ConsoleLogBrush", logSurface);
        SetBrushColor("ConsoleLogTextBrush", logText);

        var surfaceBrush = (Brush)Resources["ConsoleSurfaceBrush"];
        var lineBrush = (Brush)Resources["ConsoleLineBrush"];
        var titleBrush = (Brush)Resources["ConsoleTitleBrush"];
        var textBrush = (Brush)Resources["ConsoleTextBrush"];
        var mutedBrush = (Brush)Resources["ConsoleMutedBrush"];
        var accentBrush = (Brush)Resources["ConsoleAccentBrush"];
        var accentSoftBrush = (Brush)Resources["ConsoleAccentSoftBrush"];
        _logTextBrush = (Brush)Resources["ConsoleLogTextBrush"];

        var logColor = ((SolidColorBrush)_logTextBrush).Color;
        // 级别色从正文色派生，保证任何主题下都能在深色面板上读清。
        _levelInfo = logColor;
        _levelWarn = Color.FromArgb(255, 255, 199, 107);
        _levelError = Color.FromArgb(255, 255, 143, 143);
        _levelDebug = LauncherPalette.Mix(logColor, ((SolidColorBrush)logSurface).Color, 0.35);

        PaneSurface.BorderBrush = lineBrush;
        PaneAcrylic.TintColor = ((SolidColorBrush)surfaceBrush).Color;
        PaneAcrylic.FallbackColor = ((SolidColorBrush)surfaceBrush).Color;
        BackdropAcrylic.TintColor = ((SolidColorBrush)surfaceBrush).Color;
        BackdropAcrylic.FallbackColor = ((SolidColorBrush)surfaceBrush).Color;
        PaneHeading.Foreground = titleBrush;
        PaneSubtitle.Foreground = mutedBrush;
        StatusText.Foreground = textBrush;
        SourcePathText.Foreground = mutedBrush;
        EmptyHint.Foreground = mutedBrush;
        Progress.Foreground = accentBrush;
        Progress.Background = accentSoftBrush;
        FollowCheck.Foreground = mutedBrush;
        foreach (var button in new[] { CopyButton, ClearButton, CloseButton, CancelAllButton })
        {
            button.Background = accentSoftBrush;
            button.Foreground = textBrush;
            button.FocusVisualPrimaryBrush = accentBrush;
            button.FocusVisualSecondaryBrush = accentSoftBrush;
        }
        BackButton.Foreground = mutedBrush;
        BackButton.FocusVisualPrimaryBrush = accentBrush;
        BackButton.FocusVisualSecondaryBrush = accentSoftBrush;
        // 已渲染行的颜色也要跟着换。
        if (_isOpen)
            RenderCurrent();
    }

    /// <summary>把资源里的 SolidColorBrush 改成目标颜色（保持对象标识不变）。</summary>
    private void SetBrushColor(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush brush && source is SolidColorBrush incoming)
            brush.Color = incoming.Color;
    }

    internal void SetReduceMotion(bool reduceMotion) => _reduceMotion = reduceMotion;

    /// <summary>打开日志页；若已在观察同一任务则只把视图带到前台，不重放动画。</summary>
    internal void Open(Control? returnFocus, bool reduceMotion)
    {
        _returnFocus = returnFocus;
        _reduceMotion = reduceMotion;
        if (_isOpen && !_isClosing)
        {
            AttachActiveJob();
            return;
        }

        _isClosing = false;
        _isOpen = true;
        _animationGeneration++;
        Visibility = Visibility.Visible;
        OverlayRoot.Opacity = 0;
        PaneTranslation.X = PaneWidthValue;
        SubscribeJobs();
        AttachActiveJob();
        StartTimers();
        Animate(opening: true, _animationGeneration);
        BackButton.Focus(FocusState.Programmatic);
    }

    internal void Dismiss()
    {
        if (!_isOpen || _isClosing)
            return;
        _isClosing = true;
        Animate(opening: false, ++_animationGeneration);
    }

    private void Animate(bool opening, int generation)
    {
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        if (_reduceMotion)
        {
            OverlayRoot.Opacity = opening ? 1 : 0;
            PaneTranslation.X = opening ? 0 : PaneWidthValue;
            CompleteAnimation(opening, generation);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 300 : 220);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();

        var slide = new DoubleAnimation
        {
            From = PaneTranslation.X,
            To = opening ? 0 : PaneWidthValue,
            Duration = duration,
            EasingFunction = easing,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(slide, PaneTranslation);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        var fade = new DoubleAnimation
        {
            From = OverlayRoot.Opacity,
            To = opening ? 1 : 0,
            Duration = duration,
            EasingFunction = easing,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, OverlayRoot);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation);
        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    private void CompleteAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration)
            return;

        if (opening)
        {
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            return;
        }

        PaneTranslation.X = PaneWidthValue;
        OverlayRoot.Opacity = 0;
        Visibility = Visibility.Collapsed;
        _isOpen = false;
        _isClosing = false;
        _activeStoryboard = null;
        // 关闭只是停止观察；计时器与任务订阅都要退掉，避免后台空转和事件排队。
        StopTimers();
        UnsubscribeJobs();
        Dismissed?.Invoke(this, EventArgs.Empty);
        _returnFocus?.Focus(FocusState.Programmatic);
    }

    private void StartTimers()
    {
        var queue = DispatcherQueue;
        _fileTimer ??= CreateTimer(queue, TimeSpan.FromMilliseconds(700), PumpFile);
        // 轻量轮询：即使错过事件也能保持视图正确（任务在页面打开后才启动等）。
        _pollTimer ??= CreateTimer(queue, TimeSpan.FromMilliseconds(600), PollJob);
        if (_isOpen && !_pollTimer.IsRunning)
            _pollTimer.Start();
        ApplySourceTimer();
    }

    private static DispatcherQueueTimer CreateTimer(DispatcherQueue queue, TimeSpan interval, Action tick)
    {
        var timer = queue.CreateTimer();
        timer.Interval = interval;
        timer.Tick += (_, _) => tick();
        return timer;
    }

    private void StopTimers()
    {
        _fileTimer?.Stop();
        _pollTimer?.Stop();
    }

    private void ApplySourceTimer()
    {
        if (SourcePicker.SelectedIndex == 1)
        {
            if (_isOpen && _fileTimer is not null && !_fileTimer.IsRunning)
                _fileTimer.Start();
        }
        else
            _fileTimer?.Stop();
    }

    private void AttachActiveJob()
    {
        var active = LauncherRuntime.Jobs.Active();
        _job = active.Count > 0
            ? LauncherRuntime.Jobs.Get(active[^1].Id)
            : LauncherRuntime.Jobs.Latest();
        if (_job is null)
        {
            StatusText.Text = Text("consoleNoJob");
            _switchingSource = true;
            try { SourcePicker.SelectedIndex = 1; }
            finally { _switchingSource = false; }
            StartFileTail();
            return;
        }
        RenderJob();
    }

    private void PollJob()
    {
        if (!_isOpen || _isClosing)
            return;
        if (_sourceChosenByUser && SourcePicker.SelectedIndex == 1)
            return;

        var active = LauncherRuntime.Jobs.Active();
        var latest = active.Count > 0 ? LauncherRuntime.Jobs.Get(active[^1].Id) : LauncherRuntime.Jobs.Latest();
        if (latest is null)
            return;
        if (ReferenceEquals(latest, _job))
        {
            if (latest.IsRunning)
                RenderJob();
            return;
        }
        ApplyJobChange(latest);
    }

    private void OnJobsChanged(LauncherJob job)
    {
        if (!_isOpen || _isClosing)
            return;
        // 任务事件来自工作线程；XAML 读取必须回到 UI 线程。
        DispatcherQueue?.TryEnqueue(() => ApplyJobChange(job));
    }

    private void ApplyJobChange(LauncherJob job)
    {
        if (!_isOpen || _isClosing)
            return;
        if (SourcePicker.SelectedIndex != 0)
        {
            if (_sourceChosenByUser)
                return;
            _switchingSource = true;
            try { SourcePicker.SelectedIndex = 0; }
            finally { _switchingSource = false; }
            _fileTimer?.Stop();
        }
        if (_job is null || job.Id == _job.Id || !_job.IsRunning)
        {
            _job = job;
            RenderJob();
        }
    }

    private void RenderCurrent()
    {
        if (_job is not null && SourcePicker.SelectedIndex == 0)
            RenderJob();
        else if (SourcePicker.SelectedIndex == 1)
            RenderFileTail();
    }

    private void RenderJob()
    {
        if (_job is null)
            return;
        var snapshot = _job.Snapshot();
        string state = snapshot.State switch
        {
            LauncherJobState.Running => Text("consoleStateRunning"),
            LauncherJobState.Done => Text("consoleStateDone"),
            LauncherJobState.Failed => Text("consoleStateFailed"),
            LauncherJobState.Cancelled => Text("consoleStateCancelled"),
            _ => string.Empty,
        };
        StatusText.Text = $"{snapshot.Label}  ·  {state}  ·  {snapshot.Progress.Percent}%"
                          + (snapshot.Progress.Phase.Length > 0 ? $"  ·  {snapshot.Progress.Phase}" : string.Empty)
                          + (snapshot.Error is { Length: > 0 } error ? $"  ·  {error}" : string.Empty);

        Progress.IsIndeterminate = snapshot.State == LauncherJobState.Running
                                   && snapshot.Progress.Percent <= 0;
        Progress.Visibility = snapshot.State == LauncherJobState.Running
            ? Visibility.Visible : Visibility.Collapsed;

        // 取消全部：只在真的有运行中任务时出现（原「更多」浮层的等价能力）。
        int running = LauncherRuntime.Jobs.Active().Count;
        CancelAllButton.Visibility = running > 1 ? Visibility.Visible : Visibility.Collapsed;

        RenderLines(snapshot.Logs.Select(entry => (
            entry.Text,
            entry.Level,
            entry.At.ToString("HH:mm:ss.fff"))).ToList());

        SourcePathText.Text = string.Empty;
        PaneSubtitle.Text = Text("consoleSubtitle");
    }

    private void StartFileTail()
    {
        StatusText.Text = Text("consoleSourceFile");
        Progress.IsIndeterminate = false;
        Progress.Value = 0;
        Progress.Visibility = Visibility.Collapsed;
        _fileOffset = 0;
        RenderFileTail();
        ApplySourceTimer();
    }

    /// <summary>把启动器日志文件当作「行」来源渲染；每行都是 info 级别。</summary>
    private void RenderFileTail()
    {
        string tail = LauncherLog.Tail(800);
        try
        {
            var info = new FileInfo(LauncherPaths.LogFile);
            _fileOffset = info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _fileOffset = 0;
        }

        var rows = new List<(string Text, string Level, string Time)>();
        foreach (string line in tail.Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0)
                continue;
            // 启动器日志格式是 "yyyy-MM-dd HH:mm:ss.fff [area] message"，
            // 时间戳与区域分开渲染会让正文更好扫读。
            string level = trimmed.Contains("[crash:", StringComparison.Ordinal) ? "error"
                : trimmed.Contains("[warn]", StringComparison.OrdinalIgnoreCase) ? "warn"
                : trimmed.Contains("[debug]", StringComparison.OrdinalIgnoreCase) ? "debug"
                : "info";
            rows.Add((trimmed, level, string.Empty));
        }
        RenderLines(rows);
        SourcePathText.Text = LauncherPaths.LogFile;
        PaneSubtitle.Text = Text("consoleSourceFile");
    }

    /// <summary>
    /// 渲染日志行。为了在长日志下保持滚动流畅，用增量更新：
    /// 只有内容变化时才重建，且重建时一次性替换整个面板。
    /// </summary>
    private void RenderLines(IReadOnlyList<(string Text, string Level, string Time)> rows)
    {
        int skip = Math.Max(0, rows.Count - MaxRenderedLines);
        int wanted = rows.Count - skip;
        if (_lines.Count == wanted && _lastRenderedCount == rows.Count)
        {
            // 行数没变时只更新最后一行（进度类日志常常原地刷新）。
            UpdateLine(_lines.Count - 1, rows[^1]);
            return;
        }

        _lastRenderedCount = rows.Count;
        OutputPanel.Children.Clear();
        _lines.Clear();
        for (int i = skip; i < rows.Count; i++)
        {
            var block = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono, Consolas, JetBrains Mono, Courier New"),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = _logTextBrush,
            };
            ApplyLine(block, rows[i]);
            OutputPanel.Children.Add(block);
            _lines.Add(block);
        }

        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Text = rows.Count == 0 ? Text("consoleNoOutput") : string.Empty;
        if (FollowCheck.IsChecked == true)
            ScrollToEnd();
    }

    private void UpdateLine(int index, (string Text, string Level, string Time) row)
    {
        if (index < 0 || index >= _lines.Count)
            return;
        ApplyLine(_lines[index], row);
    }

    private void ApplyLine(TextBlock block, (string Text, string Level, string Time) row)
    {
        string prefix = row.Time.Length > 0 ? row.Time + "  " : string.Empty;
        block.Text = prefix + row.Text;
        block.Foreground = new SolidColorBrush(row.Level switch
        {
            "error" => _levelError,
            "warn" => _levelWarn,
            "debug" => _levelDebug,
            _ => _levelInfo,
        });
    }

    private void PumpFile()
    {
        if (!_isOpen || _isClosing)
            return;
        try
        {
            var info = new FileInfo(LauncherPaths.LogFile);
            if (!info.Exists || info.Length <= _fileOffset)
                return;
            using var stream = new FileStream(LauncherPaths.LogFile, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(_fileOffset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string appended = reader.ReadToEnd();
            _fileOffset = stream.Position;
            if (appended.Length == 0)
                return;
            foreach (string line in appended.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');
                if (trimmed.Length == 0)
                    continue;
                AppendLine(trimmed, trimmed.Contains("[crash:", StringComparison.Ordinal) ? "error" : "info");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 日志正在轮转或被短暂占用，下个周期再试。
        }
    }

    private void AppendLine(string text, string level)
    {
        if (_lines.Count >= MaxRenderedLines)
        {
            OutputPanel.Children.RemoveAt(0);
            _lines.RemoveAt(0);
        }
        var block = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas, JetBrains Mono, Courier New"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        ApplyLine(block, (text, level, string.Empty));
        OutputPanel.Children.Add(block);
        _lines.Add(block);
        EmptyHint.Visibility = Visibility.Collapsed;
        _lastRenderedCount = -1;
        if (FollowCheck.IsChecked == true)
            ScrollToEnd();
    }

    private void ScrollToEnd() =>
        OutputScroller.ChangeView(null, OutputScroller.ScrollableHeight, null, true);

    private void RebuildSourceItems()
    {
        int index = SourcePicker.SelectedIndex;
        _switchingSource = true;
        try
        {
            SourcePicker.Items.Clear();
            SourcePicker.Items.Add(Text("consoleSourceJob"));
            SourcePicker.Items.Add(Text("consoleSourceFile"));
            SourcePicker.SelectedIndex = index < 0 ? 0 : Math.Min(index, 1);
        }
        finally
        {
            _switchingSource = false;
        }
    }

    private void SourcePicker_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_switchingSource)
            return;
        _sourceChosenByUser = true;
        _fileTimer?.Stop();
        if (SourcePicker.SelectedIndex == 1)
        {
            StartFileTail();
        }
        else
        {
            AttachActiveJob();
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs args) => Dismiss();

    private void CloseButton_Click(object sender, RoutedEventArgs args) => Dismiss();

    private void CancelAllButton_Click(object sender, RoutedEventArgs args)
    {
        LauncherRuntime.Jobs.CancelAll();
        RenderCurrent();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs args)    {
        // 只清视图，不动日志文件本身：清屏是阅读动作，不该毁掉排查证据。
        OutputPanel.Children.Clear();
        _lines.Clear();
        _lastRenderedCount = -1;
        EmptyHint.Visibility = Visibility.Visible;
        EmptyHint.Text = Text("consoleCleared");
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args) => Dismiss();

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || _isClosing)
            return;
        args.Handled = true;
        Dismiss();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs args)
    {
        var builder = new StringBuilder();
        foreach (var line in _lines)
            builder.Append(line.Text).Append('\n');
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(builder.ToString());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private void SubscribeJobs()
    {
        LauncherRuntime.Jobs.Changed -= OnJobsChanged;
        LauncherRuntime.Jobs.Changed += OnJobsChanged;
    }

    private void UnsubscribeJobs() => LauncherRuntime.Jobs.Changed -= OnJobsChanged;
}
