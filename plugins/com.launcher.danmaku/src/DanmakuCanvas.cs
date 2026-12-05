using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using LauncherVI.Plugins;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherV.Danmaku;

/// <summary>
/// 原生弹幕画布：<see cref="Canvas"/> + 每条一个 <see cref="Border"/>（站点同款芯片：底 + 边 + 字），
/// 位移交给 Composition 关键帧，不用 rAF、也不逐帧摆元素。
///
/// <para><b>三种走法</b>（<c>plugin.json</c> 的 <c>motion</c>，默认 <c>up</c>）：</para>
/// <list type="bullet">
/// <item><c>up</c>：上飘，站点形态。从可见带的底边升到顶边，纵向速度 = 带高 / <see cref="RisingMs"/>，
///       同列下一条要等上一条升过「自身高度 + 间隙」才进 —— 对应站点
///       <c>createFlight()</c> / <c>pathsCollide()</c> / <c>paintFlight()</c>，见
///       <c>assets/danmaku-renderer.js:258-318</c>；</item>
/// <item><c>scroll</c>：水平滚动（插件原来那条路，保留，改它别动参数）；</item>
/// <item><c>still</c>：静止 / 减少动态。站点在 <c>prefers-reduced-motion</c> 下就是这条路
///       （<c>assets/danmaku.js:1347-1349</c>）：一条一条来，停 <see cref="StillVisibleMs"/> 再淡出。</item>
/// </list>
///
/// <para><b>为什么是 Composition 而不是每帧改 <c>Canvas.Left</c> 或 <c>DispatcherQueueTimer(16ms)</c></b>：
/// 关键帧跑在合成线程上，UI 线程卡一下（切页、开面板、GC）弹幕也不会顿；动画只改
/// <c>Visual.Offset</c> / <c>Opacity</c> / <c>Scale</c>，不触发 XAML 布局。唯一的定时器是一个
/// 500ms 的回收扫描（不是逐帧），负责把飞完的元素摘掉、把爆发窗口收尾。</para>
///
/// <para><b>可见带是怎么知道的</b>：外壳把它套进一个带 <see cref="UIElement.Clip"/> 的窗口，
/// 并用 <see cref="TranslateTransform"/> 把画布平移到「弹」按钮旁边（<c>DanmakuOverlay.ApplyAnchor</c>）。
/// 上飘必须落在<b>看得见的那块</b>里，否则一半行程在裁剪区外。这两样都在自己的可视树上，
/// 只读地取一下就行（<see cref="VisibleBand"/>），取不到就退回整块画布 —— 画面可能被裁，
/// 但绝不会算错位置。</para>
/// </summary>
internal sealed class DanmakuCanvas : IDisposable
{
    // —— 站点参数（assets/danmaku-renderer.js:8-13），改这里就等于跟站点对齐 ——
    private const double RisingMs = 7200;
    private const double FadeOutMs = 1200;
    private const double StillVisibleMs = 5500;
    private const double ChipEdge = 8;
    private const double ChipGap = 10;
    private const double BurstGap = 5;

    // —— 站点爆发窗口（assets/danmaku.js:44-45）——
    private const double BurstIntervalMs = 1100;
    private const double BurstHoldMs = 4000;

    // 站点 paintFlight 的 260ms 淡入；站点 Math.max(3400, …) / Math.max(2800, .86 × …)
    private const double FadeInMs = 260;
    private const double MinRiseMs = 3400;
    private const double MinBurstRiseMs = 2800;

    /// <summary>上飘的横向扇开幅度：站点是 fanWidth×0.13（≤ 28px），这里按列宽收窄，免得跨列毛刺。</summary>
    private const double RiseDrift = 16;

    private const double PulseMs = 620;
    private const int MaxPulses = 4;

    private const int MaxOnScreenRising = 22;
    private const int MaxOnScreenScrolling = 48;
    private const int MaxColumns = 4;
    private const int PendingLimit = 8;
    private const double HitPadding = 2;

    /// <summary>「谁说了什么」缓存多少条：引用行要写「昵称：正文」，而 replyTo 只有一个 id。</summary>
    private const int SeenLimit = 240;

    /// <summary>飘心时长（站点 <c>assets/danmaku.js:1444</c> 的 730ms）。</summary>
    private const double SparkMs = 730;

    /// <summary>点过赞的气泡至少还要飞这么久（站点 LIKE_GRACE_MS，减速时兜住这个下限）。</summary>
    private const double LikeGraceMs = 1200;

    /// <summary>
    /// 「思考中」多久没收到 <c>done</c> 就自己撤（站点靠服务端发 done；我们这边防的是漏帧，
    /// 到点撤掉总比永远挂着一个「思考中」好）。
    /// </summary>
    private const double ThinkingTimeoutMs = 180;

    private const double HorizontalGap = 36;
    private const double LaneGap = 6;

    /// <summary>画布顶部内边距；外壳（<c>DanmakuOverlay.BoardTopPadding</c>）按同一个数换算弹幕带。</summary>
    private const double TopPadding = 10;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>设置项：走法。<c>up</c>（默认）/ <c>scroll</c> / <c>still</c>。</summary>
    internal const string MotionSettingKey = "motion";

    /// <summary>设置项：爆发特效（扇开 + 缩放脉冲），默认开。</summary>
    internal const string EffectsSettingKey = "effects";

    /// <summary>设置项：显示头像（成员 / 哦鲸鲸），默认开。</summary>
    internal const string AvatarSettingKey = "showAvatars";

    /// <summary>设置项：显示徽章（站长 / 管理 / 纪委 / 共创 / 星探 / 罪都 / AI 纪委），默认开。</summary>
    internal const string BadgeSettingKey = "showBadges";

    /// <summary>设置项：显示点赞数 <c>♥ 12</c>，默认开。</summary>
    internal const string LikesSettingKey = "showLikes";

    /// <summary>
    /// 画布根。**故意没有背景**：Canvas 不设 Background 就不参与命中测试，空白处照样点得到下面的主页；
    /// 于是只有芯片自己（有底有边）接得到指针 —— 这就是站点
    /// 「<c>.danmaku-layer { pointer-events:none }</c> ＋ <c>.danmaku-chip[data-likeable] { pointer-events:auto }</c>」
    /// 那套（<c>assets/danmaku.css:670、715-721</c>）。
    /// </summary>
    private readonly Canvas _root = new();

    /// <summary>飘心层：3 颗心上浮，压在所有芯片上面（站点 <c>.danmaku-like-spark { z-index: 2 }</c>）。</summary>
    private readonly Canvas _sparks = new() { IsHitTestVisible = false };

    private readonly IOverlayContext _context;
    private readonly DanmakuSettings _settings;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<Flight> _riding = [];

    /// <summary>还在飞的飘心，时间到了在回收扫描里摘掉（不另开定时器）。</summary>
    private readonly List<(FrameworkElement Element, double RemoveAt)> _sparkList = [];

    /// <summary>
    /// 「这条弹幕说了什么」的短期缓存：引用行要写「昵称：正文」（<c>assets/danmaku-quote.js:64</c>），
    /// 而 <c>replyTo</c> 只给了被引那条的 id。缓存最近 240 条，查不到就退化成站点那句「原弹幕不可用」。
    /// </summary>
    private readonly Dictionary<string, (string Nickname, string Text)> _seen =
        new(StringComparer.Ordinal);

    private readonly Queue<string> _seenOrder = new();

    /// <summary>
    /// 正在「哦鲸鲸思考中」的提问 id →（徽章文案, 登记时刻）。
    /// <c>ai-thinking</c> 的 <c>pending</c> 进、<c>done</c> 出，收到 AI 回复本身也出（站点 <c>finishThinking</c>，
    /// <c>assets/danmaku.js:586-598</c>）。
    /// </summary>
    private readonly Dictionary<string, (string Text, double StartedAt)> _thinking =
        new(StringComparer.Ordinal);

