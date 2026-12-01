using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Live console for long-running work. Shows the active job's progress and log lines as
/// they arrive, and can fall back to the rolling launcher.log so a launch that fails
/// before any job line is written is still visible. Opened from the launcher; closing it
/// never stops the job it is watching.
/// </summary>
internal sealed class LauncherConsoleWindow
{
    private static LauncherConsoleWindow? _instance;

    private readonly Window _window;
    private readonly TextBlock _status = new();
    private readonly ProgressBar _progress = new();
    private readonly TextBox _output = new();
    private readonly ToggleSwitch _followToggle = new();
    private readonly ComboBox _sourcePicker = new();
    private readonly DispatcherQueueTimer _fileTimer;
    private readonly DispatcherQueueTimer _pollTimer;

    private readonly StringBuilder _jobText = new();
    private LauncherJob? _job;
    private long _fileOffset;
    private volatile bool _closed;
    /// <summary>True once the user picks a source by hand; auto-attach stops overriding it.</summary>
    private bool _sourceChosenByUser;
    /// <summary>Set while we move the picker ourselves so it is not recorded as a user choice.</summary>
    private bool _switchingSource;

    private LauncherConsoleWindow()
    {
        _window = new Window();
        _window.Title = "运行日志";

        var root = new Grid
        {
            Padding = new Thickness(16),
            RowSpacing = 10,
            Background = new SolidColorBrush(Color.FromArgb(255, 24, 24, 28)),
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header: what is running, plus the source selector.
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _status.Text = "就绪";
        _status.Foreground = new SolidColorBrush(Color.FromArgb(255, 232, 232, 236));
        _status.FontSize = 13;
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(_status);

        _sourcePicker.Items.Add("当前任务");
        _sourcePicker.Items.Add("启动器日志");
        _sourcePicker.SelectedIndex = 0;
        _sourcePicker.MinWidth = 132;
        _sourcePicker.SelectionChanged += (_, _) => OnSourceChanged();        Grid.SetColumn(_sourcePicker, 1);
        header.Children.Add(_sourcePicker);

        _progress.IsIndeterminate = true;
        _progress.Height = 3;
        _progress.MinHeight = 3;
        _progress.Background = new SolidColorBrush(Color.FromArgb(255, 48, 48, 56));
        _progress.Foreground = new SolidColorBrush(Color.FromArgb(255, 96, 165, 250));

        _output.IsReadOnly = true;
        _output.AcceptsReturn = true;
        _output.TextWrapping = TextWrapping.NoWrap;
        _output.FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New");
        _output.FontSize = 12;
        _output.Foreground = new SolidColorBrush(Color.FromArgb(255, 214, 220, 228));
        _output.Background = new SolidColorBrush(Color.FromArgb(255, 16, 16, 20));
        _output.BorderThickness = new Thickness(1);
        _output.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 48, 48, 56));
        _output.Padding = new Thickness(10);
        _output.IsSpellCheckEnabled = false;
        _output.Text = string.Empty;

