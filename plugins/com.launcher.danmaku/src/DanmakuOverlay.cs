using System.Globalization;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherV.Danmaku;

/// <summary>
/// 浮层外壳：一个「弹」按钮（展开后向左拉成一条控制条）+ 弹幕画布。
///
/// 位置是**固定**的：贴在主页控制面板（仓库选择器那一块）上方、与它右缘对齐，
/// 按窗口尺寸算，不记忆、不可拖动。这些常数全部来自 `MainWindow.xaml` 的设计稿
/// （`ScaledContent` 1280×720 + `BottomDock` 边距 + `ControlPanel` 行高），
/// 换算到浮层坐标只需要按 宽/1280、高/720 两个比例缩一次。
///
/// 跟画布的关系没变：这里只通过 <see cref="DanmakuCanvas.Root"/> 跟它打交道，
/// 用 <see cref="TranslateTransform"/> + <see cref="UIElement.Clip"/> 把出弹原点
/// 挪到控制条旁边，画布一行都不用改。
/// </summary>
internal sealed class DanmakuOverlay : IDisposable
{
    // —— 设计稿常数（都在 1280×720 的 ScaledContent 坐标系里） ——

    /// <summary>设计稿宽（`ScaledContent` Width）。</summary>
    private const double StageWidth = 1280;

    /// <summary>设计稿高（`ScaledContent` Height）。</summary>
    private const double StageHeight = 720;

    /// <summary>`BottomDock` 的右边距与下边距（`Margin="31,0,22,22"`）。</summary>
    private const double DockMarginRight = 22;

    private const double DockMarginBottom = 22;

    /// <summary>
    /// 控制面板顶边 / 浮层高度。
    ///
    /// 设计稿里是 (720 − 22 − (46+8+74)) / 720 = 0.7917，但浮层这一层比舞台低一截
    /// （舞台把标题条那一带也算进去了，浮层只覆盖标题条以下的客户区），换算过来实测是 0.64：
    /// 1280×720 窗口、DPI 1.5 下量到仓库控件顶边 ≈ 674 物理像素，而浮层高 424 DIP、
    /// 控制条底边要落在它上方 8 DIP —— 0.761 时控制条会压在仓库控件第一行上，0.64 才干净。
    /// 窗口尺寸变了按比例走；标题条是固定高度，所以超大窗口下会略微偏高，可接受。
    /// </summary>
    private const double ControlPanelTopFraction = 0.64;

    /// <summary>
    /// 控制面板右缘 / 浮层宽度。设计稿 1258/1280 = 0.9828，实测 0.973
    /// （同上一次测量：(708 + 517) / 1.5 / 839）。
    /// </summary>
    private const double ControlPanelRightFraction = 0.973;

    /// <summary>`ControlPanel` 第一行高度（`RowDefinition Height="46"`）。</summary>
    private const double ControlPanelRowTop = 46;

    /// <summary>`ControlPanel` 的行间距（`RowSpacing="8"`）。</summary>
    private const double ControlPanelRowGap = 8;

    /// <summary>`ControlPanel` 第二行高度（`RowDefinition Height="74"`）。</summary>
    private const double ControlPanelRowBottom = 74;

    /// <summary>控制条与控制面板之间留的空隙，取值跟 `ControlPanel` 的行间距一致。</summary>
    private const double DockGap = 8;

    // —— 运行期常数 ——

    /// <summary>控制条与弹幕带之间的空隙。</summary>
    private const double BandGap = 8;

    /// <summary>弹幕带至少留这么高，否则轨道少到没法看。</summary>
    private const double MinimumBand = 90;

    /// <summary>画布顶部内边距（<c>DanmakuCanvas.TopPadding</c>），平移时扣掉它，让第一条轨道贴带子顶边。</summary>
    private const double BoardTopPadding = 10;

    /// <summary>点按区下限（逻辑像素）。设计稿缩下来可能不到 32，这里兜住。</summary>
    private const double MinimumHitArea = 32;

