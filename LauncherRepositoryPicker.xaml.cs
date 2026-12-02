using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// The repository selector button on the launcher shell. It renders the selected
/// project's icon, name and status, and opens <see cref="LauncherRepositoryPickerPanel"/>
/// instead of a stock ComboBox drop-down.
/// </summary>
public sealed partial class LauncherRepositoryPicker : UserControl
{
    private LauncherRepositoryPickerPanel? _panel;

    internal event EventHandler? OpenRequested;

    public LauncherRepositoryPicker()
    {
        InitializeComponent();
        SizeChanged += (_, _) => LayoutForWidth();
    }

    internal string? SelectedRepository { get; private set; }

    internal bool IsOpen => _panel is { Visibility: Visibility.Visible };

    /// <summary>外壳写入的系统“减少动画”设置，按钮按压反馈据此关闭。</summary>
    internal bool ReduceMotion { get; set; }

    /// <summary>Raised when the panel closes after the user picked a different project.</summary>
    internal event EventHandler? SelectionChanged;

    internal void AttachPanel(LauncherRepositoryPickerPanel panel)
    {
        _panel = panel;
        panel.Dismissed += (_, _) => Focus(FocusState.Programmatic);
        panel.RepositoryChosen += (_, _) => NotifySelectionChanged();
    }

    internal static Microsoft.UI.Xaml.Media.ImageSource? LoadIcon(string path) =>
        LauncherRepositoryPickerPanel.LoadIcon(path);

    internal void ApplyLocalization(LauncherText text)
    {
        AutomationProperties.SetName(PickerButton, text.Get("repository"));
    }

    internal void ApplyPalette(Microsoft.UI.Xaml.Media.Brush surface, Microsoft.UI.Xaml.Media.Brush line,
        Microsoft.UI.Xaml.Media.Brush text, Microsoft.UI.Xaml.Media.Brush muted,
        Microsoft.UI.Xaml.Media.Brush accent, Microsoft.UI.Xaml.Media.Brush accentSoft)
    {
        Resources["PickerSurfaceBrush"] = surface;
        Resources["PickerLineBrush"] = line;
        Resources["PickerTextBrush"] = text;
        Resources["PickerMutedBrush"] = muted;
        Resources["PickerAccentBrush"] = accent;
        Resources["PickerAccentSoftBrush"] = accentSoft;

        // XAML 里的 {StaticResource} 只在加载时解析一次，换掉资源字典不会重画已经赋值的属性；
        // 这里把画刷直接写到元素上，暗色主题才不会继续显示加载时的默认白底。
        PickerButton.Background = surface;
        PickerButton.BorderBrush = line;
        PickerButton.FocusVisualPrimaryBrush = accent;
        PickerButton.FocusVisualSecondaryBrush = accentSoft;
        TitleText.Foreground = text;
        DetailText.Foreground = muted;
        Chevron.Foreground = muted;
        IconFallback.Background = accentSoft;
        FallbackGlyph.Foreground = accent;
    }

    /// <summary>Render the chosen project, or the placeholder when nothing is selected.</summary>
    internal void ShowSelection(string? repo, string title, string detail, string iconPath, string placeholder)
    {
        SelectedRepository = repo is { Length: > 0 } ? repo : null;
        if (SelectedRepository is null)
        {
            TitleText.Text = placeholder;
            DetailText.Visibility = Visibility.Collapsed;
            IconImage.Visibility = Visibility.Collapsed;
            IconFallback.Visibility = Visibility.Visible;
            return;
        }

        TitleText.Text = title.Length > 0 ? title : repo!;
        DetailText.Text = detail;
        DetailText.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var image = LauncherRepositoryPickerPanel.LoadIcon(iconPath);
        if (image is null)
        {
            IconImage.Visibility = Visibility.Collapsed;
            IconFallback.Visibility = Visibility.Visible;
            return;
        }
        IconImage.Source = image;
        IconImage.Visibility = Visibility.Visible;
        IconFallback.Visibility = Visibility.Collapsed;
    }

    private void PickerButton_Click(object sender, RoutedEventArgs args)
    {
        AnimatePress();
        if (_panel is { Visibility: Visibility.Visible })
        {
            _panel.Dismiss();
            return;
        }
        OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 打开/关闭面板时给按钮一个很轻的缩放回弹（1.0 → 0.97 → 1.0）。
    /// 面板本身有 220ms 的滑入动画，按钮这点反馈让点击“有回应”，又不会抢戏。
    /// </summary>
    private void AnimatePress()
    {
        if (ReduceMotion || PickerButton.RenderTransform is not ScaleTransform scale)
            return;

        var storyboard = new Storyboard();
        var down = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        down.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1,
        });
        down.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60)), Value = 0.97,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        down.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)), Value = 1,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        Storyboard.SetTarget(down, scale);
        Storyboard.SetTargetProperty(down, "ScaleX");
        storyboard.Children.Add(down);

        var downY = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        downY.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1,
        });
        downY.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60)), Value = 0.97,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        downY.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)), Value = 1,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        Storyboard.SetTarget(downY, scale);
        Storyboard.SetTargetProperty(downY, "ScaleY");
        storyboard.Children.Add(downY);

        storyboard.Begin();
    }

    /// <summary>Called after the panel commits a new project so the shell can react.</summary>
    internal void NotifySelectionChanged()
    {
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LayoutForWidth()
    {
        double width = ActualWidth;
        if (width <= 0)
            return;
        DetailText.Visibility = width < 250 || DetailText.Text is not { Length: > 0 }
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    internal Control[] FocusStops() => [PickerButton];
}
