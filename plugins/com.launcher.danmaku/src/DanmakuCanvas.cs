using System.Diagnostics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 原生弹幕画布：<see cref="Canvas"/> + 每条一个 <see cref="Border"/>（半透明底 + 文字），
/// 横向滚动交给 Composition，不用 rAF、也不逐帧摆元素。
///
/// 为什么是 Composition 而不是每帧改 <c>Canvas.Left</c> 或 <c>DispatcherQueueTimer(16ms)</c>：
/// <list type="bullet">
/// <item>关键帧动画跑在合成线程上，UI 线程卡一下（切页、开面板、GC）弹幕也不会顿；</item>
/// <item>动画只改 <c>Visual.Offset.X</c>，不触发 XAML 布局 —— 每帧改 Left 会让 20 条弹幕
/// 每帧重新 measure/arrange 一遍，那才是真的卡；</item>
/// <item>唯一的定时器是一个 500ms 的回收扫描（不是逐帧），负责把飞完的元素摘掉。</item>
/// </list>
///
/// 轨道是固定条数、按「最早空出来」挑：所有弹幕同速，所以只要保证同轨后一条的起点
/// 在前一条尾巴进屏之后，就不会重叠 —— 不需要网页那边的一维碰撞求解。
/// </summary>
internal sealed class DanmakuCanvas : IDisposable
{
    private const double HorizontalGap = 36;
    private const double LaneGap = 6;
    private const double TopPadding = 10;
    private const int MaxOnScreen = 48;
    private const int PendingLimit = 8;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMilliseconds(500);

    private readonly Canvas _root = new() { IsHitTestVisible = false };
    private readonly IOverlayContext _context;
    private readonly DanmakuSettings _settings;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<Riding> _riding = [];
    private readonly List<double> _laneFreeAt = [];
    private readonly List<DanmakuMessage> _pending = [];

    private DispatcherQueueTimer? _sweep;
    private Windows.Foundation.TypedEventHandler<DispatcherQueueTimer, object>? _sweepTick;
    private double _width;
    private double _height;
    private bool _paused;
    private bool _disposed;
    private int _rendered;
    private int _dropped;
    private bool _boardWasBusy;

    private sealed record Riding(FrameworkElement Element, double FinishAt);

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

