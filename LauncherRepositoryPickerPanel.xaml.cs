using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

/// <summary>
/// The repository chooser overlay. It replaces the stock ComboBox drop-down with a
/// sheet that lists the deployable projects' icon, name, archive summary and GPU
/// brand tags, with search plus NVIDIA / AMD / Intel brand chips on top.
/// Rows come from the vi.ramirinko.top engineering archive joined with the adapter
/// registry, so the list works offline too; only repos the adapter catalogue can
/// actually deploy are listed.
/// </summary>
public sealed partial class LauncherRepositoryPickerPanel : UserControl
{
    internal sealed record PickerItem(
        string Repo,
        string Title,
        string Summary,
        string IconPath,
        bool Installed,
        bool Deployable,
        bool Buildable,
        int Stars,
        string Version,
        IReadOnlyList<string> Brands);

    private readonly List<PickerItem> _items = [];
    private readonly Dictionary<string, ToggleButton> _brandButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _brands = new(StringComparer.OrdinalIgnoreCase);
    private LauncherText _text = null!;
    private bool _rebuilding;
    private Storyboard? _sheetStoryboard;
    private bool _closing;
    private int _animationGeneration;
    /// <summary>遮罩最终不透明度：够暗能压住背景，又不至于让面板像模态对话框。</summary>
    private const double ScrimTargetOpacity = 0.10;
    /// <summary>面板收起时下滑的距离，与 XAML 里的初始 Y 保持一致。</summary>
    private const double SheetClosedOffset = 12;
    private Brush _surfaceBrush = null!;
    private Brush _lineBrush = null!;
    private Brush _textBrush = null!;
    private Brush _mutedBrush = null!;
    private Brush _accentBrush = null!;
    private Brush _accentSoftBrush = null!;

    internal event EventHandler<string>? RepositoryChosen;
    internal event EventHandler? Dismissed;

    /// <summary>
    /// 由外壳写入的系统“减少动画”设置。为 true 时所有过渡直接落到终态，
    /// 既不播放 Storyboard 也不做行错峰入场。
    /// </summary>
    internal bool ReduceMotion { get; set; }

    public LauncherRepositoryPickerPanel()
    {
        InitializeComponent();
        ReadPalette();
        BuildBrandFilters();
        LoadSavedBrands();
    }

    internal string SelectedRepo { get; private set; } = string.Empty;

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        SearchBox.PlaceholderText = _text.Get("repositoryPickerSearch");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        BrandFilterLabel.Text = GetText("repositoryPickerFilterGpu", "显卡品牌");
        AutomationProperties.SetName(BrandFilterPanel, BrandFilterLabel.Text);
        RebuildRows();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _surfaceBrush = surface;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;
        Resources["PanelSurfaceBrush"] = surface;
        Resources["PanelLineBrush"] = line;
        Resources["PanelTextBrush"] = text;
        Resources["PanelMutedBrush"] = muted;
        Resources["PanelAccentBrush"] = accent;
        Resources["PanelAccentSoftBrush"] = accentSoft;