    /// <summary>在屏的「思考中」徽章（淡出结束要收起、飞走了要摘）。</summary>
    private readonly List<DanmakuChip.ThinkingBadge> _thinkingBadges = [];

    /// <summary>上一次按秒刷新「思考中」文案的时刻。</summary>
    private double _thinkingPaintAt;

    /// <summary>滚动模式：每条轨道最早能进下一条的时刻（秒）。</summary>
    private readonly List<double> _laneFreeAt = [];

    /// <summary>上飘模式：每一列最早能进下一条的时刻（秒）。</summary>
    private readonly List<double> _columnFreeAt = [];

    private readonly List<DanmakuMessage> _pending = [];
    private readonly List<double> _pulseUntil = [];

    /// <summary>本次爆发窗口里出现过的语义色（用来在日志里对账「同时能看到几种颜色」）。</summary>
    private readonly HashSet<string> _burstColors = new(StringComparer.Ordinal);

    private DispatcherQueueTimer? _sweep;
    private TypedEventHandler<DispatcherQueueTimer, object>? _sweepTick;

    private double _width;
    private double _height;
    private double _columnBandWidth = -1;
    private bool _paused;
    private bool _disposed;
    private int _rendered;
    private int _dropped;
    private int _peakOnScreen;
    private int _pulses;
    private int _burstPulses;
    private int _bursts;
    private bool _boardWasBusy;

    private MotionMode _motion = MotionMode.Up;
    private bool _effects = true;
    private bool _showAvatars = true;
    private bool _showBadges = true;
    private bool _showLikes = true;
    private int _fanSign = -1;
    private double _lastArrival = double.NegativeInfinity;
    private double _burstUntil;
    private double _burstPeak;
    private bool _burstOpen;

    private long _addTicks;
    private int _addCount;
    private double _lastSweepAt;
    private double _maxSweepDriftMs;
    private Rect _loggedBand;

    private enum MotionMode
    {
        Up,
        Scroll,
        Still,
    }

    /// <summary>
    /// 一条在飞的气泡。位置全部可算：<c>Left/Top</c> 是布局位置，<c>OffsetX/OffsetY</c> 是
    /// 动画起点，<c>Dx/Dy</c> 是整段位移 —— 于是任意时刻的矩形 = 布局 + 起点 + 位移 × 进度。
    /// 命中测试就靠它，不用去问合成线程「现在飘到哪了」。
    /// </summary>
    private sealed record Flight(
        FrameworkElement Element,
        DanmakuMessage Message,
        DanmakuChip.ChipVisual Visual,
        double Left,
        double Top,
        double OffsetX,
        double OffsetY,
        double Dx,
        double Dy,
        double StartAt,
        double Duration,
        double Width,
        double Height)
    {
        internal double FinishAt => StartAt + Duration;

        internal double ProgressAt(double now) =>
            Duration <= 0 ? 1 : Math.Clamp((now - StartAt) / Duration, 0, 1);

        internal Rect RectAt(double now)
        {
            double progress = ProgressAt(now);
            return new Rect(Left + OffsetX + Dx * progress, Top + OffsetY + Dy * progress, Width, Height);
        }
    }

    internal DanmakuCanvas(IOverlayContext context, DanmakuSettings settings)
    {
        _context = context;
        _settings = settings;
        // 宿主在 UI 线程调 CreateOverlay，正常情况下一定有队列；拿不到就退化成"只建不画"。
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _width = Math.Max(0, context.Width);
        _height = Math.Max(0, context.Height);
        _root.Width = _width;
        _root.Height = _height;
        _root.Children.Add(_sparks);
        Canvas.SetZIndex(_sparks, 100);

        ReadMotionSettings();
        RebuildLanes();
        RebuildColumns(Math.Max(0, _width));

        context.GeometryChanged += (_, args) => OnGeometryChanged(args.Width, args.Height);

        if (_dispatcher is not null)
        {
            _sweepTick = (_, _) => Sweep();
            _sweep = _dispatcher.CreateTimer();
            _sweep.Interval = SweepInterval;
            _sweep.IsRepeating = true;
            _sweep.Tick += _sweepTick;
            _sweep.Start();
        }

        LogPalette();
        _context.Log.Info($"动效：{DescribeMotion()} · 在屏上限 {MaxOnScreen} 条 · " +
                          $"爆发特效 {(_effects ? "开" : "关")}（{BurstIntervalMs:0}ms 内连续来弹幕 → {BurstHoldMs:0}ms 窗口，最多 {MaxPulses} 个脉冲同时）");
        _context.Log.Info($"芯片分段：头像 {(_showAvatars ? "开" : "关")} · 徽章 {(_showBadges ? "开" : "关")} · " +
                          $"点赞数 {(_showLikes ? "开" : "关")} · 点击方式 = 芯片自己收（层不透传点击，空白处照旧点得到主页）");
    }

    internal FrameworkElement Root => _root;

    /// <summary>
    /// 一条芯片被单击（站点：点整条气泡就点赞，不是点数字 —— <c>assets/danmaku.js:3616-3621</c>）。
    /// 画布只报「哪条被点了」，请求与结果由外壳去办，办完调 <see cref="ApplyLike"/> 把计数和反馈补上。
    /// </summary>
    internal event EventHandler<DanmakuMessage>? BubbleTapped;

