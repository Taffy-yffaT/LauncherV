using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

/// <summary>
/// 启动按钮右侧的画面参数浮层：从右侧滑出，直接改 <see cref="LaunchParamsSettings"/>。
/// 与设置页「画面参数」是同一份数据，只是把最常调的几项（分辨率 / DLSS / 帧生成倍率 / FPS 上限）
/// 放到主页一键可达，避免为了调一个帧生成档位开三层设置。
/// </summary>
public sealed partial class LaunchParamsFlyoutPane : UserControl
{
    private const double PaneWidthValue = 360;

    private static readonly (string Key, string Value)[] Resolutions =
    [
        ("launchParamsRes1440", "1440"),
        ("launchParamsRes1080", "1080"),
        ("launchParamsRes900", "900"),
        ("launchParamsRes720", "720"),
        ("launchParamsResCustom", ""),
    ];

    private static readonly (string Key, string Value)[] DlssModes =
    [
        ("launchParamsDlssQuality", "quality"),
        ("launchParamsDlssBalanced", "balanced"),
        ("launchParamsDlssPerformance", "performance"),
        ("launchParamsDlssOff", "off"),
    ];

    private static readonly (string Key, string Value)[] FgTypes =
    [
        ("launchParamsFgAuto", "auto"),
        ("launchParamsFgDlss", "dlss"),
        ("launchParamsFgFsr", "fsr"),
        ("launchParamsFgOff", "off"),
    ];

    private static readonly (string Key, string Value)[] RayTracingModes =
    [
        ("launchParamsRtOff", "off"),
        ("launchParamsRtLow", "low"),
        ("launchParamsRtMedium", "medium"),
        ("launchParamsRtHigh", "high"),
        ("launchParamsRtUltra", "ultra"),
    ];

    private static readonly (string Key, string Value)[] TextureQualityModes =
    [
        ("launchParamsTexLow", "low"),
        ("launchParamsTexMedium", "medium"),
        ("launchParamsTexHigh", "high"),
        ("launchParamsTexUltra", "ultra"),
    ];

    private static readonly (string Key, string Value)[] VSyncModes =
    [
        ("launchParamsVSyncOff", "off"),
        ("launchParamsVSyncOn", "on"),
        ("launchParamsVSyncAdaptive", "adaptive"),
    ];

    /// <summary>
    /// 帧生成倍率。0 = 关闭，2/3/4 = 多帧生成。
    /// 50 系（Blackwell）原生支持 2 倍以上多帧生成；其它卡可以选，但会给出兼容性提示。
    /// </summary>
    private static readonly (string Key, int Value)[] FramegenModes =
    [
        ("launchParamsFgMultiOff", 0),
        ("launchParamsFgMulti2x", 2),
        ("launchParamsFgMulti3x", 3),
        ("launchParamsFgMulti4x", 4),
    ];

    private Storyboard? _activeStoryboard;
    private bool _isOpen;
    private bool _isClosing;
    private bool _reduceMotion;
    private bool _loading = true;
    private int _animationGeneration;
    private Func<string, string> _text = key => key;
    private Control? _returnFocus;

    public LaunchParamsFlyoutPane()
    {
        InitializeComponent();
        PaneTranslation.X = PaneWidthValue;
    }

    internal event EventHandler? Dismissed;
    /// <summary>参数被改动并落盘后触发，外壳据此刷新主页的启动参数摘要。</summary>
    internal event EventHandler? ParamsChanged;

    internal bool IsOpen => _isOpen;

