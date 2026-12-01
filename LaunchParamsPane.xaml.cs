using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// Launch parameters: the picture-quality switches the launcher appends to the
/// game argv, plus free-form <c>--set</c> pairs and extra arguments.
/// </summary>
public sealed partial class LaunchParamsPane : UserControl
{
    private Storyboard? _entranceStoryboard;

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

    private static readonly (string Key, string Value)[] FramegenModes =
    [
        ("launchParamsFgAuto", "auto"),
        ("launchParamsFgDlss", "dlss"),
        ("launchParamsFgFsr", "fsr"),
        ("launchParamsFgOff", "off"),
    ];

    private Func<string, string> _loc = key => key;
    private bool _loading = true;

    public LaunchParamsPane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _loc = text.Get;
        PictureTitle.Text = _loc("launchParamsPictureTitle");
        PictureHint.Text = _loc("launchParamsPictureHint");
        ResLabel.Text = _loc("launchParamsResolution");
        DlssLabel.Text = _loc("launchParamsDlss");
        FramegenLabel.Text = _loc("launchParamsFramegen");
        FpsLabel.Text = _loc("launchParamsFpsLimit");
        SeriesSTitle.Text = _loc("launchParamsSeriesSTitle");
        SeriesSHint.Text = _loc("launchParamsSeriesSHint");
        ExtraSetsTitle.Text = _loc("launchParamsSetsTitle");
        ExtraSetsHint.Text = _loc("launchParamsSetsHint");
        ExtraArgsTitle.Text = _loc("launchParamsArgsTitle");
        ExtraArgsHint.Text = _loc("launchParamsArgsHint");
        PreviewTitle.Text = _loc("launchParamsPreviewTitle");
        AddSetButton.Content = _loc("launchParamsAddSet");
        ApplySilentLocalization();
        ApplySeriesSRetryLocalization();
        FillSelectors();
        Refresh();
    }

    private void FillSelectors()
    {
        _loading = true;
        ResSelector.Items.Clear();
        foreach (var (key, value) in Resolutions)
            ResSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        DlssSelector.Items.Clear();
        foreach (var (key, value) in DlssModes)
            DlssSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        FramegenSelector.Items.Clear();
        foreach (var (key, value) in FramegenModes)
            FramegenSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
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
        ((SolidColorBrush)Resources["PaneBadgeBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [ResSelector, DlssSelector, FramegenSelector, FpsBox, SeriesSToggle, SeriesSRetryToggle,
            SilentToggle, SilentDetectButton, SilentPickButton, SilentResetButton,
            NewSetName, NewSetValue, AddSetButton, ExtraArgsBox];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        var parameters = settings.Params;
        _loading = true;
        SelectByValue(ResSelector, parameters.Res);
        SelectByValue(DlssSelector, parameters.Dlss);
        SelectByValue(FramegenSelector, parameters.FgType);
        FpsBox.Value = parameters.Fps;
        SeriesSToggle.IsOn = parameters.SeriesS;
        ExtraArgsBox.Text = string.Join(Environment.NewLine, parameters.ExtraArgs);
        _loading = false;
        RebuildSets();
        RefreshSilent();
        SyncSeriesSRetry();
        UpdatePreview();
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

    private void RebuildSets()
    {
        SetsList.Children.Clear();
        var sets = LauncherRuntime.Settings.Params.ExtraSets;
        if (sets.Count == 0)
        {
            SetsList.Children.Add(new TextBlock
            {
                Text = _loc("launchParamsSetsEmpty"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Resources["PaneMutedBrush"],
            });
            return;
        }

        foreach (var entry in sets.ToList())
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var toggle = new CheckBox { IsChecked = entry.Enabled, MinWidth = 0 };
            var name = new TextBox { Text = entry.Name, IsReadOnly = true };
            var value = new TextBox { Text = entry.Value };
            var remove = new Button { Content = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons"), MinHeight = 30, Padding = new Thickness(8, 2, 8, 2) };
            toggle.Click += (_, _) =>
            {
                entry.Enabled = toggle.IsChecked == true;
                LauncherRuntime.Save();
                UpdatePreview();
            };
            value.LostFocus += (_, _) =>
            {
                entry.Value = value.Text;
                LauncherRuntime.Save();
                UpdatePreview();
            };
            remove.Click += (_, _) =>
            {
                LauncherRuntime.Settings.Params.ExtraSets.Remove(entry);
                LauncherRuntime.Save();
                RebuildSets();
                UpdatePreview();
            };
            AutomationProperties.SetName(toggle, entry.Name);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(value, 2);
            Grid.SetColumn(remove, 3);
            row.Children.Add(toggle);
            row.Children.Add(name);
            row.Children.Add(value);
            row.Children.Add(remove);
            SetsList.Children.Add(row);
        }
    }

    private void Res_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (ResSelector.SelectedItem is ComboBoxItem { Tag: string tag } && tag.Length > 0)
            LauncherRuntime.Settings.Params.Res = tag;
        LauncherRuntime.Save();
        UpdatePreview();
    }

    private void Dlss_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (DlssSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Params.Dlss = tag;
        LauncherRuntime.Save();
        UpdatePreview();
    }

    private void Framegen_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (FramegenSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Params.FgType = tag;
        LauncherRuntime.Save();
        UpdatePreview();
    }

    private void Fps_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        LauncherRuntime.Settings.Params.Fps = (int)Math.Clamp(args.NewValue, 0, 100000);
        LauncherRuntime.Save();
        UpdatePreview();
    }

    private void SeriesS_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Params.SeriesS = SeriesSToggle.IsOn;
        LauncherRuntime.Save();
        UpdatePreview();
    }

    private void ExtraArgs_LostFocus(object sender, RoutedEventArgs args)
    {
        var lines = (ExtraArgsBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        LauncherRuntime.Settings.Params.ExtraArgs = lines;
        LauncherRuntime.Save();
        UpdatePreview();
    }

    private void AddSet_Click(object sender, RoutedEventArgs args)
    {
        string name = (NewSetName.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            PreviewStatus.Text = _loc("launchParamsSetNameRequired");
            return;
        }
        string value = (NewSetValue.Text ?? string.Empty).Trim();
        LauncherRuntime.Settings.Params.ExtraSets.Add(new LaunchSetEntry
        {
            Name = name,
            Value = value.Length > 0 ? value : "1",
            Enabled = true,
        });
        LauncherRuntime.Save();
        NewSetName.Text = string.Empty;
        NewSetValue.Text = string.Empty;
        PreviewStatus.Text = string.Empty;
        RebuildSets();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is null)
        {
            PreviewValue.Text = _loc("launchParamsPreviewNoRepo");
            PreviewStatus.Text = string.Empty;
            return;
        }
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is null)
        {
            PreviewValue.Text = _loc("launchParamsPreviewNotInstalled");
            PreviewStatus.Text = string.Empty;
            return;
        }

        try
        {
            string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
            var plan = LauncherLaunch.BuildLaunch(adapter, settings, installed, LauncherRuntime.GameExePath(), cacheDir);
            PreviewValue.Text = string.Join(Environment.NewLine,
                new[] { $"\"{plan.Exe}\" {string.Join(' ', plan.Args.Select(Quote))}" }
                    .Concat(plan.Env.Select(pair => $"{pair.Key}={pair.Value}")));
            PreviewStatus.Text = plan.Notes.Count > 0 ? string.Join(" · ", plan.Notes) : string.Empty;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            PreviewValue.Text = error.Message;
            PreviewStatus.Text = string.Empty;
        }
    }

    private static string Quote(string value) =>
        value.Length > 0 && !value.Any(char.IsWhiteSpace) ? value : $"\"{value}\"";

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
