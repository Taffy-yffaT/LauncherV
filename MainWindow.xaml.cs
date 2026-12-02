using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow : Window
{
    private readonly List<Control> _spatialControls = new();
    private readonly LauncherText _text = new(CultureInfo.CurrentUICulture);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherQueueTimer _greetingTimer;
    private LauncherConfiguration _configuration = LauncherConfiguration.BuiltIn();
    private LauncherAccount? _account;
    private ImageSource? _accountAvatar;
    private CancellationTokenSource? _signIn;
    private string? _accountStatus;
    private readonly bool _reduceMotion = !new UISettings().AnimationsEnabled;
    private bool _compactLayout;
    private bool _closed;
    private bool _usesFallbackCaption;
    private bool _themePlaybackHidesCaption;
    private bool _customTitleBarRegistered;
    private int _captionDragWidth;
    private int _captionDragHeight;
    private int _captionTopResizeInset;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Launcher VI · v{LauncherBuildInfo.DisplayVersion}";
        VersionBadgeText.Text = "v" + LauncherBuildInfo.DisplayVersion;
        ConfigureNativeTitleBar();
        ConfigureSpatialNavigation();
        InitializeLabels();
        RepositoryPicker.AttachPanel(RepositoryPickerPanel);
        RepositoryPicker.OpenRequested += (_, _) => RepositoryPickerPanel.Show(SelectedRepository);
        RepositoryPicker.SelectionChanged += RepositoryPicker_SelectionChanged;
        // 面板与按钮的过渡都尊重系统“减少动画”设置。
        RepositoryPicker.ReduceMotion = _reduceMotion;
        RepositoryPickerPanel.ReduceMotion = _reduceMotion;
        InitializeAvatarMenu();
        ShowGreetingPresence(null, loading: true);
        InitializeAppearance();
        InitializeThemeSystem();
        ApplyConfiguration(_configuration);
        RefreshRepositoryList();
        // 官网背景图在 Root_Loaded 之后再应用：窗口构造期间解码并赋值位图会和首次
        // 布局竞争，正是启动时 stowed exception（0xC000027B）的来源之一。
        UpdateAccountDisplay();
        PreferencesPane.AccountActionRequested += AccountActionRequested;
        PreferencesPane.AccountPreferencesLoadRequested += AccountPreferencesLoadRequested;
        PreferencesPane.AccountPreferencesSignOutRequested += (_, _) => AccountPreferencesSignedOut();
        PreferencesPane.AccountPreferencesSaveRequested += AccountPreferencesSaveRequested;
        PreferencesPane.AuthorizationPageRequested += AuthorizationPageRequested;
        PreferencesPane.UpdateCheckRequested += UpdateCheckRequested;
        PreferencesPane.UpdateInstallRequested += UpdateInstallRequested;
        Root.PreviewKeyDown += SettingsPane_GlobalPreviewKeyDown;
        PreferencesPane.Opened += (_, _) => ApplySettingsRail(reconcileDismissFocus: false);
        PreferencesPane.Dismissed += (_, _) =>
        {
            SetMainInteractive(true);
            ApplySettingsRail();
            RefreshRepositoryList();
        };
        // 运行日志二级界面关闭后恢复主界面交互，与设置面板同一套语义。
        ConsolePane.Dismissed += (_, _) => SetMainInteractive(true);
        // 画面参数浮层是轻量覆盖层，关闭后只恢复交互，不需要刷新整页。
        ParamsFlyout.Dismissed += (_, _) => SetMainInteractive(true);
        ParamsFlyout.ParamsChanged += (_, _) => UpdateLaunchHint();
        InitializeUpdateSupport();
        InitializePortUpdates();
        StartIconPrefetch();
        _greetingTimer = DispatcherQueue.CreateTimer();
        _greetingTimer.Interval = TimeSpan.FromSeconds(30);
        _greetingTimer.Tick += (_, _) =>
        {
            UpdateGreeting();
            _ = RefreshGreetingPresenceAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            PreferencesPane.CancelPendingConnectionProbe();
            _ = LauncherAccountClient.RevokeAsync();
            if (Root.XamlRoot is { } root)
                root.Changed -= ContentRoot_Changed;
            DisposeAppearance();
            _themePreviewCancellation?.Cancel();
            _themePreviewCancellation?.Dispose();
            _themeSoundPlayer.Dispose();
            ThemePlayback.DisposePlayback();
            DisposeUpdateSupport();
            DisposePortUpdates();
            DisposeIconPrefetch();
            _infoWindowClient.Dispose();
            _greetingTimer.Stop();
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
        ApplyWindowRatio();
        Root.Loaded += Root_Loaded;
        Root.SizeChanged += (_, args) => VersionBadge.Visibility = args.NewSize.Width >= 380 ? Visibility.Visible : Visibility.Collapsed;
        ContentViewport.SizeChanged += (_, args) => ResizeScaledContent(args.NewSize.Width, args.NewSize.Height);
        ControlPanel.Loaded += (_, _) => UpdateFocusTargets();
        ControlPanel.SizeChanged += (_, _) => UpdateFocusTargets();
    }

    private void ConfigureNativeTitleBar()
    {
        ThemePlayback.CaptionLanguage = _text.Language;
        ThemePlayback.PlaybackPresentationChanged += SetThemePlaybackPresentation;
        TitleBar.Loaded += (_, _) => UpdateCaptionInset();
        TitleBar.SizeChanged += (_, _) => UpdateCaptionInset();
        TitleBarRight.SizeChanged += (_, _) => UpdateCaptionInset();
        AutomationProperties.SetName(FallbackMinimizeButton, _text.Get("captionMinimize"));
        AutomationProperties.SetName(FallbackCloseButton, _text.Get("close"));
        ToolTipService.SetToolTip(FallbackMinimizeButton, _text.Get("captionMinimize"));
        ToolTipService.SetToolTip(FallbackCloseButton, _text.Get("close"));
    }

    private void SetThemePlaybackPresentation(bool hideCaption)
    {
        if (_closed || _themePlaybackHidesCaption == hideCaption)
            return;

        _themePlaybackHidesCaption = hideCaption;
        ApplySettingsRail();
        if (hideCaption)
        {
            if (_launchLoadingScreenOpen)
                SetMainInteractive(false);
            OnMaximizeAllowedChanged(IsMaximizeAllowed);
            return;
        }

        // Restore after the playback layer finishes tearing down its XAML tree.
        _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && !_themePlaybackHidesCaption)
                OnMaximizeAllowedChanged(IsMaximizeAllowed);
        });
    }

    partial void OnMaximizeAllowedChanged(bool allowed)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            return;

        if (_themePlaybackHidesCaption)
        {
            _usesFallbackCaption = false;
            FallbackCaptionButtons.Visibility = Visibility.Collapsed;
            TitleBarContainer.Visibility = Visibility.Collapsed;
            if (_customTitleBarRegistered)
            {
                SetTitleBar(null);
                _customTitleBarRegistered = false;
            }

            // Keep the current presenter and resize border; only remove its caption.
            if (presenter.HasTitleBar || !presenter.HasBorder)
                presenter.SetBorderAndTitleBar(true, false);
            return;
        }

        // IsMaximizable disables the system control but can leave its slot drawn.
        // Remove the system caption entirely on incompatible monitors.
        _usesFallbackCaption = !allowed;
        if (!allowed)
        {
            if (presenter.HasTitleBar || !presenter.HasBorder)
                presenter.SetBorderAndTitleBar(true, false);
            TitleBarContainer.Visibility = Visibility.Visible;
            FallbackCaptionButtons.Visibility = Visibility.Visible;
        }
        else
        {
            FallbackCaptionButtons.Visibility = Visibility.Collapsed;
            if (!presenter.HasTitleBar || !presenter.HasBorder)
                presenter.SetBorderAndTitleBar(true, true);
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                TitleBarContainer.Visibility = Visibility.Visible;
                if (!ExtendsContentIntoTitleBar)
                    ExtendsContentIntoTitleBar = true;
                if (!_customTitleBarRegistered)
                {
                    SetTitleBar(TitleBar);
                    _customTitleBarRegistered = true;
                }
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
                SetCaptionColors();
            }
            else
            {
                TitleBarContainer.Visibility = Visibility.Collapsed;
            }
        }
        UpdateCaptionInset();
    }

    private void UpdateCaptionInset()
    {
        if (TitleBar.XamlRoot is not { } root || root.RasterizationScale <= 0)
            return;

        double scale = root.RasterizationScale;
        CaptionInset.Width = new GridLength(ExtendsContentIntoTitleBar ? AppWindow.TitleBar.RightInset / scale : 0);
        // 标题栏右侧现在除了窗口控制按钮还有日志入口，两者都要从可拖拽区域里扣掉，
        // 否则拖动窗口会误触按钮。
        _captionDragWidth = (int)((TitleBar.ActualWidth - TitleBarRight.ActualWidth) * scale);
        _captionDragHeight = (int)(TitleBar.ActualHeight * scale);
        _captionTopResizeInset = (int)Math.Ceiling(5 * scale);
    }

    private void FallbackMinimize_Click(object sender, RoutedEventArgs args)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Minimize();
    }

    private void FallbackClose_Click(object sender, RoutedEventArgs args) => Close();

    private nint HitTestFallbackCaption(uint message, nint coordinates, nint hit)
    {
        const uint nonClientHitTest = 0x0084;
        const int client = 1, topResize = 12, caption = 2;
        if (!_usesFallbackCaption || message != nonClientHitTest || hit != client || _captionDragWidth <= 0)
            return hit;

        var point = new CaptionPoint { X = unchecked((short)(long)coordinates), Y = unchecked((short)((long)coordinates >> 16)) };
        if (!ScreenToClient(_appearanceHwnd, ref point) || point.X < 0 || point.X >= _captionDragWidth || point.Y < 0)
            return hit;

        if (point.Y < _captionTopResizeInset)
            return topResize;
        return point.Y < _captionDragHeight ? caption : hit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CaptionPoint { public int X, Y; }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint hwnd, ref CaptionPoint point);

    private void ResizeScaledContent(double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;

        // The native viewport is fixed by the window. Change the layout space
        // before WinUI scales it, so scrolling and directional focus still fit.
        // WinUI already follows the monitor DPI. An explicit percentage replaces
        // that factor rather than multiplying it (125% on a 150% monitor is 125%).
        double scale = _appearance.UiScale is int percent ? percent / 100d : 1d;
        ScaledContent.Width = width / scale;
        ScaledContent.Height = height / scale;
        UpdateLayoutWidth(ScaledContent.Width);
    }

    private void UpdateLayoutWidth(double width)
    {
        const double compactBreakpoint = 600;
        bool compact = width < compactBreakpoint;
        double leftGutter = compact ? 18 : 31;
        double uiScale = _appearance.UiScale is int scalePercent && scalePercent > 0 ? scalePercent / 100d : 1d;
        double railGutter = _appearance.EnableSettingsRail ? 80 / uiScale : 0;
        BottomDock.Margin = compact
            ? new Thickness(leftGutter + railGutter, 0, 14, 14)
            : new Thickness(leftGutter + railGutter, 0, 22, 22);
        // The archive cards sit above the greeting on the left, so they share its gutter.
        DashboardCardsHost.Margin = compact
            ? new Thickness(leftGutter + railGutter, 14, 0, 0)
            : new Thickness(leftGutter + railGutter, 22, 0, 0);
        DashboardCardsHost.Width = compact ? 264 : 300;
        if (_compactLayout == compact)
            return;

        _compactLayout = compact;
        BottomDock.ColumnSpacing = compact ? 0 : 14;
        Grid.SetRow(ControlPanel, compact ? 0 : 1);
        Grid.SetColumn(ControlPanel, compact ? 0 : 1);
        Grid.SetColumnSpan(ControlPanel, compact ? 2 : 1);
        Grid.SetColumnSpan(GreetingPanel, compact ? 2 : 1);
        ControlPanel.Width = compact ? double.NaN : ControlPanel.MaxWidth;
        ControlPanel.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }

    private void Root_Loaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= Root_Loaded;
        // Reveal the scaled content only now that the window has committed its first
        // frame. Laying the full tree out inside that first pass intermittently faulted
        // the native render path (0xC000027B), which surfaced as a white window that
        // disappeared after a few seconds.
        ScaledViewport.Visibility = Visibility.Visible;
        if (Root.XamlRoot is { } xamlRoot)
            xamlRoot.Changed += ContentRoot_Changed;
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        LaunchButton.Focus(FocusState.Keyboard);
        _greetingTimer.Start();
        _ = StartupStepAsync("greeting", RefreshGreetingPresenceAsync());
        _ = StartupStepAsync("configuration", RefreshConfigurationAsync(_lifetime.Token));
        _ = StartupStepAsync("health", ReportUpdateHealthIfRequestedAsync());
        _ = StartupStepAsync("dashboard-cards", RefreshDashboardCardsAsync());

        if (_reduceMotion)
        {
            TitleBarContent.Opacity = 1;
            GreetingPanel.Opacity = 1;
            ControlPanel.Opacity = 1;
        }
        else
        {
            AnimateEntrance(TitleBarContent, TimeSpan.Zero);
            AnimateEntrance(GreetingPanel, TimeSpan.FromMilliseconds(80));
            AnimateEntrance(ControlPanel, TimeSpan.FromMilliseconds(140));
        }
        UpdateFocusTargets();
        UpdateCaptionInset();
        _ = StartupStepAsync("theme-intro", PlayStartupThemeIntroAsync());
        RunUiProbe();
    }

    /// <summary>
    /// Awaits a startup task and logs a failure. Startup work is fire-and-forget, so
    /// without this an exception inside one of these tasks disappears silently.
    /// </summary>
    private static async Task StartupStepAsync(string name, Task work)
    {
        try
        {
            await work.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Window closed or superseded while the step was running.
        }
        catch (Exception error)
        {
            Engine.LauncherLog.Write("startup", $"{name} 失败：{error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>
    /// Automation hook for UI verification: LAUNCHER_VI_PROBE=repository opens the
    /// repository sheet once loaded so a screenshot can capture it headlessly.
    /// </summary>
    private void RunUiProbe()
    {
        string probe = Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE") ?? string.Empty;
        if (probe.Length == 0)
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed)
                return;
            if (string.Equals(probe, "repository", StringComparison.OrdinalIgnoreCase))
                RepositoryPickerPanel.Show(SelectedRepository);
            else if (string.Equals(probe, "console", StringComparison.OrdinalIgnoreCase))
                OpenConsolePane();
        });
    }

    private void ContentRoot_Changed(XamlRoot root, XamlRootChangedEventArgs args)
    {
        if (_closed)
            return;

        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        UpdateCaptionInset();
    }

    private static void AnimateEntrance(FrameworkElement element, TimeSpan delay)
    {
        var translation = new TranslateTransform { Y = 9 };
        element.RenderTransform = translation;
        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation { From = 0, To = 1, BeginTime = delay, Duration = TimeSpan.FromMilliseconds(380), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(opacity, element);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);
        var movement = new DoubleAnimation { From = 9, To = 0, BeginTime = delay, Duration = TimeSpan.FromMilliseconds(460), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(movement, translation);
        Storyboard.SetTargetProperty(movement, "Y");
        storyboard.Children.Add(movement);
        storyboard.Begin();
    }

    private void SettingsPane_GlobalPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || !PreferencesPane.IsOpen || args.Key != VirtualKey.Escape || Root.XamlRoot is not { } root)
            return;

        if (PreferencesPane.HasOpenTransientPopup)
            return;

        var focused = FocusManager.GetFocusedElement(root);
        if (PreferencesPane.IsFocusWithinPane(focused))
            return;

        args.Handled = true;
        PreferencesPane.HandleEscapeFromOutside();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        PreferencesPane.Open(SettingsButton, _reduceMotion, _text.Get);
    }

    private void SetMainInteractive(bool enabled)
    {
        enabled &= !_themePlaybackHidesCaption;
        Stage.IsHitTestVisible = enabled;
        foreach (Control control in _spatialControls)
            control.IsTabStop = enabled;
    }

    private void ConfigureSpatialNavigation()
    {
        _spatialControls.AddRange(new Control[]
        {
            GreetingAvatarButton, RepositoryPicker, SettingsButton, LaunchButton, ParamsButton
        });
        Stage.PreviewKeyDown += SpatialControl_PreviewKeyDown;
        foreach (Control control in _spatialControls)
        {
            control.GotFocus += FocusControl_GotFocus;
            control.LostFocus += FocusControl_LostFocus;
        }
    }

    private void UpdateFocusTargets()
    {
        if (!ControlPanel.IsLoaded || !GreetingAvatarButton.IsLoaded)
            return;

        foreach (Control source in _spatialControls)
        {
            if (source.Visibility != Visibility.Visible)
            {
                source.XYFocusLeft = source.XYFocusRight = source.XYFocusUp = source.XYFocusDown = null;
                continue;
            }
            SetDirectionalTarget(source, FocusNavigationDirection.Left);
            SetDirectionalTarget(source, FocusNavigationDirection.Right);
            SetDirectionalTarget(source, FocusNavigationDirection.Up);
            SetDirectionalTarget(source, FocusNavigationDirection.Down);
        }

        // The rail sits outside the scaled shell, so give the gear an explicit way back
        // to the account entry instead of leaving the arrow to a window-wide search.
        SettingsRailButton.XYFocusRight = IsSettingsRailReachable ? GreetingAvatarButton : null;
    }

    /// <summary>
    /// The rail can take focus only while it is on screen: the optional rail stays
    /// collapsed whenever the feature is off, the settings pane is open, or a launch
    /// screen covers the shell.
    /// </summary>
    private bool IsSettingsRailReachable =>
        SettingsRail.Visibility == Visibility.Visible && SettingsRail.IsHitTestVisible;

    private void SetDirectionalTarget(Control source, FocusNavigationDirection direction)
    {
        Control? candidate = FindSpatialNeighbor(source, direction);
        switch (direction)
        {
            case FocusNavigationDirection.Left: source.XYFocusLeft = candidate; break;
            case FocusNavigationDirection.Right: source.XYFocusRight = candidate; break;
            case FocusNavigationDirection.Up: source.XYFocusUp = candidate; break;
            case FocusNavigationDirection.Down: source.XYFocusDown = candidate; break;
        }
    }

    private Control? FindSpatialNeighbor(Control source, FocusNavigationDirection direction)
    {
        // Launch -> account entry -> left rail is the intended keyboard chain, so the
        // avatar stays out of the geometric search and is linked explicitly on both ends.
        if (ReferenceEquals(source, GreetingAvatarButton))
        {
            if (direction == FocusNavigationDirection.Left)
                return IsSettingsRailReachable ? SettingsRailButton : null;
            if (direction == FocusNavigationDirection.Right)
                return _appearance.EnableSettingsRail ? LaunchButton : SettingsButton;
            return null;
        }
        if (ReferenceEquals(source, LaunchButton) && direction == FocusNavigationDirection.Left)
            return GreetingAvatarButton.Visibility == Visibility.Visible ? GreetingAvatarButton : null;
        if (ReferenceEquals(source, SettingsButton) && direction == FocusNavigationDirection.Left)
            return SettingsButton.Visibility == Visibility.Visible ? GreetingAvatarButton : null;

        // Moving down from the wide repository selector should land on the primary action.
        if (ReferenceEquals(source, RepositoryPicker) && direction == FocusNavigationDirection.Down)
            return LaunchButton;

        Point sourceCenter = GetCenter(source);
        Vector2 forward = direction switch
        {
            FocusNavigationDirection.Left => new Vector2(-1, 0),
            FocusNavigationDirection.Right => new Vector2(1, 0),
            FocusNavigationDirection.Up => new Vector2(0, -1),
            _ => new Vector2(0, 1)
        };

        Control? nearest = null;
        double bestScore = double.MaxValue;
        foreach (Control candidate in _spatialControls)
        {
            if (ReferenceEquals(candidate, source) || ReferenceEquals(candidate, GreetingAvatarButton) || !candidate.IsEnabled || !candidate.IsLoaded || candidate.Visibility != Visibility.Visible)
                continue;

            Point center = GetCenter(candidate);
            double dx = center.X - sourceCenter.X;
            double dy = center.Y - sourceCenter.Y;
            double forwardDistance = dx * forward.X + dy * forward.Y;
            if (forwardDistance <= 2)
                continue;

            double lateralDistance = Math.Abs(dx * forward.Y - dy * forward.X);
            double score = forwardDistance + (1.65 * lateralDistance) + (lateralDistance * lateralDistance / (forwardDistance + 1));
            if (score >= bestScore)
                continue;
            bestScore = score;
            nearest = candidate;
        }
        return nearest;
    }

    private Point GetCenter(FrameworkElement element)
    {
        GeneralTransform transform = element.TransformToVisual(ControlPanel);
        return transform.TransformPoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
    }

    private void SpatialControl_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || PreferencesPane.IsOpen || RepositoryPicker.IsOpen || args.KeyStatus.IsMenuKeyDown)
            return;

        FocusNavigationDirection? direction = args.Key switch
        {
            VirtualKey.Left => FocusNavigationDirection.Left,
            VirtualKey.Right => FocusNavigationDirection.Right,
            VirtualKey.Up => FocusNavigationDirection.Up,
            VirtualKey.Down => FocusNavigationDirection.Down,
            _ => null
        };
        if (direction is null || FocusManager.GetFocusedElement(Root.XamlRoot) is not Control focused
            || !_spatialControls.Contains(focused))
            return;

        // Consume arrows even at the edge so a closed ComboBox cannot change its selection.
        args.Handled = true;
        FindSpatialNeighbor(focused, direction.Value)?.Focus(FocusState.Keyboard);
    }

    private void FocusControl_GotFocus(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element)
            return;

        if (!_reduceMotion)
            AnimateFocus(element, 1.035, TimeSpan.FromMilliseconds(230));
    }

    private void FocusControl_LostFocus(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement element && !_reduceMotion)
            AnimateFocus(element, 1.0, TimeSpan.FromMilliseconds(190));
    }

    private static void AnimateFocus(FrameworkElement element, double targetScale, TimeSpan duration)
    {
        if (element.RenderTransform is not ScaleTransform scale)
            return;

        static SplineDoubleKeyFrame CreateFrame(double value, KeyTime time) => new()
        {
            Value = value,
            KeyTime = time,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.22, 1), ControlPoint2 = new Point(0.36, 1) }
        };

        var xAnimation = new DoubleAnimationUsingKeyFrames();
        xAnimation.KeyFrames.Add(CreateFrame(targetScale, KeyTime.FromTimeSpan(duration)));
        Storyboard.SetTarget(xAnimation, scale);
        Storyboard.SetTargetProperty(xAnimation, "ScaleX");

        var yAnimation = new DoubleAnimationUsingKeyFrames();
        yAnimation.KeyFrames.Add(CreateFrame(targetScale, KeyTime.FromTimeSpan(duration)));
        Storyboard.SetTarget(yAnimation, scale);
        Storyboard.SetTargetProperty(yAnimation, "ScaleY");

        var storyboard = new Storyboard();
        storyboard.Children.Add(xAnimation);
        storyboard.Children.Add(yAnimation);
        storyboard.Begin();
    }

    /// <summary>Remember the chosen project so the shell reopens on it next launch.</summary>
    private void PersistSelectedRepository()
    {
        string repo = RepositoryPickerPanel.SelectedRepo;
        if (repo.Length == 0 || string.Equals(LauncherRuntime.Settings.Ui.SelectedRepo, repo, StringComparison.Ordinal))
            return;
        LauncherRuntime.Settings.Ui.SelectedRepo = repo;
        LauncherRuntime.Save();
    }

    private void RepositoryPicker_SelectionChanged(object? sender, EventArgs args)
    {
        string repo = RepositoryPickerPanel.SelectedRepo;
        if (repo.Length > 0)
            RepositoryPicker.ShowSelection(repo,
                LauncherRuntime.Catalog.Find(repo)?.Title ?? repo,
                DescribeRepositoryStatus(repo),
                LauncherRuntime.Catalog.Find(repo)?.IconPath ?? string.Empty,
                _text.Get("repository"));
        UpdateLaunchHint();
        UpdateLaunchAvailability();
        PersistSelectedRepository();
    }

    private async void LaunchButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen)
            return;
        PlayThemeSound("selected");
        if (SelectedRepository is null)
        {
            RepositoryPicker.Focus(FocusState.Keyboard);
            SuppressNextRepositoryPickerOpenSound();
            RepositoryPickerPanel.Show(SelectedRepository);
            return;
        }

        await LaunchSelectedAsync();
    }
}