    private string Text(string key) => _text(key);

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        PaneHeading.Text = Text("paramsFlyoutHeading");
        ResLabel.Text = Text("launchParamsResolution");
        DlssLabel.Text = Text("launchParamsDlss");
        RayTracingLabel.Text = Text("launchParamsRayTracing");
        TextureQualityLabel.Text = Text("launchParamsTextureQuality");
        VSyncLabel.Text = Text("launchParamsVSync");
        FgTypeLabel.Text = Text("launchParamsFramegen");
        FramegenLabel.Text = Text("launchParamsFramegenMultiplier");
        FpsLabel.Text = Text("launchParamsFpsLimit");
        SeriesSLabel.Text = Text("launchParamsSeriesSTitle");
        SeriesSHint.Text = Text("launchParamsSeriesSHint");
        ApplyHint.Text = Text("paramsFlyoutApplyHint");
        ApplyButton.Content = Text("paramsFlyoutApply");
        AutomationProperties.SetName(CloseButton, Text("close"));
        AutomationProperties.SetName(ApplyButton, Text("paramsFlyoutApply"));
        FillSelectors();
        Refresh();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft)
    {
        // 必须原地改 Color，不能替换 Resources 里的条目：
        // XAML 里的 {StaticResource} 在加载时就把 brush 对象抓走了，
        // 换字典条目只会让它们继续指向最初那个透明 brush，界面就成了「没有文字」。
        SetBrushColor("FpSurfaceBrush", surface);
        SetBrushColor("FpLineBrush", line);
        SetBrushColor("FpTitleBrush", title);
        SetBrushColor("FpTextBrush", text);
        SetBrushColor("FpMutedBrush", muted);
        SetBrushColor("FpAccentBrush", accent);
        SetBrushColor("FpAccentSoftBrush", accentSoft);

        PaneSurface.Background = (Brush)Resources["FpSurfaceBrush"];
        PaneSurface.BorderBrush = (Brush)Resources["FpLineBrush"];
        PaneHeading.Foreground = (Brush)Resources["FpTitleBrush"];
        CloseButton.Foreground = (Brush)Resources["FpMutedBrush"];
        CloseButton.FocusVisualPrimaryBrush = (Brush)Resources["FpAccentBrush"];
        CloseButton.FocusVisualSecondaryBrush = (Brush)Resources["FpAccentSoftBrush"];
        FpsValue.Foreground = (Brush)Resources["FpTextBrush"];
        FramegenHint.Foreground = (Brush)Resources["FpMutedBrush"];
        ApplyHint.Foreground = (Brush)Resources["FpMutedBrush"];
        ApplyButton.Background = (Brush)Resources["FpAccentSoftBrush"];
        ApplyButton.Foreground = (Brush)Resources["FpTitleBrush"];
        ApplyButton.FocusVisualPrimaryBrush = (Brush)Resources["FpAccentBrush"];
        ApplyButton.FocusVisualSecondaryBrush = (Brush)Resources["FpAccentSoftBrush"];
    }

    /// <summary>把资源里的 SolidColorBrush 改成目标颜色（保持对象标识不变）。</summary>
    private void SetBrushColor(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush brush && source is SolidColorBrush incoming)
            brush.Color = incoming.Color;
    }

    internal void SetReduceMotion(bool reduceMotion) => _reduceMotion = reduceMotion;

    internal void Open(Control? returnFocus, bool reduceMotion)
    {
        _returnFocus = returnFocus;
        _reduceMotion = reduceMotion;
        if (_isOpen && !_isClosing)
        {
            Refresh();
            return;
        }

        _isClosing = false;
        _isOpen = true;
        _animationGeneration++;
        Refresh();
        Visibility = Visibility.Visible;
        OverlayRoot.Opacity = 0;
        PaneTranslation.X = PaneWidthValue;
        Animate(opening: true, _animationGeneration);
        CloseButton.Focus(FocusState.Programmatic);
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

        var duration = TimeSpan.FromMilliseconds(opening ? 260 : 190);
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
        Dismissed?.Invoke(this, EventArgs.Empty);
        _returnFocus?.Focus(FocusState.Programmatic);
    }

    private void FillSelectors()
    {
        _loading = true;
        try
        {
            ResSelector.Items.Clear();
            foreach (var (key, value) in Resolutions)
                ResSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            DlssSelector.Items.Clear();
            foreach (var (key, value) in DlssModes)
                DlssSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            RayTracingSelector.Items.Clear();
            foreach (var (key, value) in RayTracingModes)
                RayTracingSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            TextureQualitySelector.Items.Clear();
            foreach (var (key, value) in TextureQualityModes)
                TextureQualitySelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            VSyncSelector.Items.Clear();
            foreach (var (key, value) in VSyncModes)
                VSyncSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            FgTypeSelector.Items.Clear();
            foreach (var (key, value) in FgTypes)
                FgTypeSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            FramegenSelector.Items.Clear();
            foreach (var (key, value) in FramegenModes)
                FramegenSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>从运行时设置回填控件；调用方保证在 UI 线程。</summary>
    internal void Refresh()
    {
        var p = LauncherRuntime.Settings.Params;
        _loading = true;
        try
        {
            SelectByValue(ResSelector, p.Res);
            SelectByValue(DlssSelector, p.Dlss);
            SelectByValue(RayTracingSelector, p.RayTracing);
            SelectByValue(TextureQualitySelector, p.TextureQuality);
            SelectByValue(VSyncSelector, p.VSync);
            SelectByValue(FgTypeSelector, p.FgType);
            FramegenSelector.SelectedIndex = Math.Max(0, Array.FindIndex(FramegenModes, m => m.Value == p.Framegen));
            FpsSlider.Value = Math.Clamp(p.Fps, 30, 1000);
            FpsValue.Text = p.Fps >= 1000 ? Text("launchParamsFpsUnlimited") : p.Fps.ToString(CultureInfo.CurrentCulture);
            SeriesSToggle.IsOn = p.SeriesS;
        }
        finally
        {
            _loading = false;
        }
        UpdateFramegenHint();
    }

    private static void SelectByValue(ComboBox combo, string value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, value, StringComparison.Ordinal))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    /// <summary>
    /// 50 系（Blackwell）原生支持 2 倍以上多帧生成，其它卡选择多倍率时会提示可能不生效。
    /// 检测不到显卡时按「未知」处理，不阻塞用户选择。
    /// </summary>
    private void UpdateFramegenHint()
    {
        int multiplier = GetFramegenMultiplier();
        if (multiplier <= 0)
        {
            FramegenHint.Text = Text("launchParamsFgMultiplierOffHint");
            return;
        }

        bool supportsMulti = LauncherGpuVendors.HasBlackwell;
        FramegenHint.Text = supportsMulti
            ? string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierOkFormat"), multiplier)
            : string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierLimitedFormat"), multiplier);
    }

    private int GetFramegenMultiplier() =>
        FramegenSelector.SelectedItem is ComboBoxItem item && item.Tag is int value ? value : 0;

    private void Res_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void Dlss_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void RayTracing_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void TextureQuality_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void VSync_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void FgType_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();

    private void Framegen_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        UpdateFramegenHint();
        CommitIfReady();
    }

    private void Fps_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_loading)
            return;
        int fps = (int)Math.Round(args.NewValue / 10) * 10;
        FpsValue.Text = fps >= 1000 ? Text("launchParamsFpsUnlimited") : fps.ToString(CultureInfo.CurrentCulture);
        CommitIfReady();
    }

    private void SeriesS_Toggled(object sender, RoutedEventArgs args) => CommitIfReady();

    private void CommitIfReady()
    {
        if (_loading)
            return;
        var settings = LauncherRuntime.Settings;
        var p = settings.Params;
        p.Res = (ResSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.Res;
        p.Dlss = (DlssSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.Dlss;
        p.RayTracing = (RayTracingSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.RayTracing;
        p.TextureQuality = (TextureQualitySelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.TextureQuality;
        p.VSync = (VSyncSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.VSync;
        p.FgType = (FgTypeSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.FgType;
        p.Framegen = GetFramegenMultiplier();
        p.Fps = (int)Math.Round(FpsSlider.Value / 10) * 10;
        p.SeriesS = SeriesSToggle.IsOn;
        // 多倍率帧生成需要运行时标记就绪，引擎侧据此决定是否下发对应开关。
        p.FramegenReady = p.Framegen > 0;
        LauncherSettingsStore.Save(settings);
        ParamsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs args) => Dismiss();

    private void CloseButton_Click(object sender, RoutedEventArgs args) => Dismiss();

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args) => Dismiss();

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || _isClosing)
            return;
        args.Handled = true;
        Dismiss();
    }
}