    /// <summary>后台线程调用：投递到 UI 线程再画。</summary>
    internal void Submit(DanmakuMessage message)
    {
        if (_disposed || _dispatcher is null)
            return;
        if (!_dispatcher.TryEnqueue(() =>
            {
                try
                {
                    NoteSeen(message);
                    // 站点：AI 回复本身也结束「思考中」（assets/danmaku.js:586-598 的 finishThinking）。
                    if (message.IsAiReply && message.ReplyTo.Length > 0 && _thinking.ContainsKey(message.ReplyTo))
                    {
                        _context.Log.Info($"思考中：{message.ReplyTo} 收到哦鲸鲸的回复 → 结束");
                        SetThinking(message.ReplyTo, false);
                    }
                    Add(message);
                }
                catch (Exception error)
                {
                    // 一条画不出来不该影响后面的；日志留在这里，不用宿主兜。
                    _context.Log.Error("弹幕绘制失败", error);
                }
            }))
        {
            // 队列满 / 线程在退出：丢一条，不影响连接。
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>最小化暂停：不再往画布上加；恢复时清屏，避免旧弹幕停在奇怪的位置。</summary>
    internal void SetPaused(bool paused)
    {
        if (_paused == paused)
            return;
        _paused = paused;
        if (!paused)
            ClearBoard();
    }

    /// <summary>
    /// 设置变了（字号 / 轨道 / 速度 / 透明度 / 走法 / 特效）：重算轨道与列、清屏。
    /// 已经在飞的元素用的是旧字号与旧时长，留着只会新旧混在一起，清掉更干净。
    /// </summary>
    internal void ApplySettings()
    {
        if (_disposed)
            return;

        MotionMode previous = _motion;
        bool previousEffects = _effects;
        ReadMotionSettings();
        RebuildLanes();
        RebuildColumns(Math.Max(0, _width));
        ClearBoard();

        _context.Log.Info($"已应用新设置：{DescribeMotion()}，" +
                          $"{(_motion == MotionMode.Scroll ? $"{_laneFreeAt.Count} 条轨道" : $"{_columnFreeAt.Count} 列")}，" +
                          $"字号 {_settings.FontSize:0.#}px，爆发特效 {(_effects ? "开" : "关")}");
        if (previous != _motion || previousEffects != _effects)
            _context.Log.Info($"动效切换：{previous} → {_motion}（特效 {(_effects ? "开" : "关")}）");
    }

    /// <summary>
    /// 命中查询：这个点（<b>画布坐标系</b>，外壳已经把平移量减掉）落在哪条在屏气泡上。
    ///
    /// <para>画布自己 <c>IsHitTestVisible=false</c>（这是「不挡主页」的前提），所以气泡拿不到点击 ——
    /// 外壳在根节点上收到点击后调这里问一句，命中了就去 <c>_actions.LikeAsync(id)</c>。</para>
    ///
    /// <para>判据是气泡<b>此刻</b>的实际矩形（按进度算，不是初始位置）、外扩 <see cref="HitPadding"/> 像素、
    /// 并且只有「还看得见」的时候才算（淡出后半段不算，被可见带裁掉的那截也不算）。</para>
    ///
    /// <para>必须在 UI 线程调用（它要读 <see cref="Flight"/> 与外壳的裁剪）。</para>
    /// </summary>
    internal DanmakuMessage? HitTest(Point positionInBoard)
    {
        if (_disposed || _riding.Count == 0)
            return null;

        double now = _clock.Elapsed.TotalSeconds;
        Rect band = VisibleBand();

        // 后加的在上面：从后往前找，先命中最上面那条。
        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            Flight flight = _riding[index];
            double fadeOutSeconds = Math.Min(FadeOutMs / 1000.0, flight.Duration * 0.45);
            if (now - flight.StartAt > flight.Duration - fadeOutSeconds * 0.75)
                continue;   // 已经在淡出后半段：看不见了，别让它吃掉点击

            Rect rect = flight.RectAt(now);
            rect = new Rect(rect.X - HitPadding, rect.Y - HitPadding,
                rect.Width + HitPadding * 2, rect.Height + HitPadding * 2);

            Rect visible = Overlap(rect, band);
            if (visible.IsEmpty || !visible.Contains(positionInBoard))
                continue;

            return flight.Message;
        }

        return null;
    }

    private int MaxOnScreen => _motion switch
    {
        MotionMode.Scroll => MaxOnScreenScrolling,
        MotionMode.Still => 1,
        _ => MaxOnScreenRising,
    };

    private void ReadMotionSettings()
    {
        string motion = _context.Settings.Get(MotionSettingKey, "up").Trim().ToLowerInvariant();
        _motion = motion switch
        {
            "scroll" or "horizontal" or "roll" => MotionMode.Scroll,
            "still" or "static" or "calm" => MotionMode.Still,
            _ => MotionMode.Up,
        };
        _effects = _context.Settings.GetFlag(EffectsSettingKey, true);
        _showAvatars = _context.Settings.GetFlag(AvatarSettingKey, true);
        _showBadges = _context.Settings.GetFlag(BadgeSettingKey, true);
        _showLikes = _context.Settings.GetFlag(LikesSettingKey, true);
    }

    private string DescribeMotion() => _motion switch
    {
        MotionMode.Scroll => "水平滚动",
        MotionMode.Still => "静止（减少动态，一条一条来）",
        _ => $"上飘（{RisingMs:0}ms 基准 · {FadeOutMs:0}ms 淡出 · 间隙 {ChipGap:0}px）",
    };

    private void OnGeometryChanged(double width, double height)
    {
        _width = width;
        _height = height;
        _root.Width = width;
        _root.Height = height;
        // 轨道数跟着高度变，在飞的弹幕坐标全部失效，直接清屏重来（网页那边也是重算 + 平移）。
        RebuildLanes();
        RebuildColumns(Math.Max(0, width));
        ClearBoard();
        _context.Log.Info($"弹幕区域 {width:0}×{height:0}，" +
                          $"{(_motion == MotionMode.Scroll ? $"{_laneFreeAt.Count} 条轨道" : $"{_columnFreeAt.Count} 列")}");

        // 攒着的那几条现在有轨道了，补画。
        if (_pending.Count == 0)
            return;
        var queued = _pending.ToArray();
        _pending.Clear();
        foreach (DanmakuMessage message in queued)
            Add(message);
    }

    private void RebuildLanes()
    {
        _laneFreeAt.Clear();
        if (_width <= 0 || _height <= 0)
            return;

        double laneHeight = LaneHeight();
        int capacity = Math.Max(1, (int)((_height - TopPadding) / laneHeight));
        int lanes = _settings.Lanes > 0 ? Math.Min(_settings.Lanes, capacity) : capacity;
        for (int index = 0; index < lanes; index++)
            _laneFreeAt.Add(0);
    }

    /// <summary>
    /// 上飘用「列」而不是轨道：一列是一条竖着的通道，同一列的下一条要等上一条升过
    /// 「自身高度 + 间隙」。列宽决定气泡最大宽度（超了换行，跟站点 <c>overflow-wrap:anywhere</c> 一个意思），
    /// 于是列与列之间横向不会重叠，不需要站点那套矩形碰撞求解。
    /// </summary>
    private void RebuildColumns(double bandWidth)
    {
        _columnFreeAt.Clear();
        _columnBandWidth = bandWidth;
        if (bandWidth <= 0)
            return;

        double target = Math.Max(220, _settings.FontSize * 14);
        int columns = Math.Clamp((int)Math.Floor(bandWidth / target), 1, MaxColumns);
        if (_settings.Lanes > 0)
            columns = Math.Min(columns, Math.Max(1, _settings.Lanes));
        for (int index = 0; index < columns; index++)
            _columnFreeAt.Add(0);
    }

    private void EnsureColumns(double bandWidth)
    {
        if (_columnFreeAt.Count == 0 || Math.Abs(bandWidth - _columnBandWidth) > 24)
            RebuildColumns(bandWidth);
    }

    private double LaneHeight() => Math.Max(26, _settings.FontSize * 1.75 + LaneGap);

    private void Add(DanmakuMessage message)
    {
        if (_disposed || _paused)
            return;

        // 宿主把浮层折叠了（最小化 / 设置页打开 / 插件自己要求隐藏）：这期间不收弹幕。
        // 反正看不见，收进来只是白白造元素；恢复后从新到的那条接着画。
        if (_root.Visibility != Visibility.Visible)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        // 尺寸还没来（挂载到容器、等第一次布局之间，流可能已经推来一两条）：
        // 先攒着，等 GeometryChanged 把轨道算出来再补画，不要白白丢掉开场那几条。
        if (_width <= 0 || _height <= 0)
        {
            if (_pending.Count < PendingLimit)
                _pending.Add(message);
            return;
        }

        if (message.IsGuest && !_settings.ShowGuests)
            return;
        if (_settings.IsBlocked(message.Text) ||
            (_settings.BlockedWords.Count > 0 && _settings.IsBlocked(message.Nickname)))
            return;

        if (_riding.Count >= MaxOnScreen)
        {
            // 静止模式上限就是 1 条，后面那些是「等前一条走」而不是丢了，别记进丢弃计数。
            if (_motion != MotionMode.Still)
                Interlocked.Increment(ref _dropped);
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        NoteArrival(now);

        Rect band = VisibleBand();
        if (band.Width < 80 || band.Height < 60)
            band = new Rect(0, 0, _width, _height);
        if (_motion == MotionMode.Up)
            LogBandIfChanged(band);

        DanmakuPalette palette = DanmakuColors.Resolve(message);

        long started = Stopwatch.GetTimestamp();
        bool placed = _motion switch
        {
            MotionMode.Up => PlaceRising(message, palette, band, now),
            MotionMode.Still => PlaceStill(message, palette, band, now),
            _ => PlaceScrolling(message, palette, now),
        };
        _addTicks += Stopwatch.GetTimestamp() - started;
        _addCount++;

        if (!placed)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        _rendered++;
        _boardWasBusy = true;
        if (_riding.Count > _peakOnScreen)
            _peakOnScreen = _riding.Count;
        if (_burstOpen)
        {
            _burstColors.Add(palette.Name);
            if (_riding.Count > _burstPeak)
                _burstPeak = _riding.Count;
        }

        if (_rendered <= 12 || _rendered % 10 == 0)
        {
            string parts = _riding.Count > 0 ? _riding[^1].Visual.Describe() : "（未落屏）";
            _context.Log.Info($"渲染 {_rendered} 条弹幕 · 在屏 {_riding.Count} 条 · " +
                              $"chip 段 {parts} · " +
                              $"{DanmakuColors.Describe(palette, SurfaceAlpha(palette), BorderAlpha(palette))} · " +
                              $"「{Clip(message.Text)}」");
        }
    }

    // —— 上飘（站点形态）——

    private bool PlaceRising(DanmakuMessage message, DanmakuPalette palette, Rect band, double now)
    {
        EnsureColumns(band.Width);
        int columns = _columnFreeAt.Count;
        if (columns == 0)
            return false;

        int column = 0;
        double freeAt = _columnFreeAt[0];
        for (int index = 1; index < columns; index++)
        {
            if (_columnFreeAt[index] < freeAt)
            {
                freeAt = _columnFreeAt[index];
                column = index;
            }
        }

        bool burst = _effects && now < _burstUntil;
        // 列都排满了：丢掉，不排队。排队只会攒出一条越来越慢的队伍，还不如让新弹幕直接上。
        if (freeAt - now > (burst ? 0.8 : 1.6))
            return false;

        double step = band.Width / columns;
        double maxWidth = Math.Max(72, step - ChipGap - ChipEdge * 2);
        if (Build(message, palette, maxWidth, wrap: true) is not { } chip)
            return false;

        double travel = band.Height - chip.Height - ChipEdge * 2;
        if (travel < 60)
            return false;

        // 纵向速度 = 带高 / RISING_MS（站点 createFlight 的 duration = RISING_MS × 名义位移 / 基线，
        // 换个说法就是「速度恒定，行程越短越快结束」）。玩家的「速度」设置在这里当倍率用。
        double speedScale = Math.Clamp(_settings.Speed / 220.0, 0.6, 1.8);
        double durationMs = Math.Max(burst ? MinBurstRiseMs : MinRiseMs, RisingMs * travel / Math.Max(120, band.Height));
        if (burst)
            durationMs *= 0.86;
        double duration = Math.Max(1.2, durationMs / speedScale / 1000.0);

        double columnRight = band.Right - ChipEdge - step * column;
        double left = columnRight - chip.Width;
        double top = band.Bottom - chip.Height - ChipEdge;

        // 站点的扇开：方向左右交替，幅度 fanWidth×0.13；爆发时两倍。
        double drift = burst ? RiseDrift * 1.6 : RiseDrift;
        _fanSign = -_fanSign;
        double dx = _fanSign * drift;

        Visual visual = ElementCompositionPreview.GetElementVisual(chip.Chip);
        AnimateLinear(visual, "Offset.Y", 0, -travel, duration);
        AnimateLinear(visual, "Offset.X", 0, dx, duration);
        AnimateOpacity(visual, duration, fadeIn: true);
        if (burst)
            Pulse(visual, chip.Width, chip.Height);

        Commit(chip.Chip, message, chip.Visual, left, top, 0, 0, dx, -travel, now, duration,
            chip.Width, chip.Height);

        double velocity = Math.Max(1, band.Height / (RisingMs / 1000.0) * speedScale);
        _columnFreeAt[column] = now + (chip.Height + (burst ? BurstGap : ChipGap)) / velocity;
        return true;
    }

    // —— 水平滚动（原来那条路，保留）——

    private bool PlaceScrolling(DanmakuMessage message, DanmakuPalette palette, double now)
    {
        if (_laneFreeAt.Count == 0)
            return false;

        double speed = _settings.Speed;
        int lane = PickLane(now, speed);
        if (lane < 0)
            return false;

        if (Build(message, palette, double.PositiveInfinity, wrap: false) is not { } chip)
            return false;

        double duration = (_width + chip.Width) / speed;
        double top = TopPadding + lane * LaneHeight() + Math.Max(0, (LaneHeight() - chip.Height) / 2);

        Visual visual = ElementCompositionPreview.GetElementVisual(chip.Chip);
        // 起点在画布右边外，终点在左边外；只动 Offset，不动布局。
        AnimateLinear(visual, "Offset.X", _width, -chip.Width, duration);
        AnimateOpacity(visual, duration, fadeIn: false);

        Commit(chip.Chip, message, chip.Visual, 0, top, _width, 0, -chip.Width - _width, 0, now, duration,
            chip.Width, chip.Height);

        _laneFreeAt[lane] = now + (chip.Width + HorizontalGap) / speed;
        return true;
    }

    // —— 静止（站点 prefers-reduced-motion 那条路）——

    private bool PlaceStill(DanmakuMessage message, DanmakuPalette palette, Rect band, double now)
    {
        // 站点：一条一条来，上一条还在（stillUntil 没到）就不放新的。
        if (_riding.Count > 0)
            return false;

        if (Build(message, palette, Math.Max(120, band.Width - ChipEdge * 2), wrap: true) is not { } chip)
            return false;
        if (chip.Height > band.Height - ChipEdge * 2)
            return false;

        double holdMs = StillVisibleMs;
        double duration = (holdMs + FadeOutMs) / 1000.0;
        double totalMs = holdMs + FadeOutMs;

        Visual visual = ElementCompositionPreview.GetElementVisual(chip.Chip);
        ScalarKeyFrameAnimation fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame((float)Math.Min(0.2, 180 / totalMs), 1f);
        fade.InsertKeyFrame((float)(holdMs / totalMs), 1f);
        fade.InsertKeyFrame((float)((holdMs + FadeOutMs * 0.62) / totalMs), 0.72f);
        fade.InsertKeyFrame((float)((holdMs + FadeOutMs * 0.88) / totalMs), 0.3f);
        fade.InsertKeyFrame(1f, 0f);
        fade.Duration = TimeSpan.FromSeconds(duration);
        visual.StartAnimation("Opacity", fade);

        Commit(chip.Chip, message, chip.Visual, band.Right - ChipEdge - chip.Width,
            band.Bottom - chip.Height - ChipEdge, 0, 0, 0, 0, now, duration, chip.Width, chip.Height);
        return true;
    }

    /// <summary>挑「最早空出来」的轨道；最早的那条也要等太久就说明满了，丢掉这条。</summary>
    private int PickLane(double now, double speed)
    {
        int best = -1;
        double bestFreeAt = double.MaxValue;
        for (int index = 0; index < _laneFreeAt.Count; index++)
        {
            if (_laneFreeAt[index] < bestFreeAt)
            {
                bestFreeAt = _laneFreeAt[index];
                best = index;
            }
        }

        if (best < 0)
            return -1;

        // 轨道真的排不过来（同一条要等 1.5 秒以上）就丢，不然会攒出一条越来越慢的队伍。
        double wait = bestFreeAt - now;
        double limit = Math.Max(1.5, (_width * 0.35) / Math.Max(60, speed));
        return wait > limit ? -1 : best;
    }

    // —— 气泡 ——

    /// <summary>
    /// 画一条芯片。结构全在 <see cref="DanmakuChip"/>（单列多行网格：头行 → 引用行 → 正文 →（AI）链接行），
    /// 这里只负责「给度量、量尺寸」：画布要拿宽高去排轨道，命中测试也用它。
    /// </summary>
    private (FrameworkElement Chip, double Width, double Height, DanmakuChip.ChipVisual Visual)? Build(
        DanmakuMessage message, DanmakuPalette palette, double maxWidth, bool wrap)
    {
        DanmakuChip.ChipVisual visual;
        try
        {
            visual = DanmakuChip.Build(message, palette, StyleFor(palette), maxWidth, wrap, ResolveQuote(message));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // 一条画不出来不该影响后面的（例如异常长的引用文字撞上布局上限）。
            _context.Log.Warn($"芯片绘制失败（{error.GetType().Name}）：{Clip(message.Text)}");
            return null;
        }

        var chip = (FrameworkElement)visual.Root;
        // 这条还在「哦鲸鲸思考中」:建的时候就把那一行亮起来（pending 早于气泡进屏的情况）。
        if (_thinking.TryGetValue(message.Id, out (string Text, double StartedAt) thinking))
            visual.SetThinking(true, thinking.Text);
        chip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = Math.Ceiling(chip.DesiredSize.Width);
        double height = Math.Ceiling(chip.DesiredSize.Height);
        return width <= 0 || height <= 0 ? null : (chip, width, height, visual);
    }

    /// <summary>把设置与配色翻成芯片度量（字号、三个开关、底色边色、站点来源、日志出口）。</summary>
    private DanmakuChip.ChipStyle StyleFor(DanmakuPalette palette) => new()
    {
        FontSize = _settings.FontSize,
        Surface = WithAlpha(palette.Surface, SurfaceAlpha(palette)),
        Border = WithAlpha(palette.Border, BorderAlpha(palette)),
        ShowAvatars = _showAvatars,
        ShowBadges = _showBadges,
        ShowLikes = _showLikes,
        SquareCorners = SquareCorners(),
        Origin = Origin(),
        Note = note => _context.Log.Info(note),
    };

    /// <summary>站点来源（<c>https://host/</c>）：换镜像时 AI 头像跟着换，不会还去官方站拿图。</summary>
    private string Origin() =>
        Uri.TryCreate(_settings.StreamUrl, UriKind.Absolute, out Uri? parsed)
            ? parsed.GetLeftPart(UriPartial.Authority) + "/"
            : string.Empty;

    /// <summary>
    /// 引用行文字：<c>昵称：正文</c>（<c>assets/danmaku-quote.js:64</c>）。
    /// 我们在 <see cref="_seen"/> 里存了最近 240 条，查得到就写真的；查不到就用站点那句兜底
    /// （<c>assets/danmaku-quote.js:47</c>）。
    /// </summary>
    private string ResolveQuote(DanmakuMessage message)
    {
        if (message.ReplyTo.Length == 0)
            return string.Empty;
        return _seen.TryGetValue(message.ReplyTo, out (string Nickname, string Text) origin)
            ? $"{origin.Nickname}：{origin.Text}"
            : "引用回复（原弹幕不可用）";
    }

    /// <summary>记住「谁说了什么」，供后面的引用行查原文。UI 线程调用。</summary>
    private void NoteSeen(DanmakuMessage message)
    {
        if (message.Id.Length == 0 || _seen.ContainsKey(message.Id))
            return;

        _seen[message.Id] = (DanmakuChip.DisplayName(message), message.Text);
        _seenOrder.Enqueue(message.Id);
        while (_seenOrder.Count > SeenLimit)
            _seen.Remove(_seenOrder.Dequeue());
    }

    /// <summary>
    /// 底色实际的 alpha：站点的底色本来就是近实色（.94–.97），玩家的「气泡透明度」压在它上面再调。
    /// 但留一个 50% 的玻璃底 —— 浅色主题里再透下去，浅色字就糊在浅底上了。
    /// </summary>
    private byte SurfaceAlpha(DanmakuPalette palette) =>
        (byte)Math.Clamp(palette.Surface.A * (0.5 + 0.5 * _settings.Opacity), 0.5 * 255, 255);

    private byte BorderAlpha(DanmakuPalette palette) =>
        (byte)Math.Clamp(palette.Border.A * (0.6 + 0.4 * _settings.Opacity), 0.45 * 255, 255);

    private static Windows.UI.Color WithAlpha(Windows.UI.Color color, byte alpha) =>
        Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>
    /// 圆角跟着窗口风格：Win10 档外壳把 <c>ControlCornerRadius</c> 写成 0，这里就必须
    /// 是直角（和宿主 LauncherCornerStyle 同一个判据，只是插件拿不到那个 internal 类型）。
    /// </summary>
    private static bool SquareCorners() =>
        Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value) &&
        value is CornerRadius radius && radius.TopLeft <= 0;

    private void Commit(FrameworkElement element, DanmakuMessage message, DanmakuChip.ChipVisual visual,
        double left, double top, double offsetX, double offsetY, double dx, double dy, double startAt,
        double duration, double width, double height)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        // 站点：新气泡在上（z-index:1），被点过而减速的那条降到 0，后来的从它身上过去。
        Canvas.SetZIndex(element, 1);
        if (visual.Likeable)
        {
            // 站点「点整条气泡 = 点赞」就是靠芯片自己收 click（assets/danmaku.js:3616-3621）。
            element.Tag = message;
            element.Tapped += OnChipTapped;
        }

        _root.Children.Add(element);
        _riding.Add(new Flight(element, message, visual, left, top, offsetX, offsetY, dx, dy, startAt,
            duration, width, height));
    }

