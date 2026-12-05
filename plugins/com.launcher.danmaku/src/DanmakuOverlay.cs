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

    /// <summary>
    /// 裁剪窗口（弹幕带）。<b>可命中</b>：里面的芯片自己有底有边，所以「点气泡」由芯片收，
    /// 空白处（Canvas 没有背景）照旧穿透到主页 —— 和站点
    /// 「<c>.danmaku-layer { pointer-events:none }</c> ＋ <c>.danmaku-chip[data-likeable] { pointer-events:auto }</c>」同构。
    /// </summary>
    private readonly Canvas _boardWindow = new();

    /// <summary>控制条整块：左→右依次是 历史 / 输入框 / 发送 / 收起，右缘固定。</summary>
    private readonly Border _dock = new();

    private readonly StackPanel _dockRow = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly Button _historyButton = new();
    private readonly Button _toggleButton = new();
    private readonly Button _sendButton = new();

    /// <summary>常驻输入框：发弹幕最要紧的是"能直接打字"，藏进按钮弹层用户根本找不到。</summary>
    private readonly TextBox _inlineSend = new();

    private readonly TranslateTransform _boardShift = new();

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
    private ScrollViewer? _historyScroll;
    private StackPanel? _historyList;
    private TextBlock? _historyStatus;

    /// <summary>@ 候选弹框（不是 Flyout：Flyout 会抢焦点，↑↓/Enter 就到不了输入框）。</summary>
    private Popup? _mentionPopup;

    private StackPanel? _mentionList;
    private readonly List<Border> _mentionRows = [];
    private List<DanmakuMention> _mentionEntries = [];
    private int _mentionIndex = -1;
    private readonly List<int> _pendingMentions = [];

    /// <summary>历史面板里每条的芯片（点行内任意位置点赞后要就地改数字），按消息 id 查。</summary>
    private readonly Dictionary<string, DanmakuChip.ChipVisual> _historyVisuals = new(StringComparer.Ordinal);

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
        _boardWindow.Children.Add(_board.Root);
        _board.Root.RenderTransform = _boardShift;

        // 点气泡 = 画布里的芯片自己收到 Tapped，再回一句「哪条被点了」；这里负责发请求与收尾。
        _board.BubbleTapped += OnBubbleTapped;

        BuildDock();
        _root.Children.Add(_dock);

        context.GeometryChanged += (_, args) => OnGeometryChanged(args.Width, args.Height);
        LayoutEverything();

        SetExpanded(false);
        // 按钮要能点，就得让宿主把整块容器的命中测试打开；打开之后只有控制条和（展开时的）芯片
        // 吃得到鼠标：根节点没有背景、画布也没有背景。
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
        if (!expanded)
            CloseMentionPopup();

        _boardWindow.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        // 收起时画布层整块藏起来（Visibility=Collapsed 不参与命中测试），所以「非展开态点不到」这一条
        // 由这里保证；展开后只有芯片自己接点击，空白处照旧穿透 —— 不再有整块透明的命中层。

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
            // 候选框开着时：↑↓ 换选中、Enter 选中、Esc 只关弹框（站点 assets/danmaku-mentions.js:36）。
            bool popupOpen = _mentionPopup is { IsOpen: true };
            switch (args.Key)
            {
                case Windows.System.VirtualKey.Down when popupOpen:
                    MoveMention(1);
                    args.Handled = true;
                    return;
                case Windows.System.VirtualKey.Up when popupOpen:
                    MoveMention(-1);
                    args.Handled = true;
                    return;
                case Windows.System.VirtualKey.Escape when popupOpen:
                    CloseMentionPopup();
                    args.Handled = true;
                    return;
                case Windows.System.VirtualKey.Enter:
                    args.Handled = true;
                    if (popupOpen && _mentionIndex >= 0 && _mentionIndex < _mentionEntries.Count &&
                        _mentionEntries[_mentionIndex].Available)
                    {
                        InsertMention(_mentionEntries[_mentionIndex]);
                        return;
                    }
                    CloseMentionPopup();
                    await SendInlineAsync().ConfigureAwait(true);
                    return;
            }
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
    /// 画布报告「这条芯片被点了」：发 <c>POST /api/danmaku/like</c>，成功就让画布把计数与反馈补上
    /// （数字 +1、变粉、气泡减速、3 颗心上浮）—— 这就是站点 <c>likeMessage()</c> 那条链路
    /// （<c>assets/danmaku.js:1449-1470</c>）。
    /// </summary>
    private async void OnBubbleTapped(object? sender, DanmakuMessage message)
    {
        if (_disposed || _actions is null)
            return;

        try
        {
            DanmakuLikeResult result = await _actions.LikeAsync(message.Id).ConfigureAwait(true);
            _context.Log.Info($"点赞结果：{result.Outcome}" +
                              (result.Count > 0 ? $"（服务端计数 {result.Count}）" : string.Empty) +
                              (result.Detail.Length > 0 ? $" · {result.Detail}" : string.Empty));

            if (!result.Ok)
                return;

            // 画布自己算「在屏哪一条」并改 UI；计数以服务端为准，拿不到就用本地 +1。
            int applied = _board.ApplyLike(message.Id, result.Count);
            _context.Log.Info($"点赞落地：{message.Id} · 在屏补了 {applied} 条" +
                              $"（计数 {(result.Count > 0 ? result.Count.ToString(CultureInfo.InvariantCulture) : "本地 +1")}、" +
                              "已变粉、3 颗心上浮、气泡减速）");

            // 这条如果同时挂在历史面板里，那边也一起改。
            if (_historyVisuals.TryGetValue(message.Id, out DanmakuChip.ChipVisual? visual) && visual.Likes >= 0)
            {
                int next = result.Count > 0 ? result.Count : visual.Likes + 1;
                visual.UpdateLike(next, liked: true);
                _context.Log.Info($"点赞落地：历史面板同步 {message.Id} → ♥{next}");
            }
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

    /// <summary>
    /// 浮层（不是整屏抽屉），挂在历史按钮正上方（站点 <c>assets/danmaku.css:215-247</c>）：
    /// 列表高 <c>min(28rem, 可用高度)</c>、圆角 14、一次 50 条、倒序、无分页无筛选无搜索。
    /// </summary>
    private Flyout BuildHistoryFlyout()
    {
        var list = new StackPanel { Spacing = 7 };
        var status = new TextBlock
        {
            FontSize = 11,
            Foreground = _context.Brush("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var scroll = new ScrollViewer
        {
            Content = list,
            // 站点 28rem = 448px，圆角 14、内边距 .75rem；这里只借高度上限与滚动。
            MaxHeight = 448,
            MinWidth = 320,
            MaxWidth = 400,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new StackPanel { Spacing = 6, Children = { scroll, status } },
        };

        _historyList = list;
        _historyScroll = scroll;
        _historyStatus = status;
        status.Text = Text("pluginsDanmakuLoading", "正在读取历史弹幕…");
        return flyout;
    }

    private async void LoadHistoryAsync()
    {
        if (_disposed || _actions is null)
            return;
        if (_historyStatus is not null)
            _historyStatus.Text = Text("pluginsDanmakuLoading", "正在读取历史弹幕…");

        // 站点硬上限就是 50，没有分页、没有「加载更多」（assets/danmaku.js:59、587-591）。
        DanmakuHistoryResult result = await _actions.GetHistoryAsync(DanmakuActions.MaxHistory, _lifetime.Token)
            .ConfigureAwait(true);
        if (_disposed || _historyList is null || _historyStatus is null)
            return;

        _historyList.Children.Clear();
        _historyVisuals.Clear();
        if (!result.Ok)
        {
            _historyStatus.Text = result.Detail;
            return;
        }

        // GetHistoryAsync 给的就是「新的在前」（站点 2086-2088 的倒序），这里不再排一遍。
        IReadOnlyList<DanmakuMessage> messages = result.Messages;
        _historyStatus.Text = messages.Count == 0
            ? Text("pluginsDanmakuHistoryEmpty", "还没有历史弹幕。")
            : Text("pluginsDanmakuHistoryHint",
                $"最近 {messages.Count} 条（倒序，一次最多 {DanmakuActions.MaxHistory} 条，无分页）");

        Dictionary<string, (string Nickname, string Text)> quotes = BuildHistoryQuotes(messages);
        DanmakuChip.ChipStyle style = HistoryStyle();
        foreach (DanmakuMessage message in messages)
        {
            string quote = message.ReplyTo.Length > 0
                ? quotes.TryGetValue(message.ReplyTo, out (string Nickname, string Text) origin)
                    ? $"{origin.Nickname}：{origin.Text}"
                    : "引用回复（原弹幕不可用）"
                : string.Empty;

            DanmakuChip.ChipVisual visual = DanmakuChip.BuildHistoryItem(message,
                DanmakuColors.Resolve(message), style, quote);
            FrameworkElement item = visual.Root;
            if (visual.Likeable)
            {
                DanmakuMessage captured = message;
                item.Tapped += (_, args) =>
                {
                    args.Handled = true;
                    OnBubbleTapped(this, captured);
                };
            }
            _historyList.Children.Add(item);
            _historyVisuals[message.Id] = visual;
        }

        _context.Log.Info($"历史面板：{messages.Count} 条（倒序、带头行 / 徽章 / 点赞数 / 引用行）" +
                          (result.Partial ? " · partial=true" : string.Empty));
        LogHistoryShape(messages);
        // 最新的在最上面：每次打开都回顶（站点 mergeDrawerMessages 也按锚点纠正滚动位置）。
        _historyScroll?.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>把这一页历史里每条「有哪几段」汇成一行日志：真数据，能直接对账。</summary>
    private void LogHistoryShape(IReadOnlyList<DanmakuMessage> messages)
    {
        int heads = 0;
        int badges = 0;
        int likes = 0;
        int quotes = 0;
        int ai = 0;
        int anon = 0;
        foreach (DanmakuChip.ChipVisual visual in _historyVisuals.Values)
        {
            if (visual.HasHead)
                heads++;
            if (visual.BadgeText.Length > 0)
                badges++;
            if (visual.Likes >= 0)
                likes++;
            if (visual.HasQuote)
                quotes++;
        }
        foreach (DanmakuMessage message in messages)
        {
            if (message.IsAi)
                ai++;
            if (message.Nickname.Length == 0 && !message.Member && !message.Admin &&
                message.Staff.Length == 0 && !message.Sponsor && !message.IsAi && !message.IsModeration)
                anon++;
        }
        _context.Log.Info($"历史面板分段：{messages.Count} 条 · 带头行 {heads} · 带徽章 {badges} · " +
                          $"带点赞数 {likes} · 带引用行 {quotes} · AI 条目 {ai} · 匿名条目 {anon}");
    }


    /// <summary>历史面板里 50 条的 id → 「谁说了什么」，用来拼引用行。</summary>
    private static Dictionary<string, (string Nickname, string Text)> BuildHistoryQuotes(
        IReadOnlyList<DanmakuMessage> messages)
    {
        var map = new Dictionary<string, (string Nickname, string Text)>(StringComparer.Ordinal);
        foreach (DanmakuMessage message in messages)
            map[message.Id] = (DanmakuChip.DisplayName(message), message.Text);
        return map;
    }

    /// <summary>历史条目用的度量：字号跟设置走，头行按站点历史列表的 <c>.7rem</c>。</summary>
    private DanmakuChip.ChipStyle HistoryStyle()
    {
        double fontSize = 15 * Math.Clamp(_context.Settings.GetNumber("fontScale", 100) / 100.0, 0.5, 2.0);
        return new DanmakuChip.ChipStyle
        {
            FontSize = fontSize,
            Surface = Microsoft.UI.Colors.Transparent,
            Border = Microsoft.UI.Colors.Transparent,
            ShowAvatars = _context.Settings.GetFlag(DanmakuCanvas.AvatarSettingKey, true),
            ShowBadges = _context.Settings.GetFlag(DanmakuCanvas.BadgeSettingKey, true),
            ShowLikes = _context.Settings.GetFlag(DanmakuCanvas.LikesSettingKey, true),
            SquareCorners = CornerRadiusFor(1).TopLeft <= 0,
            Origin = Origin(),
            HeadFontOverride = 0.7 * 16 * (fontSize / 15),
            Note = note => _context.Log.Info(note),
        };
    }

    /// <summary>站点来源（<c>https://host/</c>），历史条目里的 AI 头像要用。</summary>
    private string Origin()
    {
        string url = _context.Settings.Get("streamUrl", DanmakuSettings.DefaultStreamUrl).Trim();
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)
            ? parsed.GetLeftPart(UriPartial.Authority) + "/"
            : string.Empty;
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

    /// <summary>
    /// 输入框里打 <c>@</c> / <c>＠</c>：300ms 去抖后问动作层要候选（<c>assets/danmaku-mentions.js:46、430-444</c>）。
    /// 候选为空 / 请求失败就当没发生，绝不卡住输入。
    /// </summary>
    private void ScheduleMentionSearch()
    {
        if (_dispatcher is null || _mentionDebounce is null)
            return;
        if (MentionAnchor(_inlineSend.Text ?? string.Empty) < 0)
        {
            CloseMentionPopup();
            return;
        }

        // @ 后面已经出现空白：这一处 @ 已经写完（例如刚选完候选插进来的尾空格），不要再搜。
        string current = _inlineSend.Text ?? string.Empty;
        int anchor = MentionAnchor(current);
        string tail = current[(anchor + 1)..];
        if (QueryLength(tail) < tail.Length)
        {
            CloseMentionPopup();
            return;
        }

        _mentionDebounce.Stop();
        _mentionDebounce.Start();
    }

    /// <summary>最后一个 <c>@</c> 或全角 <c>＠</c> 的位置；没有就是 -1。</summary>
    private static int MentionAnchor(string text)
    {
        int ascii = text.LastIndexOf('@');
        int wide = text.LastIndexOf('＠');
        return Math.Max(ascii, wide);
    }

    /// <summary>查询词到空白为止（半角 / 全角空格都算）。</summary>
    private static int QueryLength(string tail)
    {
        int end = 0;
        while (end < tail.Length && tail[end] is not (' ' or '　'))
            end++;
        return end;
    }

    private async void OnMentionDebounceElapsed(DispatcherQueueTimer sender, object args)
    {
        string text = _inlineSend.Text ?? string.Empty;
        int anchor = MentionAnchor(text);
        if (anchor < 0)
            return;

        int length = QueryLength(text[(anchor + 1)..]);
        string query = text.Substring(anchor + 1, length);
        if (query.Length > 24 || _actions is null)
            return;

        DanmakuMentionsResult result = await _actions.SearchMentionsAsync(query, _lifetime.Token)
            .ConfigureAwait(true);
        if (_disposed || result.Outcome is DanmakuMentionsOutcome.Superseded)
            return;
        if (result.Outcome is not DanmakuMentionsOutcome.Ok)
        {
            _context.Log.Info($"@ 补全：候选取不到（{result.Outcome}），不弹框");
            CloseMentionPopup();
            return;
        }

        _context.Log.Info($"@ 补全：「{query}」→ {result.Entries.Count} 个候选" +
                          (result.Entries.Count == 0 ? "（弹一行「没有匹配」）" : string.Empty));
        ShowMentionPopup(result.Entries);
    }

    /// <summary>
    /// 候选弹框：<c>role="listbox"</c> 那种列表，每行「头像 + 昵称」（<c>assets/danmaku-mentions.js:151、352-374</c>）。
    /// 这里用 <see cref="Popup"/> 而不是 <see cref="Flyout"/>：Flyout 会把键盘焦点挪走，
    /// ↑↓ 与 Enter 就落不到输入框上了。
    /// </summary>
    private void ShowMentionPopup(IReadOnlyList<DanmakuMention> entries)
    {
        if (entries.Count == 0)
        {
            ShowMentionEmpty();
            return;
        }

        EnsureMentionPopup();
        _mentionEntries = entries.ToList();
        _mentionRows.Clear();
        _mentionList!.Children.Clear();
        for (int index = 0; index < _mentionEntries.Count; index++)
        {
            Border row = BuildMentionRow(index);
            _mentionRows.Add(row);
            _mentionList.Children.Add(row);
        }

        _mentionIndex = -1;
        for (int index = 0; index < _mentionEntries.Count; index++)
        {
            if (!_mentionEntries[index].Available)
                continue;
            _mentionIndex = index;
            break;
        }
        PaintMentionSelection();
        PlaceMentionPopup(_mentionList);
    }

    private void ShowMentionEmpty()
    {
        EnsureMentionPopup();
        _mentionEntries = [];
        _mentionRows.Clear();
        _mentionIndex = -1;
        _mentionList!.Children.Clear();
        _mentionList.Children.Add(new TextBlock
        {
            Text = Text("pluginsDanmakuMentionEmpty", "没有匹配"),
            FontSize = 12,
            Foreground = _context.Brush("MutedBrush"),
            Margin = new Thickness(6, 4, 6, 4),
        });
        PlaceMentionPopup(_mentionList);
    }

    private void EnsureMentionPopup()
    {
        if (_mentionPopup is not null)
            return;
        _mentionList = new StackPanel { Spacing = 1, MinWidth = 180, MaxWidth = 280 };
        var shell = new Border
        {
            Background = _context.Brush("SurfaceBrush"),
            BorderBrush = _context.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = CornerRadiusFor(220),
            Padding = new Thickness(2),
            Child = _mentionList,
        };
        _mentionPopup = new Popup
        {
            // 不吃焦点：键盘始终留在输入框里。
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true,
            Child = shell,
        };
        AutomationProperties.SetAutomationId(_mentionPopup, "DanmakuMentionPopup");
        AutomationProperties.SetName(shell, "@ 候选");
    }

    /// <summary>一行候选：头像（没有图就用昵称首字圆底）+ 昵称；机器人用 AI 那套蓝。</summary>
    private Border BuildMentionRow(int index)
    {
        DanmakuMention entry = _mentionEntries[index];
        (Windows.UI.Color ink, Windows.UI.Color border) = entry.IsBot
            ? (DanmakuColors.AiBlue.Accent, DanmakuColors.AiBlue.Border)
            : (Windows.UI.Color.FromArgb(255, 0xD8, 0xD0, 0xE7), _context.Brush("LineBrush") is SolidColorBrush line
                ? line.Color
                : Windows.UI.Color.FromArgb(255, 0x5A, 0x41, 0x58));

        var avatar = new Grid
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(entry.IsBot
                ? Windows.UI.Color.FromArgb(255, 0x0D, 0x2B, 0x58)
                : Windows.UI.Color.FromArgb(255, 0x5A, 0x41, 0x58)),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = DanmakuChip.InitialOf(entry.Nickname),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0xF1, 0xE3)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };

        var name = new TextBlock
        {
            Text = entry.Nickname,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(entry.Available ? ink : Windows.UI.Color.FromArgb(140, ink.R, ink.G, ink.B)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var row = new Border
        {
            CornerRadius = CornerRadiusFor(24),
            Padding = new Thickness(5, 3, 8, 3),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { avatar, name },
            },
        };
        AutomationProperties.SetName(row, entry.Nickname);
        AutomationProperties.SetHelpText(row, entry.Available ? "Enter 选中" : "这一位现在不能 @");

        DanmakuMention captured = entry;
        row.Tapped += (_, args) =>
        {
            args.Handled = true;
            if (captured.Available)
                InsertMention(captured);
        };
        return row;
    }

    /// <summary>↑↓ 换选中项；不动焦点，只换底色。</summary>
    private void MoveMention(int delta)
    {
        if (_mentionEntries.Count == 0)
            return;

        int start = _mentionIndex;
        for (int step = 0; step < _mentionEntries.Count; step++)
        {
            int next = ((_mentionIndex < 0 ? (delta > 0 ? -1 : 0) : _mentionIndex) + delta * (step + 1) + _mentionEntries.Count)
                       % _mentionEntries.Count;
            if (!_mentionEntries[next].Available)
                continue;
            _mentionIndex = next;
            PaintMentionSelection();
            _context.Log.Info($"@ 补全：选中第 {_mentionIndex + 1} 个候选「{_mentionEntries[_mentionIndex].Nickname}」");
            return;
        }
        _mentionIndex = start;
    }

    private void PaintMentionSelection()
    {
        for (int index = 0; index < _mentionRows.Count; index++)
        {
            bool selected = index == _mentionIndex;
            _mentionRows[index].Background = new SolidColorBrush(selected
                ? Windows.UI.Color.FromArgb(60, 0x66, 0x9C, 0xFF)
                : Microsoft.UI.Colors.Transparent);
            _mentionRows[index].BorderThickness = new Thickness(selected ? 1 : 0);
        }
    }

    /// <summary>贴着输入框的实际位置算（输入框会被钉进控制条里挪来挪去，不能写死）。</summary>
    private void PlaceMentionPopup(FrameworkElement content)
    {
        if (_mentionPopup is null)
            return;

        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double height = Math.Max(24, content.DesiredSize.Height + 8);
        try
        {
            _mentionPopup.XamlRoot = _root.XamlRoot;
            Point inWindow = _inlineSend.TransformToVisual(null).TransformPoint(new Point(0, 0));
            _mentionPopup.HorizontalOffset = Math.Max(0, inWindow.X);
            _mentionPopup.VerticalOffset = Math.Max(0, inWindow.Y - height - 6);
            _mentionPopup.IsOpen = true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // 还没挂进可视树：这次就不弹了。
            _context.Log.Info($"@ 补全：弹框定位失败（{error.GetType().Name}），本次不弹");
        }
    }

    private void CloseMentionPopup()
    {
        _mentionIndex = -1;
        _mentionEntries.Clear();
        _mentionRows.Clear();
        if (_mentionPopup is { IsOpen: true } popup)
            popup.IsOpen = false;
    }

    /// <summary>
    /// 选中候选：把 <c>@昵称 </c>（带尾部空格）插进输入框，uid 记进待发列表 ——
    /// 站点是同一条规则（<c>assets/danmaku-mentions.js:453-461、586-592</c>），重复 @ 同一个人只记一次。
    /// </summary>
    private void InsertMention(DanmakuMention mention)
    {
        string text = _inlineSend.Text ?? string.Empty;
        int anchor = MentionAnchor(text);
        if (anchor < 0)
        {
            CloseMentionPopup();
            return;
        }

        int cut = anchor + 1 + QueryLength(text[(anchor + 1)..]);
        string rest = cut <= text.Length ? text[cut..] : string.Empty;
        _inlineSend.Text = text[..anchor] + "@" + mention.Nickname + " " + rest;
        _inlineSend.SelectionStart = _inlineSend.Text.Length;

        if (!_pendingMentions.Contains(mention.Uid))
            _pendingMentions.Add(mention.Uid);
        _context.Log.Info($"@ 补全：插入 @{mention.Nickname}（uid {mention.Uid}）· 待发 uid {_pendingMentions.Count} 个");
        CloseMentionPopup();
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
        CloseMentionPopup();

        try
        {
            _board.BubbleTapped -= OnBubbleTapped;
        }
        catch (Exception error) when (error is InvalidOperationException)
        {
            _ = error;
        }
        _historyVisuals.Clear();

        // 交还命中测试：宿主停用插件后，这块整窗容器不能再吃鼠标。
        _context.SetHitTestVisible(false);
        _board.Root.RenderTransform = null;
        _boardWindow.Children.Clear();
        _root.Children.Clear();
        _lifetime.Dispose();
    }
}