        var scroll = new ScrollViewer
        {
            Content = _output,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        // Follow toggle lives in the header row so the log keeps full width.
        _followToggle.Header = "自动滚动";
        _followToggle.IsOn = true;
        _followToggle.OnContent = string.Empty;
        _followToggle.OffContent = string.Empty;
        _followToggle.MinWidth = 0;
        _followToggle.Margin = new Thickness(12, 0, 0, 0);
        var followHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        followHost.Children.Add(new TextBlock
        {
            Text = "自动滚动",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 168, 172, 180)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        followHost.Children.Add(_followToggle);
        Grid.SetColumn(followHost, 1);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        Grid.SetRow(_progress, 1);
        root.Children.Add(_progress);

        _window.Content = root;
        _window.AppWindow.Resize(new SizeInt32(980, 620));

        _fileTimer = _window.DispatcherQueue.CreateTimer();
        _fileTimer.Interval = TimeSpan.FromMilliseconds(700);
        _fileTimer.Tick += (_, _) => PumpFile();

        // A light poll makes the view correct no matter which event was missed: it picks
        // up a job that started after the window opened and keeps a running job fresh.
        _pollTimer = _window.DispatcherQueue.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromMilliseconds(600);
        _pollTimer.Tick += (_, _) => PollJob();
        _pollTimer.Start();

        _window.Closed += (_, _) =>
        {
            _closed = true;
            _fileTimer.Stop();
            _pollTimer.Stop();
            LauncherRuntime.Jobs.Changed -= OnJobsChanged;
            if (ReferenceEquals(_instance, this))
                _instance = null;
        };

        LauncherRuntime.Jobs.Changed += OnJobsChanged;
    }

    /// <summary>Open the console, or bring the existing one forward.</summary>
    internal static void Show()
    {
        if (_instance is { } existing)
        {
            existing._window.Activate();
            return;
        }
        var console = new LauncherConsoleWindow();
        _instance = console;
        console._window.Activate();
        console.AttachActiveJob();
    }

    private void AttachActiveJob()
    {
        // Prefer a running job, but fall back to the most recent one so the log of a
        // launch that already finished is still what the user sees when they open this.
        var active = LauncherRuntime.Jobs.Active();
        _job = active.Count > 0
            ? LauncherRuntime.Jobs.Get(active[^1].Id)
            : LauncherRuntime.Jobs.Latest();
        if (_job is null)
        {
            _status.Text = "暂无任务记录，显示启动器日志";
            // Fall back to the file log, but do not record this as a user choice: a job
            // that starts later should still take over the view.
            _switchingSource = true;
            try { _sourcePicker.SelectedIndex = 1; }
            finally { _switchingSource = false; }
            return;
        }
        RenderJob();
    }

    /// <summary>
    /// Keep the view on the live job. Events are the fast path, but a poll here makes the
    /// window correct even if an event was raised before it subscribed or was dropped.
    /// </summary>
    private void PollJob()
    {
        if (_closed)
            return;
        if (_sourceChosenByUser && _sourcePicker.SelectedIndex == 1)
            return;

        var active = LauncherRuntime.Jobs.Active();
        var latest = active.Count > 0 ? LauncherRuntime.Jobs.Get(active[^1].Id) : LauncherRuntime.Jobs.Latest();
        if (latest is null)
            return;
        if (ReferenceEquals(latest, _job))
        {
            // Same job: just refresh in case a line was appended without an event.
            if (latest.IsRunning)
                RenderJob();
            return;
        }
        ApplyJobChange(latest);
    }

    private void OnSourceChanged()
    {
        if (_closed)
            return;
        // A SelectionChanged raised by our own automatic switch is not a user choice.
        if (!_switchingSource)
            _sourceChosenByUser = true;
        if (_sourcePicker.SelectedIndex == 1)
            StartFileTail();
        else
        {
            _fileTimer.Stop();
            AttachActiveJob();
        }
    }

    private void OnJobsChanged(LauncherJob job)
    {
        if (_closed)
            return;
        // Job events arrive on a worker thread; every XAML read below (the source picker,
        // the status text) must happen on the dispatcher or WinUI throws RPC_E_WRONG_THREAD.
        if (!_window.DispatcherQueue.TryEnqueue(() => ApplyJobChange(job)))
            return;
    }

    private void ApplyJobChange(LauncherJob job)
    {
        if (_closed)
            return;
        // The console may have opened before anything was running and fallen back to the
        // file log. When a job starts, follow it unless the user chose a source by hand.
        if (_sourcePicker.SelectedIndex != 0)
        {
            if (_sourceChosenByUser)
                return;
            _switchingSource = true;
            try { _sourcePicker.SelectedIndex = 0; }
            finally { _switchingSource = false; }
            _fileTimer.Stop();
        }
        // Follow the job this window is showing, and also pick up a newer one when the
        // current job has finished (a second launch replaces the first in the view).
        if (_job is null || job.Id == _job.Id || !_job.IsRunning)
        {
            _job = job;
            RenderJob();
        }
    }

    private void RenderJob()
    {
        if (_closed || _job is null)
            return;
        var snapshot = _job.Snapshot();

        string state = snapshot.State switch
        {
            LauncherJobState.Running => "进行中",
            LauncherJobState.Done => "已完成",
            LauncherJobState.Failed => "失败",
            LauncherJobState.Cancelled => "已取消",
            _ => string.Empty,
        };
        _status.Text = $"{snapshot.Label}  ·  {state}  ·  {snapshot.Progress.Percent}%"
                       + (snapshot.Progress.Phase.Length > 0 ? $"  ·  {snapshot.Progress.Phase}" : string.Empty)
                       + (snapshot.Error is { Length: > 0 } error ? $"  ·  {error}" : string.Empty);

        _progress.IsIndeterminate = snapshot.State == LauncherJobState.Running
                                    && snapshot.Progress.Percent <= 0;

        _jobText.Clear();
        foreach (var entry in snapshot.Logs)
            _jobText.Append(entry.At.ToString("HH:mm:ss.fff")).Append(" [").Append(entry.Level).Append("] ")
                .Append(entry.Text).Append('\n');
        SetText(_jobText.ToString());
    }

    private void StartFileTail()
    {
        _status.Text = "启动器日志  ·  " + LauncherPaths.LogFile;
        _progress.IsIndeterminate = false;
        _progress.Value = 0;
        _fileOffset = 0;
        // Start with the tail so the window is useful immediately, then follow appends.
        string tail = LauncherLog.Tail(400);
        _fileOffset = new FileInfo(LauncherPaths.LogFile).Exists
            ? new FileInfo(LauncherPaths.LogFile).Length
            : 0;
        SetText(tail);
        _fileTimer.Start();
    }

    private void PumpFile()
    {
        if (_closed)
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
            SetText(_output.Text + appended);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The log is being rotated or is locked for a moment; try again next tick.
        }
    }

    private void SetText(string text)
    {
        _output.Text = text;
        if (_followToggle.IsOn)
            _output.Select(text.Length, 0);
    }
}