    /// <summary>
    /// 芯片被单击：这条就是「命中了」——先记一行日志（把 chip 每一段在不在、点位与矩形命中是否一致都写上），
    /// 再交给外壳去点赞。外壳拿到结果后调 <see cref="ApplyLike"/>，数字、粉色、减速、飘心一次补上。
    /// </summary>
    private void OnChipTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
    {
        args.Handled = true;
        if (_disposed || sender is not FrameworkElement element || element.Tag is not DanmakuMessage message)
            return;

        string point;
        try
        {
            // 同一次点击用「矩形命中」再算一遍：两条路给出同一条，就说明坐标换算与几何都对得上。
            Point inBoard = args.GetPosition(_root);
            DanmakuMessage? byRect = HitTest(inBoard);
            point = string.Format(CultureInfo.InvariantCulture,
                "点位复核 ({0:0},{1:0}) 矩形命中 {2}",
                inBoard.X, inBoard.Y,
                byRect is null ? "无" : byRect.Id == message.Id ? "同一条" : byRect.Id);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            point = $"点位复核失败：{error.GetType().Name}";
        }

        TapBubble(message, point);
    }

    /// <summary>点中了一条：先记一行日志（哪条、chip 段、点位是否与矩形命中一致），再交给外壳去点赞。</summary>
    private void TapBubble(DanmakuMessage message, string point)
    {
        _context.Log.Info($"气泡点击：命中 {message.Id} · chip 段 {Describe(message.Id)} · {point}");
        try
        {
            BubbleTapped?.Invoke(this, message);
        }
        catch (Exception error)
        {
            // 订阅方（外壳）抛错不能顺着输入事件走。
            _context.Log.Error("气泡点击处理失败", error);
        }
    }