    /// <summary>出弹点最多左移到画布宽度的这个比例；再往左弹幕就没有行进空间了。</summary>
    private const double MinimumSpawnFraction = 0.45;

    private readonly IOverlayContext _context;
    private readonly DanmakuCanvas _board;
    private readonly DanmakuActions _actions;

    private readonly Canvas _root = new();

    /// <summary>裁剪窗口：不带背景，因此除了控制条之外整块浮层都不吃鼠标。</summary>
    private readonly Canvas _boardWindow = new() { IsHitTestVisible = false };

    /// <summary>控制条整块：左→右依次是 历史 / 输入框 / 发送 / 收起，右缘固定。</summary>
    private readonly Border _dock = new();

    private readonly StackPanel _dockRow = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly Button _historyButton = new();
    private readonly Button _toggleButton = new();
    private readonly Button _sendButton = new();

    /// <summary>常驻输入框：发弹幕最要紧的是"能直接打字"，藏进按钮弹层用户根本找不到。</summary>
    private readonly TextBox _inlineSend = new();

    private readonly TranslateTransform _boardShift = new();

    /// <summary>
    /// 展开时盖在弹幕区上的透明命中层。画布本身是 IsHitTestVisible=false（不挡主页的前提），
    /// 所以"点在哪条弹幕上"只能靠这一层收点击，再问画布要命中结果。
    /// </summary>
    private readonly Border _tapLayer = new()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        IsHitTestVisible = false,
    };

    private readonly CancellationTokenSource _lifetime = new();

    private DispatcherQueueTimer? _mentionDebounce;
    private readonly DispatcherQueue? _dispatcher;

    private double _width;
    private double _height;
    private double _dockWidth = 120;
    private double _dockHeight = 34;
    private bool _expanded;
    private bool _disposed;

    private Flyout? _historyFlyout;
    private Flyout? _mentionFlyout;
    private StackPanel? _historyList;
    private TextBlock? _historyStatus;
    private StackPanel? _mentionList;
    private readonly List<int> _pendingMentions = [];

    internal DanmakuOverlay(IOverlayContext context, DanmakuCanvas board, DanmakuActions actions)
    {
        _context = context;
        _board = board;
        _actions = actions;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _width = Math.Max(0, context.Width);
        _height = Math.Max(0, context.Height);

        _root.Width = _width;
        _root.Height = _height;
        // 根节点故意不设 Background：Canvas 没有背景就不参与命中测试，空白处的点击会
        // 落回下面的主界面。浮层容器是整窗大小的，这一条是「不挡主页」的关键。
        _root.Children.Add(_boardWindow);
        _root.Children.Add(_tapLayer);
        _boardWindow.Children.Add(_board.Root);
        _board.Root.RenderTransform = _boardShift;

        BuildDock();
        _root.Children.Add(_dock);

        context.GeometryChanged += (_, args) => OnGeometryChanged(args.Width, args.Height);
        LayoutEverything();

        SetExpanded(false);
        // 按钮要能点，就得让宿主把整块容器的命中测试打开；打开之后仍然只有控制条吃得到
        // 鼠标（画布层 IsHitTestVisible=false、根节点没有背景）。
        context.SetHitTestVisible(true);
        _context.Log.Info($"弹幕按钮就位：{_width:0}×{_height:0}，贴在控制面板上方（右缘对齐）");
    }

    internal FrameworkElement Root => _root;

    /// <summary>展开 / 收起状态变了。插件据此决定要不要暂停画布（最小化与收起是同一个开关）。</summary>
    internal event EventHandler? StateChanged;

    /// <summary>当前是展开（看弹幕）还是收起（只剩按钮）。</summary>
    internal bool Expanded => _expanded;

    /// <summary>
    /// 展开 / 收起。收起时只把画布层藏起来，暂停由插件统一算（它还要叠加「最小化」这一条），
    /// 所以这里只管可见性与按钮样式 —— 两份 <c>SetPaused</c> 会互相打架。
    /// </summary>
    internal void SetExpanded(bool expanded)
    {
        if (_disposed)
            return;

        _expanded = expanded;
        _toggleButton.Content = expanded
            ? Text("pluginsDanmakuCollapse", "收起")
            : Text("pluginsDanmakuBubble", "弹");
        // UIA 的 Name 跟着状态走，否则展开后读屏/自动化还念「弹」。
        AutomationProperties.SetName(_toggleButton, (string)_toggleButton.Content);

        _historyButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _inlineSend.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _sendButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;

        _boardWindow.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        // 只有展开时才收点击（用于点气泡点赞）；收起后必须放行，否则会把主页的点击吃掉。
        _tapLayer.IsHitTestVisible = expanded;

        RefreshSendAvailability();
        LayoutEverything();
        _context.Log.Info(expanded ? "弹幕展开（向左拉长，右缘固定）" : "弹幕收起（按钮保留，流不断）");

        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            // 订阅方（插件）自己抛错不该影响按钮状态。
            _context.Log.Error("展开状态通知失败", error);
        }
    }

    internal void Toggle() => SetExpanded(!_expanded);

    /// <summary>设置变了（菜单里开了 allowSend）：重排一次，让输入框与发送按钮的可用状态跟上。</summary>
    internal void ApplySettings()
    {
        if (_disposed)
            return;
        RefreshSendAvailability();
        LayoutEverything();
    }

    // —— 构建 ——

    private void BuildDock()
    {
        // 顺序就是屏幕上的顺序：左 → 右 = 历史 / 输入框 / 发送 / 收起。
        StyleDockButton(_historyButton, null);
        _historyButton.Content = new FontIcon
        {
            // ↑：Segoe MDL2 / Fluent 里都是"上箭头"。字体栈照 agent.md 写全，
            // 运行时外壳会按窗口风格覆盖成 Fluent 或纯 MDL2。
            Glyph = "\uE110",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        };
        AutomationProperties.SetAutomationId(_historyButton, "DanmakuHistoryButton");
        // 图标按钮没有文字，Name 必须给，自动化与读屏都靠它。
        AutomationProperties.SetName(_historyButton, Text("pluginsDanmakuHistory", "历史"));
        _historyButton.Click += (_, _) => ShowHistory();
        _historyButton.Visibility = Visibility.Collapsed;

        _inlineSend.PlaceholderText = Text("pluginsDanmakuSendPlaceholder", "发一条弹幕（1–60 字）");
        _inlineSend.MinWidth = 150;
        _inlineSend.Width = 190;
        _inlineSend.MinHeight = 28;
        _inlineSend.FontSize = 12;
        _inlineSend.AcceptsReturn = false;
        _inlineSend.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_inlineSend, "DanmakuSendInput");
        _inlineSend.TextChanged += (_, _) => ScheduleMentionSearch();
        _inlineSend.KeyDown += async (_, args) =>
        {
            if (args.Key is not Windows.System.VirtualKey.Enter)
                return;
            args.Handled = true;
            await SendInlineAsync().ConfigureAwait(true);
        };

        StyleDockButton(_sendButton, Text("pluginsDanmakuSend", "发送"));
        AutomationProperties.SetAutomationId(_sendButton, "DanmakuSendButton");
        _sendButton.Click += async (_, _) => await SendInlineAsync().ConfigureAwait(true);
        _sendButton.Visibility = Visibility.Collapsed;

        StyleDockButton(_toggleButton, Text("pluginsDanmakuBubble", "弹"));
        AutomationProperties.SetAutomationId(_toggleButton, "DanmakuBubbleButton");
        AutomationProperties.SetName(_toggleButton, Text("pluginsDanmakuBubble", "弹"));
        _toggleButton.Click += (_, _) => Toggle();

        _dockRow.Children.Add(_historyButton);
        _dockRow.Children.Add(_inlineSend);
        _dockRow.Children.Add(_sendButton);
        _dockRow.Children.Add(_toggleButton);

        _dock.Child = _dockRow;
        _dock.Padding = new Thickness(3);
        _dock.BorderThickness = new Thickness(1);
        _dock.Background = _context.Brush("SurfaceBrush");
        _dock.BorderBrush = _context.Brush("LineBrush");
        AutomationProperties.SetAutomationId(_dock, "DanmakuDock");

        _tapLayer.Tapped += OnTapLayerTapped;

        if (_dispatcher is not null)
        {
            _mentionDebounce = _dispatcher.CreateTimer();
            _mentionDebounce.Interval = TimeSpan.FromMilliseconds(300);
            _mentionDebounce.IsRepeating = false;
            _mentionDebounce.Tick += OnMentionDebounceElapsed;
        }
    }

    /// <summary>这一步只做"透明底 + 跟随调色板"；图标/文字由调用方给。</summary>
    private void StyleDockButton(Button button, string? label)
    {
        if (label is not null)
            button.Content = label;
        button.Padding = new Thickness(8, 3, 8, 3);
        button.MinHeight = 28;
        button.BorderThickness = new Thickness(0);
        button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Foreground = _context.Brush("TextBrush");
        button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        button.UseSystemFocusVisuals = true;
    }

    private void RefreshSendAvailability()
    {
        bool allowed = _actions.SendEnabled;
        // 输入框与发送按钮一起跟着 allowSend 走：关着的时候灰掉，但不藏起来，
        // 用户看得见入口、也知道为什么点不动。
        _inlineSend.IsEnabled = allowed;
        _sendButton.IsEnabled = allowed;
        string hint = allowed
            ? Text("pluginsDanmakuSend", "发送")
            : Text("pluginsDanmakuSendOff", "发送已关闭：在 设置 → 插件 → ⋯ → 允许发送 里打开");
        AutomationProperties.SetHelpText(_sendButton, hint);
        AutomationProperties.SetHelpText(_inlineSend, hint);
    }

    // —— 几何 ——

    private void OnGeometryChanged(double width, double height)
    {
        if (_disposed || width <= 0 || height <= 0)
            return;
        if (Math.Abs(width - _width) < 0.5 && Math.Abs(height - _height) < 0.5)
            return;
        _width = width;
        _height = height;
        LayoutEverything();
    }

    /// <summary>尺寸 / 字号 / 位置 / 锚点一次算完，任何变化都从这里过。</summary>
    private void LayoutEverything()
    {
        _root.Width = _width;
        _root.Height = _height;
        _boardWindow.Width = _width;
        _boardWindow.Height = _height;
        _tapLayer.Width = _width;
        _tapLayer.Height = _height;

        // 设计稿 → 浮层坐标：Stretch=Fill 的 Viewbox，横向纵向各一个比例。
        double scaleX = _width > 0 ? _width / StageWidth : 1;
        double scaleY = _height > 0 ? _height / StageHeight : 1;
        // 字号与控件高度用一个统一比例，免得窗口比例被拉歪时字变胖。
        double scale = Math.Min(scaleX, scaleY);

        double fontSize = Math.Round(15 * scale, 1);
        double glyphSize = Math.Round(14 * scale, 1);
        double paddingX = Math.Round(10 * scale, 1);
        double paddingY = Math.Round(5 * scale, 1);
        double minSide = Math.Max(MinimumHitArea, Math.Round(46 * scale, 1));

        foreach (var button in new[] { _historyButton, _sendButton, _toggleButton })
        {
            button.FontSize = fontSize;
            button.Padding = new Thickness(paddingX, paddingY, paddingX, paddingY);
            button.MinHeight = minSide;
        }
        if (_historyButton.Content is FontIcon glyph)
            glyph.FontSize = glyphSize;

        _inlineSend.FontSize = Math.Max(10, Math.Round(13 * scale, 1));
        _inlineSend.MinHeight = Math.Max(26, minSide - Math.Round(6 * scale, 1));
        _inlineSend.Width = Math.Round(190 * scaleX, 1);

        // 量一遍才知道控制条多大；右上角定位和锚点都要这个尺寸。
        _dock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _dockWidth = Math.Max(MinimumHitArea, _dock.DesiredSize.Width);
        _dockHeight = Math.Max(MinimumHitArea, _dock.DesiredSize.Height);
        _dock.CornerRadius = CornerRadiusFor(_dockHeight);

        PlaceDock(scaleX, scaleY);
        ApplyAnchor();
        LogAnchor();
    }

    /// <summary>
    /// 圆角跟窗口风格走：外壳在 Win10 档把 <c>ControlCornerRadius</c> 写成 0，这里就必须直角。
    /// 判据和宿主 LauncherCornerStyle / 画布里的 ChipCornerRadius 一致（插件拿不到那个 internal 类型）。
    /// 圆角档给的是"圆角矩形"（6 左右），不是胶囊 —— 用户要的是控制条那种方一点的样子。
    /// </summary>
    private static CornerRadius CornerRadiusFor(double height)
    {
        if (Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value) &&
            value is CornerRadius radius && radius.TopLeft <= 0)
            return new CornerRadius(0);
        return new CornerRadius(Math.Min(6, Math.Max(0, height / 2)));
    }

    /// <summary>
    /// 固定位置：底边贴着控制面板顶边（再让出 <see cref="DockGap"/>），右缘与控制面板右缘对齐；
    /// 展开时向左变长，右缘不动。
    ///
    /// 控制面板在设计稿里的位置：
    /// <code>
    /// 右缘 = 1280 − 22                    （BottomDock 右边距）
    /// 顶边 = 720 − 22 − (46 + 8 + 74) = 570（下边距 + 两行行高 + 行间距）
    /// </code>
    /// </summary>
    private void PlaceDock(double scaleX, double scaleY)
    {
        // 控制面板在设计稿里的顶边 = 720 − 22 − (46 + 8 + 74) = 570，右缘 = 1280 − 22 = 1258；
        // 换算到浮层坐标后实测比例是 0.761 / 0.973（见两个常数的注释）。
        double panelRight = _width * ControlPanelRightFraction;
        double panelTop = _height * ControlPanelTopFraction;

        double right = Math.Min(_width, panelRight);
        double left = Math.Max(0, right - _dockWidth);
        double bottom = panelTop - (DockGap * scaleY);
        double top = Math.Max(0, bottom - _dockHeight);

        Canvas.SetLeft(_dock, left);
        Canvas.SetTop(_dock, top);
    }

    /// <summary>
    /// 把画布平移到控制条旁边，并裁出控制条上方那条空带。
    ///
    /// 出弹点：画布自己的出弹列在 x = 画布宽度，平移 <c>tx</c> 之后落在
    /// <c>宽度 + tx</c>。取 tx = 控制条中心 − 宽度，弹幕就从按钮上方那一带长出来；
    /// 控制条靠右时最多把出弹点留在 45% 处，否则弹幕一出生就飞出屏幕。
    /// </summary>
    private void ApplyAnchor()
    {
        double left = Canvas.GetLeft(_dock);
        double top = Canvas.GetTop(_dock);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        double spawnX = Math.Max(left + _dockWidth / 2, _width * MinimumSpawnFraction);
        double shiftX = spawnX - _width;

        // 控制条固定在控制面板上方，弹幕带永远是"控制条以上的整块区域"。
        double bandTop = 0;
        double bandHeight = top - BandGap;
        if (bandHeight < MinimumBand)
        {
            // 窗口被压得太矮：退回整块区域，宁可压过控制条一次，也不要一条轨道都没有。
            bandTop = 0;
            bandHeight = _height;
        }

        _boardShift.X = shiftX;
        _boardShift.Y = bandTop - BoardTopPadding;
        _boardWindow.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, bandTop, Math.Max(0, _width), Math.Max(0, bandHeight)),
        };

        // 控制条永远压在弹幕上面，不会被飞过去的气泡盖住。
        Canvas.SetZIndex(_dock, 10);
        Canvas.SetZIndex(_boardWindow, 0);
    }

    private void LogAnchor()
    {
        double left = Canvas.GetLeft(_dock);
        double top = Canvas.GetTop(_dock);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        double spawnX = Math.Max(left + _dockWidth / 2, _width * MinimumSpawnFraction);
        _context.Log.Info(string.Format(CultureInfo.InvariantCulture,
            "锚点：控制条 ({0:0},{1:0} 宽 {2:0}×高 {3:0}) · 出弹 x={4:0} · 弹幕带 0–{5:0}（画布 {6:0}×{7:0}）",
            left, top, _dockWidth, _dockHeight, spawnX, Math.Max(0, top - BandGap), _width, _height));
    }

    /// <summary>
    /// 展开时点弹幕区：问画布「这一点命中了哪条」，命中了就去点赞。
    /// 画布自己是 IsHitTestVisible=false（那是"不挡主页"的前提），
    /// 所以这里用一层透明 Border 收点击，再把坐标换算到画布坐标系。
    /// </summary>
    private async void OnTapLayerTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
    {
        if (_disposed || !_expanded || _actions is null)
            return;

        try
        {
            var inRoot = args.GetPosition(_root);
            // 画布被 _boardShift 平移过，得反算回画布自己的坐标。
            var inBoard = _root.TransformToVisual(_board.Root).TransformPoint(inRoot);
            // 这一行是"点击到底有没有到画布"的判据：有它 = 点到了；后面没有命中行 = 位置没落在气泡上。
            _context.Log.Info(string.Format(CultureInfo.InvariantCulture,
                "气泡点击：浮层 ({0:0},{1:0}) → 画布 ({2:0},{3:0})", inRoot.X, inRoot.Y, inBoard.X, inBoard.Y));
            var hit = _board.HitTest(inBoard);
            if (hit is null)
            {
                _context.Log.Info("气泡点击：这一点没有落在任何气泡上");
                return;
            }

            _context.Log.Info($"点赞：命中弹幕 {hit.Id}");
            var result = await _actions.LikeAsync(hit.Id).ConfigureAwait(true);
            _context.Log.Info($"点赞结果：{result.Outcome}" +
                (result.Count > 0 ? $"（{result.Count}）" : string.Empty));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Info($"点赞失败：{error.GetType().Name} {error.Message}");
        }
    }

    // —— 历史 ——

    private void ShowHistory()
    {
        try
        {
            if (_historyFlyout is null)
                _historyFlyout = BuildHistoryFlyout();
            _historyFlyout.ShowAt(_historyButton);
            LoadHistoryAsync();
        }
        catch (Exception error)
        {
            _context.Log.Error("打开历史面板失败", error);
        }
    }

    private Flyout BuildHistoryFlyout()
    {
        var list = new StackPanel { Spacing = 4, MinWidth = 260, MaxWidth = 360 };
        var status = new TextBlock
        {
            FontSize = 11,
            Foreground = _context.Brush("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new StackPanel { Spacing = 6, Children = { list, status } },
        };

        _historyList = list;
        _historyStatus = status;
        status.Text = Text("pluginsDanmakuLoading", "读取中…");
        return flyout;
    }

    private async void LoadHistoryAsync()
    {
        var result = await _actions.GetHistoryAsync(12, _lifetime.Token).ConfigureAwait(true);
        if (_disposed || _historyList is null || _historyStatus is null)
            return;

        _historyList.Children.Clear();
        if (!result.Ok)
        {
            _historyStatus.Text = result.Detail;
            return;
        }
        _historyStatus.Text = result.Messages.Count == 0
            ? Text("pluginsDanmakuHistoryEmpty", "最近没有弹幕")
            : Text("pluginsDanmakuHistoryHint", "最近 50 条里取 12 条");
        foreach (var message in result.Messages.Take(12))
        {
            _historyList.Children.Add(new TextBlock
            {
                Text = message.Nickname.Length > 0 ? $"{message.Nickname}：{message.Text}" : message.Text,
                FontSize = 12,
                Foreground = _context.Brush("TextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
    }

    // —— 发送（输入框常驻，回车或「发送」按钮都走这里） ——

    private async Task SendInlineAsync()
    {
        if (_actions is null || !_actions.SendEnabled)
            return;
        string text = _inlineSend.Text.Trim();
        if (text.Length == 0)
            return;

        _inlineSend.IsEnabled = false;
        _sendButton.IsEnabled = false;
        try
        {
            var result = await _actions.SendAsync(text,
                _pendingMentions.Count > 0 ? _pendingMentions.ToArray() : null).ConfigureAwait(true);
            _context.Log.Info($"发送结果：{result.Outcome}" +
                (result.Detail.Length > 0 ? $"（{result.Detail}）" : string.Empty));
            if (result.Outcome is DanmakuSendOutcome.Sent)
            {
                _inlineSend.Text = string.Empty;
                _pendingMentions.Clear();
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Error("发送失败", error);
        }
        finally
        {
            RefreshSendAvailability();
        }
    }

    /// <summary>输入框里打 <c>@</c>：300ms 去抖后问动作层要候选，点一条就补全。</summary>
    private void ScheduleMentionSearch()
    {
        if (_dispatcher is null || _mentionDebounce is null)
            return;
        string text = _inlineSend.Text ?? string.Empty;
        if (text.LastIndexOf('@') < 0)
        {
            _mentionFlyout?.Hide();
            return;
        }
        _mentionDebounce.Stop();
        _mentionDebounce.Start();
    }

    private async void OnMentionDebounceElapsed(DispatcherQueueTimer sender, object args)
    {
        string text = _inlineSend.Text ?? string.Empty;
        int at = text.LastIndexOf('@');
        if (at < 0)
            return;
        string query = text[(at + 1)..];
        if (query.Contains(' ') || query.Length > 24)
            return;

        var result = await _actions.SearchMentionsAsync(query, _lifetime.Token).ConfigureAwait(true);
        if (_disposed || result.Outcome != DanmakuMentionsOutcome.Ok || result.Entries.Count == 0)
            return;

        if (_mentionFlyout is null)
        {
            _mentionList = new StackPanel { Spacing = 2, MinWidth = 200 };
            _mentionFlyout = new Flyout
            {
                Placement = FlyoutPlacementMode.Top,
                Content = _mentionList,
            };
        }
        _mentionList!.Children.Clear();
        foreach (var entry in result.Entries.Take(5))
        {
            var item = new Button
            {
                Content = entry.IsBot ? "@哦鲸鲸" : $"@{entry.Nickname}",
                MinHeight = 26,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = entry.Available,
            };
            var captured = entry;
            item.Click += (_, _) => InsertMention(captured);
            _mentionList.Children.Add(item);
        }
        _mentionFlyout.ShowAt(_inlineSend);
    }

    private void InsertMention(DanmakuMention mention)
    {
        string text = _inlineSend.Text ?? string.Empty;
        int at = text.LastIndexOf('@');
        if (at < 0)
            return;
        _inlineSend.Text = text[..at] + "@" + mention.Nickname + " ";
        _inlineSend.SelectionStart = _inlineSend.Text.Length;
        _pendingMentions.Add(mention.Uid);
        _mentionFlyout?.Hide();
    }

    /// <summary>
    /// 宿主文案；拿不到（词表里没有这个键）就用中文兜底，别让按钮上出现一个键名。
    /// </summary>
    private string Text(string key, string fallback)
    {
        string value = _context.Text(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _lifetime.Cancel();
        }
        catch (Exception error) when (error is ObjectDisposedException)
        {
            _ = error;
        }

        if (_mentionDebounce is not null)
        {
            try
            {
                _mentionDebounce.Stop();
                _mentionDebounce.Tick -= OnMentionDebounceElapsed;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                // 调度器已经跟着窗口走了。
            }
            _mentionDebounce = null;
        }

        _historyFlyout?.Hide();
        _mentionFlyout?.Hide();

        // 交还命中测试：宿主停用插件后，这块整窗容器不能再吃鼠标。
        _context.SetHitTestVisible(false);
        _board.Root.RenderTransform = null;
        _boardWindow.Children.Clear();
        _root.Children.Clear();
        _lifetime.Dispose();
    }
}