        // XAML 里的 {StaticResource} 只在加载时解析一次，改资源字典不会重画已有属性，
        // 所以外壳按钮和面板都要在这里把画刷真正写到元素上。
        Sheet.Background = surface;
        Sheet.BorderBrush = line;
        SearchBox.Background = surface;
        SearchBox.BorderBrush = line;
        SearchBox.Foreground = text;
        SummaryText.Foreground = muted;
        UpdatedText.Foreground = muted;
        BrandFilterLabel.Foreground = muted;
        foreach (var row in RowsPanel.Children.OfType<LauncherRepositoryPickerRow>())
            row.ApplyPalette(surface, line, text, muted, accent, accentSoft);
    }

    /// <summary>Rebuild the item source from the catalogue, keeping the current selection.</summary>
    internal void Load(string? preferredRepo)
    {
        var catalog = LauncherRuntime.Catalog;
        // 只列出可部署的仓库：适配清单声明了可直接部署的构建产物。
        var projects = catalog.DeployableProjects();
        var summary = catalog.Summary();

        _items.Clear();
        foreach (var project in projects)
        {
            _items.Add(new PickerItem(
                project.Repo,
                project.Title.Length > 0 ? project.Title : project.Repo,
                project.Summary.Length > 0 ? project.Summary : project.StatusLabel,
                project.IconPath,
                project.Installed,
                project.Deployable,
                project.Buildable,
                project.Stars,
                project.InstalledVersion,
                project.Brands));
        }

        // 当前选择即使不在可部署列表里（例如从源码编译部署的端口）也要保住，
        // 否则会被悄悄换成别的仓库。
        bool keepSelection = preferredRepo is { Length: > 0 } &&
                             (_items.Any(item => Same(item.Repo, preferredRepo)) ||
                              catalog.Find(preferredRepo) is not null);
        if (keepSelection)
            SelectedRepo = preferredRepo!;
        else if (SelectedRepo.Length == 0 || !_items.Any(item => Same(item.Repo, SelectedRepo)))
            SelectedRepo = FirstSelectable();

        SummaryText.Text = string.Format(CultureInfo.CurrentCulture,
            _text.Get("repositoryPickerSummary"), summary.Total, summary.Deployable, summary.Installed);
        UpdatedText.Text = DescribeUpdatedAt(catalog);
        // 由调用方决定这次重建要不要做入场动画：Show 走错峰入场，其它场景直接静态重建。
        RebuildRows(animate: _animateNextBuild);
        _animateNextBuild = false;
    }

    /// <summary>由 <see cref="Show"/> 置位，让紧跟其后的 <see cref="Load"/> 重建行时带入場动画。</summary>
    private bool _animateNextBuild;

    internal void Show(string? preferredRepo)
    {
        // 已经打开时只重载数据，不重放整套打开动画，否则连点按钮会闪。
        bool alreadyOpen = Visibility == Visibility.Visible && !_closing;
        _closing = false;
        _animationGeneration++;
        _animateNextBuild = !alreadyOpen;
        Load(preferredRepo);
        SearchBox.Text = string.Empty;
        Visibility = Visibility.Visible;
        if (alreadyOpen)
        {
            Scrim.Opacity = ScrimTargetOpacity;
            SheetScale.ScaleX = SheetScale.ScaleY = 1;
            SheetMotion.Y = 0;
        }
        else
        {
            AnimateSheet(opening: true, _animationGeneration);
        }
        SearchBox.Focus(FocusState.Programmatic);
    }

    internal void Dismiss()
    {
        if (Visibility != Visibility.Visible || _closing)
            return;
        _closing = true;
        AnimateSheet(opening: false, ++_animationGeneration);
    }

    /// <summary>
    /// 打开/关闭过渡：遮罩淡入淡出 + 面板下滑上滑 + 轻微缩放。
    /// 关闭时先跑动画再 Collapsed，并且只触发一次 Dismissed。
    /// </summary>
    private void AnimateSheet(bool opening, int generation)
    {
        _sheetStoryboard?.Stop();
        _sheetStoryboard = null;

        if (ReduceMotion)
        {
            ApplySheetState(opening);
            CompleteSheetAnimation(opening, generation);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 220 : 170);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();

        var scrimFade = new DoubleAnimation
        {
            From = Scrim.Opacity,
            To = opening ? ScrimTargetOpacity : 0,
            Duration = duration,
            EasingFunction = easing,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(scrimFade, Scrim);
        Storyboard.SetTargetProperty(scrimFade, "Opacity");
        storyboard.Children.Add(scrimFade);

        var slide = new DoubleAnimation
        {
            From = SheetMotion.Y,
            To = opening ? 0 : SheetClosedOffset,
            Duration = duration,
            EasingFunction = easing,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(slide, SheetMotion);
        Storyboard.SetTargetProperty(slide, "Y");
        storyboard.Children.Add(slide);

        var scale = new DoubleAnimation
        {
            From = opening ? 0.97 : 1,
            To = opening ? 1 : 0.97,
            Duration = duration,
            EasingFunction = easing,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(scale, SheetScale);
        Storyboard.SetTargetProperty(scale, "ScaleY");
        storyboard.Children.Add(scale);

        var scaleX = new DoubleAnimation
        {
            From = opening ? 0.97 : 1,
            To = opening ? 1 : 0.97,
            Duration = duration,
            EasingFunction = easing,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(scaleX, SheetScale);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        storyboard.Children.Add(scaleX);

        storyboard.Completed += (_, _) => CompleteSheetAnimation(opening, generation);
        _sheetStoryboard = storyboard;
        storyboard.Begin();
    }

    private void ApplySheetState(bool open)
    {
        Scrim.Opacity = open ? ScrimTargetOpacity : 0;
        SheetMotion.Y = open ? 0 : SheetClosedOffset;
        SheetScale.ScaleX = SheetScale.ScaleY = open ? 1 : 0.97;
    }

    private void CompleteSheetAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration)
            return;

        if (opening)
        {
            ApplySheetState(open: true);
            return;
        }

        ApplySheetState(open: false);
        _sheetStoryboard = null;
        Visibility = Visibility.Collapsed;
        _closing = false;
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private string FirstSelectable()
    {
        var installed = _items.FirstOrDefault(item => item.Installed);
        if (installed is not null)
            return installed.Repo;
        var deployable = _items.Where(item => item.Deployable)
            .OrderByDescending(item => item.Stars)
            .FirstOrDefault();
        return deployable?.Repo ?? _items.FirstOrDefault()?.Repo ?? string.Empty;
    }

    /// <summary>
    /// 品牌筛选：勾选的品牌之间是“或”，没打标的仓库按通用条目处理、始终显示。
    /// 官网卡片默认不过滤，这里若按官网的严格同组匹配，未标品牌的仓库会在首次启动
    /// 就被本机显卡默认勾选挡掉，所以未标品牌的仓库一律保留。
    /// </summary>
    private bool MatchesBrand(PickerItem item) =>
        _brands.Count == 0 || item.Brands.Count == 0 || item.Brands.Any(_brands.Contains);

    private static bool MatchesSearch(PickerItem item, string query) =>
        query.Length == 0 ||
        item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Repo.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Summary.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void RebuildRows(bool animate = false)
    {
        if (_text is null)
            return;

        _rebuilding = true;
        RowsPanel.Children.Clear();

        string query = SearchBox.Text?.Trim() ?? string.Empty;
        var visible = _items
            .Where(item => MatchesBrand(item) && MatchesSearch(item, query))
            .OrderByDescending(item => item.Installed)
            .ThenByDescending(item => item.Stars)
            .ThenBy(item => item.Repo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (visible.Count == 0)
        {
            RowsPanel.Children.Add(new TextBlock
            {
                Text = _text.Get("repositoryPickerEmpty"),
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 16, 6, 16),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }
        else
        {
            int index = 0;
            foreach (var item in visible)
            {
                var row = new LauncherRepositoryPickerRow(item.Repo, item.Title, item.Summary, item.Installed,
                    item.Deployable, item.Buildable, item.Stars, item.Brands)
                {
                    IsSelected = Same(item.Repo, SelectedRepo),
                };
                row.ApplyPalette(_surfaceBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush, _accentSoftBrush);
                row.ApplyStatusText(DescribeStatus(item));
                row.SetIcon(item.IconPath);
                row.Selected += RepositoryRow_Selected;
                RowsPanel.Children.Add(row);
                // 只在面板刚打开时做错峰入场；搜索框每次按键都会重建行，打字时不该有动画。
                if (animate)
                    AnimateRowEntrance(row, index);
                index++;
            }
        }

        _rebuilding = false;
    }

    /// <summary>
    /// 行错峰入场：透明度 0→1、Y 6→0，每行 18ms，延迟封顶 120ms。
    /// 封顶是为了长列表不会出现“最后一行等半秒才出现”的拖沓感。
    /// </summary>
    private void AnimateRowEntrance(UIElement row, int index)
    {
        if (ReduceMotion)
            return;

        var translation = new TranslateTransform { Y = 6 };
        row.RenderTransform = translation;
        row.Opacity = 0;
        var delay = TimeSpan.FromMilliseconds(Math.Min(index * 18, 120));
        var storyboard = new Storyboard();

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            BeginTime = delay,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, row);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var move = new DoubleAnimation
        {
            From = 6,
            To = 0,
            BeginTime = delay,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(move, translation);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);

        storyboard.Begin();
    }

    private string DescribeStatus(PickerItem item)
    {
        if (item.Installed)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), item.Version);
        if (item.Deployable)
            return item.Stars > 0
                ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowAvailable"), item.Stars)
                : _text.Get("repositoryRowAvailableNoStars");
        if (item.Buildable)
            return _text.Get("repositoryRowBuildOnly");
        return _text.Get("repositoryRowUnavailable");
    }

    private void RepositoryRow_Selected(object? sender, string repo)
    {
        if (_rebuilding || sender is not LauncherRepositoryPickerRow)
            return;
        SelectedRepo = repo;
        Dismiss();
        RepositoryChosen?.Invoke(this, repo);
    }
    private static string DescribeUpdatedAt(LauncherCatalog catalog)
    {
        try
        {
            var meta = catalog.CacheMeta();
            if (DateTime.TryParse(meta.FetchedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                    out var fetched))
                return fetched.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
        }
        catch (Exception error) when (error is IOException or FormatException or ArgumentException)
        {
        }
        return string.Empty;
    }

    internal static ImageSource? LoadIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            if (!File.Exists(path))
                return null;
            var image = new BitmapImage { DecodePixelWidth = 64 };
            image.UriSource = new Uri(Path.GetFullPath(path));
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or UriFormatException)
        {
            return null;
        }
    }

    /// <summary>带兜底的词条读取：字符串表里还没有这条时先用简中原文，不把 key 显示给用户。</summary>
    private string GetText(string key, string fallback)
    {
        string localized = _text.Get(key);
        return string.IsNullOrWhiteSpace(localized) || localized == key ? fallback : localized;
    }

    private void ReadPalette()
    {
        _surfaceBrush = (Brush)Resources["PanelSurfaceBrush"];
        _lineBrush = (Brush)Resources["PanelLineBrush"];
        _textBrush = (Brush)Resources["PanelTextBrush"];
        _mutedBrush = (Brush)Resources["PanelMutedBrush"];
        _accentBrush = (Brush)Resources["PanelAccentBrush"];
        _accentSoftBrush = (Brush)Resources["PanelAccentSoftBrush"];
    }

    /// <summary>NVIDIA / AMD / Intel 三枚品牌筛选按钮，显示名与官网标签一致。</summary>
    private void BuildBrandFilters()
    {
        foreach (string brand in LauncherRepositoryBrands.Order)
        {
            var button = new ToggleButton
            {
                Content = LauncherRepositoryBrands.LabelOf(brand),
                Tag = brand,
                FontSize = 11,
                MinWidth = 0,
                MinHeight = 26,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(6),
            };
            AutomationProperties.SetName(button, LauncherRepositoryBrands.LabelOf(brand));
            button.Click += BrandFilter_Click;
            _brandButtons[brand] = button;
            BrandFilterPanel.Children.Add(button);
        }
    }

    /// <summary>首次启动按本机显卡品牌勾选；之后一律用用户保存过的选择。</summary>
    private void LoadSavedBrands()
    {
        _brands.Clear();
        foreach (string brand in LauncherRepositoryFilterStore.SelectedBrands)
            _brands.Add(brand);
        SyncBrandButtons();
    }

    private void SyncBrandButtons()
    {
        foreach (var (brand, button) in _brandButtons)
            button.IsChecked = _brands.Contains(brand);
    }

    private void BrandFilter_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton button || button.Tag is not string brand)
            return;
        if (button.IsChecked == true)
            _brands.Add(brand);
        else
            _brands.Remove(brand);
        LauncherRepositoryFilterStore.SaveUserBrands(_brands);
        RebuildRows();
    }

    private void Scrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        Dismiss();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_rebuilding || _text is null)
            return;
        RebuildRows();
    }

    /// <summary>Escape closes the sheet without changing the selection.</summary>
    internal void HandleKey(Windows.System.VirtualKey key)
    {
        if (key == Windows.System.VirtualKey.Escape)
            Dismiss();
    }
}