    // —— 点赞反馈（站点 danmaku.js:1374-1447）——

    /// <summary>
    /// 点赞回来了：把在屏的那条芯片补上反馈 —— 数字 +1（或服务端计数）、变粉、气泡减速、3 颗心上浮。
    /// 站点顺序是「先飘心、再改数字、再减速」（<c>assets/danmaku.js:1453-1460</c>）。
    /// </summary>
    /// <returns>补了几条（同一条弹幕在屏只可能一条，重复出现时一并改）。</returns>
    internal int ApplyLike(string messageId, int serverCount)
    {
        if (_disposed)
            return 0;

        int applied = 0;
        double now = _clock.Elapsed.TotalSeconds;
        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            Flight flight = _riding[index];
            if (!string.Equals(flight.Message.Id, messageId, StringComparison.Ordinal))
                continue;

            int before = Math.Max(0, flight.Visual.Likes);
            int after = serverCount > 0 ? serverCount : before + 1;
            SpawnHearts(flight, now);
            flight.Visual.UpdateLike(after, liked: true);
            string slowing = SlowFlight(flight, index, before, after, now);
            applied++;
            _context.Log.Info($"点赞反馈：{messageId} 计数 {before} → {after}" +
                              $"（99+ 封顶）· 变粉 #FF7294 · {slowing} · 3 颗心 730ms 上浮 42px");
        }