        RebuildLanes();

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
    }

    internal FrameworkElement Root => _root;

    /// <summary>后台线程调用：投递到 UI 线程再画。</summary>
    internal void Submit(DanmakuMessage message)
    {
        if (_disposed || _dispatcher is null)
            return;
        if (!_dispatcher.TryEnqueue(() =>
            {
                try
                {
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
    /// 设置变了（字号 / 轨道 / 速度 / 透明度）：重算轨道、清屏。
    /// 已经在飞的元素用的是旧字号与旧时长，留着只会新旧混在一起，清掉更干净。
    /// </summary>
    internal void ApplySettings()
    {
        if (_disposed)
            return;
        RebuildLanes();
        ClearBoard();
        _context.Log.Info($"已应用新设置：{_laneFreeAt.Count} 条轨道，字号 {_settings.FontSize:0.#}px");
    }

    private void OnGeometryChanged(double width, double height)
    {
        _width = width;
        _height = height;
        _root.Width = width;
        _root.Height = height;
        // 轨道数跟着高度变，在飞的弹幕坐标全部失效，直接清屏重来（网页那边也是重算 + 平移）。
        RebuildLanes();
        ClearBoard();
        _context.Log.Info($"弹幕区域 {width:0}×{height:0}，{_laneFreeAt.Count} 条轨道");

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
        if (_laneFreeAt.Count == 0)
        {
            RebuildLanes();
            if (_laneFreeAt.Count == 0)
            {
                if (_pending.Count < PendingLimit)
                    _pending.Add(message);
                return;
            }
        }

        if (message.IsGuest && !_settings.ShowGuests)
            return;
        if (_settings.IsBlocked(message.Text) ||
            (_settings.BlockedWords.Count > 0 && _settings.IsBlocked(message.Nickname)))
            return;
        if (_riding.Count >= MaxOnScreen)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        FrameworkElement chip = BuildChip(message);
        chip.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        double chipWidth = Math.Ceiling(chip.DesiredSize.Width);
        double chipHeight = Math.Ceiling(chip.DesiredSize.Height);
        if (chipWidth <= 0 || chipHeight <= 0)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        double speed = _settings.Speed;
        double duration = (_width + chipWidth) / speed;

        int lane = PickLane(now, speed);
        if (lane < 0)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        double top = TopPadding + lane * LaneHeight() + Math.Max(0, (LaneHeight() - chipHeight) / 2);
        Canvas.SetLeft(chip, 0);
        Canvas.SetTop(chip, top);
        _root.Children.Add(chip);

        // 起点在画布右边外，终点在左边外；只动 Offset.X，不动布局。
        Visual visual = ElementCompositionPreview.GetElementVisual(chip);
        Compositor compositor = visual.Compositor;

        ScalarKeyFrameAnimation slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0f, (float)_width);
        slide.InsertKeyFrame(1f, (float)-chipWidth);
        slide.Duration = TimeSpan.FromSeconds(duration);
        visual.StartAnimation("Offset.X", slide);

        // 快出屏时淡一下，比整条硬生生消失自然。
        ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 1f);
        fade.InsertKeyFrame(0.86f, 1f);
        fade.InsertKeyFrame(1f, 0f);
        fade.Duration = TimeSpan.FromSeconds(duration);
        visual.StartAnimation("Opacity", fade);

        _laneFreeAt[lane] = now + (chipWidth + HorizontalGap) / speed;
        _riding.Add(new Riding(chip, now + duration));

        _rendered++;
        _boardWasBusy = true;
        if (_rendered == 1 || _rendered % 10 == 0)
            _context.Log.Info($"渲染 {_rendered} 条弹幕，当前在屏 {_riding.Count} 条");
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

    private FrameworkElement BuildChip(DanmakuMessage message)
    {
        var text = new TextBlock
        {
            FontSize = _settings.FontSize,
            FontWeight = FontWeights.Normal,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF4, 0xF6, 0xFA)),
            IsTextSelectionEnabled = false,
        };

        if (message.Nickname.Length > 0)
        {
            text.Inlines.Add(new Run
            {
                Text = message.Nickname + " ",
                Foreground = new SolidColorBrush(NicknameColor(message.Color)),
                FontWeight = FontWeights.SemiBold,
            });
        }
        text.Inlines.Add(new Run { Text = message.Text });

        byte alpha = (byte)Math.Clamp(255 * _settings.Opacity, 0, 255);
        return new Border
        {
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, 0x12, 0x14, 0x1A)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(alpha * 0.6), 0x6C, 0x8A, 0xA8)),
            BorderThickness = new Thickness(1),
            CornerRadius = ChipCornerRadius(),
            Padding = new Thickness(10, 4, 10, 4),
            Child = text,
        };
    }

    /// <summary>
    /// 气泡圆角跟着窗口风格：Win10 档外壳把 <c>ControlCornerRadius</c> 写成 0，这里就必须
    /// 是直角（和宿主 LauncherCornerStyle 同一个判据，只是插件拿不到那个 internal 类型）。
    /// </summary>
    private static CornerRadius ChipCornerRadius()
    {
        if (Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value) &&
            value is CornerRadius radius && radius.TopLeft <= 0)
            return new CornerRadius(0);
        return new CornerRadius(8);
    }

    /// <summary>站点 <c>color</c> 枚举到聊天文字的映射；不认识的走默认色。</summary>
    private static Windows.UI.Color NicknameColor(string color) => color switch
    {
        "moderator-teal" => Windows.UI.Color.FromArgb(0xFF, 0x3F, 0xC1, 0xA6),
        "ai-blue" => Windows.UI.Color.FromArgb(0xFF, 0x6E, 0xA8, 0xFF),
        "rose" => Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x8F, 0xB1),
        "mint" => Windows.UI.Color.FromArgb(0xFF, 0x74, 0xE0, 0xB4),
        "sky" => Windows.UI.Color.FromArgb(0xFF, 0x7C, 0xC4, 0xFF),
        "lemon" => Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xD1, 0x66),
        "star-scout" => Windows.UI.Color.FromArgb(0xFF, 0xE8, 0xC2, 0x6A),
        _ => Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x9C, 0xC4),
    };

    private void Sweep()
    {
        if (_disposed || _riding.Count == 0)
        {
            // 上一轮还有弹幕在飞、这一轮空了：说明它们飞完被回收了。留一条日志，
            // 否则"元素有没有回收"只能靠肉眼看内存曲线。
            if (!_disposed && _boardWasBusy)
            {
                _boardWasBusy = false;
                _context.Log.Info($"弹幕全部飞出，元素已回收（累计渲染 {_rendered} 条）");
            }
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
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
            _context.Log.Info($"弹幕全部飞出，元素已回收（累计渲染 {_rendered} 条）");
        }
    }

    private void Detach(Riding riding)
    {
        try
        {
            ElementCompositionPreview.GetElementVisual(riding.Element).StopAnimation("Offset.X");
            _root.Children.Remove(riding.Element);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // 已经被宿主一起摘掉了。
        }
    }

    private void ClearBoard()
    {
        foreach (Riding riding in _riding)
            Detach(riding);
        _riding.Clear();
        for (int index = 0; index < _laneFreeAt.Count; index++)
            _laneFreeAt[index] = 0;
    }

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
        _context.Log.Info($"弹幕画布已关闭（本次渲染 {_rendered} 条，丢 {_dropped} 条）");
    }
}