        if (applied == 0)
            _context.Log.Info($"点赞反馈：{messageId} 已经飞走了，只改到历史面板那边的计数");
        return applied;
    }

    /// <summary>
    /// 站点 <c>reactionSpeed = .30 + .70/(1+.5·count)</c>：每点一次就更慢一点，人多时增量递减
    /// （<c>assets/danmaku.js:1401-1404</c>）。<c>slowFlight</c> 把它换算成「剩余行程按比例拉长」
    /// （<c>assets/danmaku.js:1419-1425</c>），这里做同一件事：从当前进度重开一段更长的关键帧。
    /// </summary>
    private string SlowFlight(Flight flight, int index, int before, int after, double now)
    {
        double remaining = flight.FinishAt - now;
        if (remaining <= 0.02)
            return "剩余行程太短，不减速";

        double progress = flight.ProgressAt(now);
        double scale = ReactionSpeed(before) / ReactionSpeed(Math.Max(1, after));
        // 至少要留住「淡出 + 一点余量」的时间，否则会瞬间消失（站点同一条处理）。
        scale = Math.Max(scale, (LikeGraceMs + FadeOutMs) / 1000.0 / remaining);
        double duration = remaining * scale;

        Visual visual = ElementCompositionPreview.GetElementVisual(flight.Element);
        visual.StopAnimation("Offset.X");
        visual.StopAnimation("Offset.Y");
        visual.StopAnimation("Opacity");

        // 从「此刻实际位置」接着飞，而不是从起点重来。
        double currentX = flight.OffsetX + flight.Dx * progress;
        double currentY = flight.OffsetY + flight.Dy * progress;
        visual.Offset = new Vector3((float)currentX, (float)currentY, 0);
        double restX = flight.Dx * (1 - progress);
        double restY = flight.Dy * (1 - progress);
        AnimateLinear(visual, "Offset.X", currentX, currentX + restX, duration);
        AnimateLinear(visual, "Offset.Y", currentY, currentY + restY, duration);
        AnimateOpacity(visual, duration, fadeIn: false);

        // 站点把减速的那条降到 z-index:0，后面的新气泡从它身上过去（assets/danmaku.css:1689-1691）。
        Canvas.SetZIndex(flight.Element, 0);
        _riding[index] = new Flight(flight.Element, flight.Message, flight.Visual, flight.Left, flight.Top,
            currentX, currentY, restX, restY, now, duration, flight.Width, flight.Height);

        return string.Format(CultureInfo.InvariantCulture,
            "气泡减速 ×{0:0.00}（剩余 {1:0.0}s → {2:0.0}s）", scale, remaining, duration);
    }

    /// <summary>站点 <c>reactionSpeed()</c>，逐字抄。</summary>
    private static double ReactionSpeed(double count) => 0.30 + 0.70 / (1 + 0.5 * count);

    /// <summary>
    /// 3 颗心上浮：左右漂 −18 / +1 / +20、上浮 42px、730ms、错开 45ms、透明度 0→1→0
    /// （<c>assets/danmaku.js:1426-1447</c>）。
    /// </summary>
    private void SpawnHearts(Flight flight, double now)
    {
        Rect rect = flight.RectAt(now);
        double zoom = _settings.FontSize / 15.0;
        double centreX = rect.X + rect.Width / 2;
        double top = rect.Y;

        double[] drifts = [-18 * zoom, 1 * zoom, 20 * zoom];
        for (int index = 0; index < drifts.Length; index++)
        {
            var heart = new TextBlock
            {
                Text = "♥",
                FontSize = 14 * zoom,
                FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI"),
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0x6D, 0x97)),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(heart, centreX + drifts[index] / 3);
            Canvas.SetTop(heart, top);
            Canvas.SetZIndex(heart, 101);
            _sparks.Children.Add(heart);

            Visual visual = ElementCompositionPreview.GetElementVisual(heart);
            visual.CenterPoint = new Vector3((float)(7 * zoom), (float)(7 * zoom), 0);

            var drift = visual.Compositor.CreateVector3KeyFrameAnimation();
            drift.InsertKeyFrame(0f, new Vector3(0f, 0f, 1f));
            drift.InsertKeyFrame(0.24f, new Vector3((float)(drifts[index] / 3), (float)(-12 * zoom), 1f));
            drift.InsertKeyFrame(1f, new Vector3((float)drifts[index], (float)(-42 * zoom), 1f));
            drift.Duration = TimeSpan.FromMilliseconds(SparkMs);
            drift.DelayTime = TimeSpan.FromMilliseconds(index * 45);
            visual.StartAnimation("Offset", drift);

            var pop = visual.Compositor.CreateVector3KeyFrameAnimation();
            pop.InsertKeyFrame(0f, new Vector3(0.55f, 0.55f, 1f));
            pop.InsertKeyFrame(0.24f, new Vector3(1f, 1f, 1f));
            pop.InsertKeyFrame(1f, new Vector3(0.7f, 0.7f, 1f));
            pop.Duration = TimeSpan.FromMilliseconds(SparkMs);
            pop.DelayTime = TimeSpan.FromMilliseconds(index * 45);
            visual.StartAnimation("Scale", pop);

            var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(0.24f, 1f);
            fade.InsertKeyFrame(1f, 0f);
            fade.Duration = TimeSpan.FromMilliseconds(SparkMs);
            fade.DelayTime = TimeSpan.FromMilliseconds(index * 45);
            visual.StartAnimation("Opacity", fade);

            _sparkList.Add((heart, now + (SparkMs + index * 45) / 1000.0 + 0.4));
        }
    }

    // —— AI 思考中（站点 ai-thinking，assets/danmaku.js:498-604）——

    /// <summary>
    /// <c>ai-thinking</c> 的 <c>pending</c> / <c>done</c>：把「鲸尾帧动画 + 哦鲸鲸思考中…」挂到那条<b>提问</b>的
    /// chip 上（正文下面一行），回复到了就撤掉。请求发起时它可能已经飞走 —— 那就记着，等它下次落屏再画。
    /// </summary>
    /// <param name="phase">
    /// 公开相位，只有 <c>waiting / thinking / writing / retry / tool / skill</c> 六个
    /// （<c>api/_danmaku.js:91</c>）。给了就用细一档的文案，没给就是「哦鲸鲸思考中…」。
    /// </param>
    internal void SetThinking(string messageId, bool pending, string? phase = null)
    {
        if (_disposed || messageId.Length == 0)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        string text = ThinkingTextFor(phase);
        if (pending)
            _thinking[messageId] = (text, now);
        else
            _thinking.Remove(messageId);

        int touched = 0;
        int framesPlayed = 0;
        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            Flight flight = _riding[index];
            if (!string.Equals(flight.Message.Id, messageId, StringComparison.Ordinal))
                continue;
            int played = flight.Visual.Thinking?.CurrentFrame ?? 0;
            if (played > framesPlayed)
                framesPlayed = played;
            flight.Visual.SetThinking(pending, text);
            if (pending && flight.Visual.Thinking is { } badge)
                RememberBadge(badge);
            touched++;
        }

        _context.Log.Info($"思考中：{messageId} → {(pending ? $"开（{text}）" : "关")}" +
                          (touched > 0
                              ? $"（改了 {touched} 条在屏芯片，鲸尾帧 {DanmakuChip.ThinkingBadge.FrameTotal} 张" +
                                (pending ? string.Empty : $"，停在线上第 {framesPlayed + 1} 帧") + "）"
                              : "（这条已经飞走了，只记状态）"));
    }

    private void RememberBadge(DanmakuChip.ThinkingBadge badge)
    {
        if (!_thinkingBadges.Contains(badge))
            _thinkingBadges.Add(badge);
    }

    /// <summary>
    /// 徽章文案：给了相位就用站点那张表里的中文（<c>assets/danmaku-activity.js:16-27</c> 的 <c>LABELS</c>），
    /// 没给就是兜底的「哦鲸鲸思考中…」。站点徽章态只显示 <c>label</c>、不显示多行文案（<c>danmaku.js:529</c>）。
    /// </summary>
    private static string ThinkingTextFor(string? phase)
    {
        string label = phase?.Trim().ToLowerInvariant() switch
        {
            "waiting" => "等待回复",
            "thinking" => "思考中",
            "writing" => "输出中",
            "retry" => "等待重试",
            "tool" => "调用工具中",
            "skill" => "查看技能",
            "compaction" => "压缩上下文",
            _ => string.Empty,
        };
        return label.Length == 0 ? DanmakuChip.ThinkingText : $"哦鲸鲸{label}…";
    }

    /// <summary>
    /// 每秒刷新一次（站点 <c>syncThinkingClock</c> 的 1000ms 间隔 + <c>paintThinkingSource</c>，
    /// <c>assets/danmaku.js:572-584</c>）：相位变了文案跟着变，超时没回就自己撤。
    /// </summary>
    private void RefreshThinkingChips(double now)
    {
        if (_thinking.Count == 0)
            return;

        if (now - _thinkingPaintAt < 1.0)
            return;
        _thinkingPaintAt = now;

        foreach ((string id, (string Text, double StartedAt) state) in _thinking.ToArray())
        {
            if (now - state.StartedAt > ThinkingTimeoutMs)
            {
                _context.Log.Info($"思考中：{id} 超过 {ThinkingTimeoutMs:0}s 没有 done，自动撤掉");
                SetThinking(id, false);
                continue;
            }

            for (int index = _riding.Count - 1; index >= 0; index--)
            {
                Flight flight = _riding[index];
                if (string.Equals(flight.Message.Id, id, StringComparison.Ordinal))
                    flight.Visual.RepaintThinking(state.Text);
            }
        }
    }

    /// <summary>
    /// 徽章的进出场收尾：淡出 180ms 结束后真正收起；芯片飞走了就把这条从账上划掉。
    /// 跟着 500ms 的回收扫描走，不为它另开定时器。
    /// </summary>
    private void SweepThinkingBadges()
    {
        for (int index = _thinkingBadges.Count - 1; index >= 0; index--)
        {
            DanmakuChip.ThinkingBadge badge = _thinkingBadges[index];
            if (badge.Root.Parent is null)
            {
                // 芯片已经被回收：帧表已经在 Hide 里停过，直接出账。
                _thinkingBadges.RemoveAt(index);
                continue;
            }
            if (!badge.CanCollapse)
                continue;
            badge.Collapse();
            _thinkingBadges.RemoveAt(index);
        }
    }

    /// <summary>芯片段的中文描述（日志里那条「头行/徽章/点赞有没有」）。</summary>
    private string Describe(string messageId)
    {
        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            if (string.Equals(_riding[index].Message.Id, messageId, StringComparison.Ordinal))
                return _riding[index].Visual.Describe();
        }
        return "（已飞走）";
    }

    // —— 动画（只在合成线程上跑）——

    private static void AnimateLinear(Visual visual, string property, double from, double to, double seconds)
    {
        if (Math.Abs(to - from) < 0.01)
            return;

        ScalarKeyFrameAnimation animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, (float)from);
        animation.InsertKeyFrame(1f, (float)to);
        animation.Duration = TimeSpan.FromSeconds(seconds);
        visual.StartAnimation(property, animation);
    }

    /// <summary>
    /// 淡入 <see cref="FadeInMs"/> / 淡出 <see cref="FadeOutMs"/>，中间保持不透明。
    /// 站点是 smoothstep（<c>paintFlight</c> 里 <c>f×f×(3−2f)</c>），这里用三个中间帧逼近同一根曲线。
    /// </summary>
    private static void AnimateOpacity(Visual visual, double seconds, bool fadeIn)
    {
        double totalMs = seconds * 1000;
        ScalarKeyFrameAnimation animation = visual.Compositor.CreateScalarKeyFrameAnimation();

        if (fadeIn && totalMs > FadeInMs * 2)
        {
            animation.InsertKeyFrame(0f, 0f);
            animation.InsertKeyFrame((float)Math.Min(0.5, FadeInMs / totalMs), 1f);
        }
        else
        {
            animation.InsertKeyFrame(0f, 1f);
        }

        float start = (float)Math.Clamp(1 - Math.Min(0.45, FadeOutMs / totalMs), 0.02, 0.98);
        animation.InsertKeyFrame(start, 1f);
        animation.InsertKeyFrame((float)Math.Clamp(1 - (1 - start) * 0.62, start + 0.01, 0.995), 0.72f);
        animation.InsertKeyFrame((float)Math.Clamp(1 - (1 - start) * 0.3, start + 0.02, 0.998), 0.3f);
        animation.InsertKeyFrame(1f, 0f);
        animation.Duration = TimeSpan.FromSeconds(seconds);
        visual.StartAnimation("Opacity", animation);
    }

    /// <summary>
    /// 爆发窗口里的「缩放脉冲」：一条弹幕只脉冲一次，幅度 6%（站点那边是整层扇开 + 快进，
    /// 这里是观感等价的最小实现）。并发有上限（<see cref="MaxPulses"/>），刷屏时也不会堆。
    /// </summary>
    private void Pulse(Visual visual, double width, double height)
    {
        if (!_effects || _pulseUntil.Count >= MaxPulses)
            return;

        visual.CenterPoint = new Vector3((float)(width / 2), (float)(height / 2), 0);
        Vector3KeyFrameAnimation animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0f, new Vector3(1f, 1f, 1f));
        animation.InsertKeyFrame(0.35f, new Vector3(1.06f, 1.06f, 1f));
        animation.InsertKeyFrame(1f, new Vector3(1f, 1f, 1f));
        animation.Duration = TimeSpan.FromMilliseconds(PulseMs);
        visual.StartAnimation("Scale", animation);

        _pulseUntil.Add(_clock.Elapsed.TotalSeconds + PulseMs / 1000.0);
        _pulses++;
        _burstPulses++;
    }

    // —— 爆发窗口（站点 danmaku.js:1613）——

    private void NoteArrival(double now)
    {
        if (_effects && now - _lastArrival < BurstIntervalMs / 1000.0)
            _burstUntil = now + BurstHoldMs / 1000.0;
        _lastArrival = now;
    }

    // —— 回收 ——

    private void Sweep()
    {
        if (_disposed)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        NoteSweepHealth(now);
        PrunePulses(now);
        PruneSparks(now);
        NoteBurstTransition(now);

        if (_riding.Count == 0)
        {
            // 上一轮还有弹幕在飞、这一轮空了：说明它们飞完被回收了。留一条日志，
            // 否则"元素有没有回收"只能靠肉眼看内存曲线。
            if (_boardWasBusy)
            {
                _boardWasBusy = false;
                _context.Log.Info($"弹幕全部飞完，元素已回收（累计渲染 {_rendered} 条，丢 {_dropped} 条）");
            }
            return;
        }

        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            if (_riding[index].FinishAt > now)
                continue;
            Detach(_riding[index]);
            _riding.RemoveAt(index);
        }

        if (_riding.Count == 0 && _boardWasBusy)
        {
            _boardWasBusy = false;
            _context.Log.Info($"弹幕全部飞完，元素已回收（累计渲染 {_rendered} 条，丢 {_dropped} 条）");
        }
    }

    private void PrunePulses(double now)
    {
        for (int index = _pulseUntil.Count - 1; index >= 0; index--)
        {
            if (_pulseUntil[index] <= now)
                _pulseUntil.RemoveAt(index);
        }
    }

    /// <summary>飘心飞完就摘掉：跟着 500ms 的回收扫描走，不另开定时器。</summary>
    private void PruneSparks(double now)
    {
        for (int index = _sparkList.Count - 1; index >= 0; index--)
        {
            if (_sparkList[index].RemoveAt > now)
                continue;

            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(_sparkList[index].Element);
                visual.StopAnimation("Offset");
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                _sparks.Children.Remove(_sparkList[index].Element);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                // 已经跟着外壳一起摘掉了。
            }
            _sparkList.RemoveAt(index);
        }
    }

    /// <summary>爆发窗口的开 / 收各打一条，用来对账「触发了几次、峰值多少、脉冲几次、UI 线程抖没抖」。</summary>
    private void NoteBurstTransition(double now)
    {
        if (!_burstOpen && now < _burstUntil)
        {
            _burstOpen = true;
            _bursts++;
            _burstPeak = _riding.Count;
            _burstColors.Clear();
            _burstPulses = 0;
            // 抖动与单条成本只算爆发这一段：这样那两行数字说的就是「刷屏时」的情况，
            // 不会被启动时的建窗、开主题视频、拉云档案混进来。
            _maxSweepDriftMs = 0;
            _addTicks = 0;
            _addCount = 0;
            _context.Log.Info($"爆发开始：{BurstIntervalMs:0}ms 内连续来弹幕 → 扇开 + 缩放脉冲，窗口 {BurstHoldMs:0}ms" +
                              $"（在屏 {_riding.Count} 条，列 {Math.Max(1, _columnFreeAt.Count)} 个）");
            return;
        }

        if (!_burstOpen || now < _burstUntil)
            return;

        _burstOpen = false;
        double averageUs = _addCount == 0 ? 0 : _addTicks * 1_000_000.0 / Stopwatch.Frequency / _addCount;
        _context.Log.Info($"爆发结束：第 {_bursts} 次 · 峰值在屏 {_burstPeak:0} 条（上限 {MaxOnScreen}）· " +
                          $"脉冲 {_burstPulses} 次 · 语义色 {_burstColors.Count} 种「{string.Join("、", _burstColors)}」· " +
                          $"累计丢 {_dropped} 条 · 单条绘制平均 {averageUs:0.0}µs · " +
                          $"UI 线程最大抖动 {_maxSweepDriftMs:0}ms");
    }

    /// <summary>
    /// UI 线程健康度：回收扫描是 500ms 一次，实际间隔比它长多少 = 这 500ms 里 UI 线程被别人占了多久。
    /// 不装每帧回调（那正是我们不想用的东西），所以这是「不卡」的旁证而不是帧率计。
    /// </summary>
    private void NoteSweepHealth(double now)
    {
        if (_lastSweepAt > 0)
        {
            double drift = (now - _lastSweepAt) * 1000 - SweepInterval.TotalMilliseconds;
            if (drift > _maxSweepDriftMs)
                _maxSweepDriftMs = drift;
        }
        _lastSweepAt = now;
    }

    private void Detach(Flight flight)
    {
        try
        {
            Visual visual = ElementCompositionPreview.GetElementVisual(flight.Element);
            visual.StopAnimation("Offset.X");
            visual.StopAnimation("Offset.Y");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            _root.Children.Remove(flight.Element);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // 已经被宿主一起摘掉了。
        }
    }

    private void ClearBoard()
    {
        foreach (Flight flight in _riding)
            Detach(flight);
        _riding.Clear();
        _sparkList.Clear();
        _sparks.Children.Clear();
        _thinkingBadges.Clear();
        for (int index = 0; index < _laneFreeAt.Count; index++)
            _laneFreeAt[index] = 0;
        for (int index = 0; index < _columnFreeAt.Count; index++)
            _columnFreeAt[index] = 0;
        _pulseUntil.Clear();
        _burstUntil = 0;
        _burstOpen = false;
        _lastArrival = double.NegativeInfinity;
    }

    // —— 可见带 / 命中用到的几何 ——

    /// <summary>
    /// 画布坐标系里<b>真正看得见</b>的那块矩形。
    ///
    /// <para>外壳做两件事：给套住画布的窗口设 <see cref="UIElement.Clip"/>（弹幕带），
    /// 给自己设 <see cref="UIElement.RenderTransform"/> 平移（出弹点）。这两样都在
    /// 画布自己的可视树上（<c>Root.Parent</c> / <c>Root.RenderTransform</c>），
    /// 只读地反算一下就知道可见带在哪 —— 上飘的起终点、命中判据都要用它。</para>
    ///
    /// <para>读不到（外壳换了实现、还没布局、或者插件被单独拿来用）就退回整块画布：
    /// 位置不会算错，只是靠近带边的那一截可能被裁掉。</para>
    /// </summary>
    private Rect VisibleBand()
    {
        if (_root.Parent is UIElement window && window.Clip is RectangleGeometry clip)
        {
            double shiftX = 0;
            double shiftY = 0;
            if (_root.RenderTransform is TranslateTransform shift)
            {
                shiftX = shift.X;
                shiftY = shift.Y;
            }

            double left = Math.Max(0, clip.Rect.X - shiftX);
            double top = Math.Max(0, clip.Rect.Y - shiftY);
            double right = Math.Min(_width, clip.Rect.X + clip.Rect.Width - shiftX);
            double bottom = Math.Min(_height, clip.Rect.Y + clip.Rect.Height - shiftY);
            if (right - left > 80 && bottom - top > 60)
                return new Rect(left, top, right - left, bottom - top);
        }

        return new Rect(0, 0, Math.Max(0, _width), Math.Max(0, _height));
    }

    /// <summary>两个矩形的交集；不相交返回 <see cref="Rect.Empty"/>（WinRT 的 <c>Rect.Intersect</c> 是原地改的，不能用）。</summary>
    private static Rect Overlap(Rect first, Rect second)
    {
        double left = Math.Max(first.X, second.X);
        double top = Math.Max(first.Y, second.Y);
        double right = Math.Min(first.X + first.Width, second.X + second.Width);
        double bottom = Math.Min(first.Y + first.Height, second.Y + second.Height);
        return right <= left || bottom <= top ? Rect.Empty : new Rect(left, top, right - left, bottom - top);
    }

    private void LogBandIfChanged(Rect band)
    {
        if (Math.Abs(band.X - _loggedBand.X) < 24 && Math.Abs(band.Y - _loggedBand.Y) < 24 &&
            Math.Abs(band.Height - _loggedBand.Height) < 24)
            return;

        _loggedBand = band;
        _context.Log.Info(string.Format(CultureInfo.InvariantCulture,
            "可见带：x {0:0}–{1:0} · y {2:0}–{3:0}（画布 {4:0}×{5:0}，读自外壳的裁剪 + 平移）",
            band.X, band.Right, band.Y, band.Bottom, _width, _height));
    }

    // —— 日志 ——

    /// <summary>
    /// 启动时把整张配色表打出来（语义名 → 字色 / 底色 / 边框），顺带算一次对比度：
    /// 字色在「底色叠在纯黑上」和「底色叠在纯白上」两个背景下各是多少 ——
    /// 深色主题与浅色主题就是这两个极端，谁掉到 3.0 以下就单独警告。
    /// </summary>
    private void LogPalette()
    {
        var parts = new List<string>(DanmakuColors.All.Count);
        var weak = new List<string>();
        double worst = double.MaxValue;

        foreach (DanmakuPalette palette in DanmakuColors.All)
        {
            byte surfaceAlpha = SurfaceAlpha(palette);
            parts.Add($"{palette.Name} 字{palette.InkHex}/底{palette.SurfaceHex}/边{palette.BorderHex}");

            (double onDark, double onLight) = DanmakuColors.ContrastReport(palette, surfaceAlpha);
            double floor = Math.Min(onDark, onLight);
            if (floor < worst)
                worst = floor;
            if (floor < 3.0)
                weak.Add($"{palette.Name}({floor:0.0}:1)");
        }

        _context.Log.Info($"配色表 {DanmakuColors.All.Count} 类（站点 _danmaku-appearance.js + danmaku.css）：");
        foreach (string part in parts)
            _context.Log.Info("  " + part);

        _context.Log.Info($"对比度自检：字 vs 底（叠黑 / 叠白）最低 {worst:0.0}:1" +
                          (weak.Count == 0 ? "，全部 ≥ 3.0:1" : $"，低于 3.0 的有：{string.Join("、", weak)}"));
    }

    private static string Clip(string text) => text.Length <= 14 ? text : string.Concat(text.AsSpan(0, 14), "…");

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_sweep is not null)
        {
            try
            {
                _sweep.Stop();
                if (_sweepTick is not null)
                    _sweep.Tick -= _sweepTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                // Timer already gone with the dispatcher.
            }
            _sweep = null;
            _sweepTick = null;
        }

        ClearBoard();
        _root.Children.Clear();
        _context.Log.Info($"弹幕画布已关闭（本次渲染 {_rendered} 条，丢 {_dropped} 条，峰值在屏 {_peakOnScreen} 条，" +
                          $"爆发 {_bursts} 次，脉冲 {_pulses} 次）");
    }
}
