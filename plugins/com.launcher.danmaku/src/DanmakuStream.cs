using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 站点弹幕流（SSE）客户端。
///
/// 协议就是站点 <c>/api/danmaku/events</c> 说的那套：<c>id:</c> / <c>event:</c> / <c>data:</c>
/// 行，空行分帧，<c>:</c> 开头是心跳注释。匿名可用（服务端发设备 Cookie），这里不碰身份。
///
/// 三条硬性行为：
/// <list type="number">
/// <item>断流按 2/4/8/16/30 秒退避重连，收到过数据就把退避打回最短；</item>
/// <item>重连带上 <c>Last-Event-ID</c>，站点会给 15 秒的重放窗口，断一次不丢弹幕；</item>
/// <item>窗口最小化时<b>继续读流</b>（这样 TCP 不会僵死、心跳照收），只是不解析成消息 ——
/// 对应网页那边的 <c>document.hidden</c>。</item>
/// </list>
///
/// 任何网络 / 解析错误都在这里吃掉并记日志，绝不往上抛：弹幕挂了顶多没弹幕，
/// 不能把启动器带崩。
/// </summary>
internal sealed class DanmakuStream : IDisposable
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
    ];

    private readonly IPluginLog _log;
    private readonly IHttpAccess _http;
    private readonly Func<string> _url;
    private readonly CancellationTokenSource _cts = new();

    private Task _loop = Task.CompletedTask;
    private volatile bool _paused;
    private int _received;
    private int _skippedWhilePaused;
    private string? _lastEventId;
    private string _availability = string.Empty;
    private bool _retryHintLogged;
    private bool _disposed;

    internal DanmakuStream(IPluginLog log, IHttpAccess http, Func<string> url)
    {
        _log = log;
        _http = http;
        _url = url;
    }

    /// <summary>一条公开弹幕。在后台线程上触发，订阅方自己投递到 UI 线程。</summary>
    internal event Action<DanmakuMessage>? Received;

    /// <summary>
    /// 一条 <c>event: like</c> 帧（别人点了赞 / 自己的点赞被广播回来）。
    /// 同样在后台线程上触发，字段只有「哪条、现在几个赞」。
    /// </summary>
    internal event Action<DanmakuLikeCount>? LikeReceived;

    /// <summary>「哦鲸鲸正在想」的中间态：pending 登记、done 撤销（站点 ai-thinking 事件）。</summary>
    internal event Action<DanmakuThinkingState>? ThinkingChanged;

    /// <summary>
    /// 「我现在还能不能发言」变了：一帧 <c>event: mute</c>，负载就是站点 <c>sendMuteStatus()</c> 的
    /// <c>{ muted, expiresAt, source? }</c>（<c>_danmaku.js:1335-1342、1576</c> 发出）。
    ///
    /// <para>连接建立时站点只在<b>被禁言</b>的情况下补发一次（<c>open()</c> 里 <c>if (initialMute?.muted)</c>），
    /// 解禁时会推 <c>{ muted:false, expiresAt:null }</c>（<c>liftMute</c> → <c>notify</c>），
    /// 所以「没收到帧」= 维持原状，不是「没被禁言」。</para>
    ///
    /// <para>在后台读流线程上触发，订阅方自己投递到 UI 线程。</para>
    /// </summary>
    internal event Action<DanmakuMuteState>? MuteChanged;

    internal int ReceivedCount => Volatile.Read(ref _received);

    internal void Start()
    {
        if (_disposed || !_loop.IsCompleted)
            return;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>最小化 / 恢复。只影响「要不要解析」，连接不动。</summary>
    internal void SetPaused(bool paused)
    {
        if (_paused == paused)
            return;
        _paused = paused;
        _log.Info(paused
            ? "窗口最小化：暂停解析弹幕，连接保持"
            : $"窗口恢复：继续解析弹幕（期间跳过 {Volatile.Read(ref _skippedWhilePaused)} 条）");
    }

    private async Task RunAsync(CancellationToken token)
    {
        int attempt = 0;
        while (!token.IsCancellationRequested)
        {
            bool gotData = false;
            try
            {
                gotData = await ReadOnceAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                // HttpRequestException / IOException / UriFormatException … 全是「这一轮没成」。
                _log.Warn($"弹幕流中断：{error.GetType().Name} — {error.Message}");
            }

            if (token.IsCancellationRequested)
                break;

            TimeSpan delay = Backoff[Math.Min(attempt, Backoff.Length - 1)];
            attempt = gotData ? 1 : Math.Min(attempt + 1, Backoff.Length - 1);
            _log.Info($"{delay.TotalSeconds:0} 秒后重连弹幕流（第 {attempt} 次）");
            try
            {
                await Task.Delay(delay, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        _log.Info($"已断开弹幕流（本次累计收到 {ReceivedCount} 条）");
    }

    /// <summary>连一次、读到断为止。返回值表示这轮有没有真的接到数据。</summary>
    private async Task<bool> ReadOnceAsync(CancellationToken token)
    {
        string url = _url();
        using HttpClient client = _http.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (_lastEventId is { Length: > 0 } lastId)
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastId);

        using HttpResponseMessage response =
            await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

        if (!response.IsSuccessStatusCode)
        {
            _log.Warn($"弹幕流握手失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            return false;
        }
        _log.Info($"已连接弹幕流：{url} · HTTP {(int)response.StatusCode} · " +
                  $"{response.Content.Headers.ContentType} · 路由={_http.DescribeRoute()}");

        using Stream body = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: false);

        var data = new StringBuilder();
        string? eventName = null;
        bool gotData = false;

        while (!token.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(token);
            if (line is null)
            {
                _log.Warn("弹幕流被服务端关闭");
                break;
            }

            if (line.Length == 0)
            {
                if (Dispatch(eventName, data.ToString()))
                    gotData = true;
                eventName = null;
                data.Clear();
                continue;
            }

            // ": keepalive" 心跳，整行忽略。
            if (line[0] == ':')
                continue;

            int colon = line.IndexOf(':');
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' '))
                value = value[1..];

            switch (field)
            {
                case "event":
                    eventName = value;
                    break;
                case "data":
                    if (data.Length > 0)
                        data.Append('\n');
                    data.Append(value);
                    break;
                case "id":
                    // 断线重放靠它：站点在 Last-Event-ID 上开 15 秒窗口。
                    if (value.Length > 0)
                        _lastEventId = value;
                    break;
                case "retry":
                    // 站点建议 5000ms；本插件用自己的退避表，这里只把建议值记一次，方便对账。
                    if (!_retryHintLogged)
                    {
                        _retryHintLogged = true;
                        _log.Info($"服务端建议重连间隔 {value}ms（插件按 2/4/8/16/30 秒退避）");
                    }
                    break;
            }
        }
        return gotData;
    }

    /// <summary>处理一帧。返回 true 表示这是一条真弹幕（用于判断「这轮接到过数据」）。</summary>
    private bool Dispatch(string? eventName, string payload)
    {
        if (payload.Length == 0)
            return false;

        if (eventName is not null)
        {
            // availability 是实时区总开关，like 交给动作层刷新计数，mute 决定输入框能不能用；
            // 其余命名事件（remove / community-vote / word-review）不做：插件不负责管理台那套东西。
            if (eventName == "availability" && payload != _availability)
            {
                _availability = payload;
                _log.Info($"实时区状态：{payload}");
            }
            else if (eventName == "like")
            {
                RaiseLike(payload);
            }
            else if (eventName == "ai-thinking")
            {
                RaiseThinking(payload);
            }
            else if (eventName == "mute")
            {
                RaiseMute(payload);
            }
            return false;
        }

        if (_paused)
        {
            Interlocked.Increment(ref _skippedWhilePaused);
            return false;
        }

        if (!DanmakuMessage.TryParse(payload, out DanmakuMessage? message) || message is null)
        {
            _log.Warn("弹幕解析失败，已跳过（字段不认识或不是 JSON）");
            return false;
        }

        int count = Interlocked.Increment(ref _received);
        if (count == 1 || count % 10 == 0)
            _log.Info($"收到 {count} 条弹幕");

        try
        {
            Received?.Invoke(message);
        }
        catch (Exception error)
        {
            // 渲染侧的异常不能顺着读流线程抛，否则连接会被当成"网络错误"重连。
            _log.Error("弹幕投递失败", error);
        }
        return true;
    }

    /// <summary>处理一帧 <c>event: like</c>：站点推的是 <c>{ id, count }</c>。</summary>
    /// <summary>解析 ai-thinking 帧：{ messageId, state: pending|done, activity.phase }。</summary>
    private void RaiseThinking(string payload)
    {
        if (ThinkingChanged is not { } handler)
            return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);
            JsonElement root = doc.RootElement;
            string id = root.TryGetProperty("messageId", out var idValue) && idValue.ValueKind == JsonValueKind.String
                ? idValue.GetString() ?? string.Empty
                : string.Empty;
            string state = root.TryGetProperty("state", out var stateValue) && stateValue.ValueKind == JsonValueKind.String
                ? stateValue.GetString() ?? string.Empty
                : string.Empty;
            if (id.Length == 0 || state is not ("pending" or "done"))
                return;
            string phase = string.Empty;
            if (root.TryGetProperty("activity", out var activity) && activity.ValueKind == JsonValueKind.Object
                && activity.TryGetProperty("phase", out var phaseValue) && phaseValue.ValueKind == JsonValueKind.String)
                phase = phaseValue.GetString() ?? string.Empty;
            handler(new DanmakuThinkingState(id, state == "pending", phase));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            _log.Info($"ai-thinking 帧解析失败：{error.Message}");
        }
    }
    /// <summary>
    /// 处理一帧 <c>event: mute</c>。判据逐条对照站点前端 <c>setMute()</c>（<c>assets/danmaku.js:3335-3351</c>）：
    /// <c>muted</c> 必须是布尔，<c>muted:true</c> 且 <c>expiresAt</c> 非 null 时必须能解析成时间，
    /// 已经过期的一帧按「没被禁言」处理；<c>source</c> 只有 <c>"community"</c> 一个取值。
    /// 负载里没有任何身份字段，日志只打状态本身。
    /// </summary>
    private void RaiseMute(string payload)
    {
        if (!DanmakuMuteState.TryParse(payload, out DanmakuMuteState state))
        {
            _log.Warn("禁言帧解析失败，已跳过（字段不认识或不是 JSON）");
            return;
        }

        _log.Info($"禁言状态：{state.Describe()}");

        // 浮层拿不到这个 Stream 实例（插件装配不在本次改动范围），所以同时投进全局中枢。
        DanmakuMuteHub.Publish(state);

        Action<DanmakuMuteState>? handler = MuteChanged;
        if (handler is null)
            return;
        try
        {
            handler(state);
        }
        catch (Exception error)
        {
            // 订阅方抛异常不能顺着读流线程走，否则会被当成网络错误触发重连。
            _log.Error("禁言状态投递失败", error);
        }
    }

    private void RaiseLike(string payload)
    {
        Action<DanmakuLikeCount>? handler = LikeReceived;
        if (handler is null)
            return;

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            string id = root.TryGetProperty("id", out JsonElement idValue) &&
                        idValue.ValueKind == JsonValueKind.String
                ? idValue.GetString() ?? string.Empty
                : string.Empty;
            if (id.Length == 0)
                return;

            int count = root.TryGetProperty("count", out JsonElement countValue) &&
                        countValue.ValueKind == JsonValueKind.Number &&
                        countValue.TryGetInt32(out int parsed)
                ? parsed
                : 0;

            handler(new DanmakuLikeCount(id, Math.Max(0, count)));
        }
        catch (JsonException)
        {
            _log.Warn("点赞帧解析失败，已跳过");
        }
        catch (Exception error)
        {
            // 订阅方抛异常不能顺着读流线程走，否则会被当成网络错误触发重连。
            _log.Error("点赞帧投递失败", error);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down.
        }
        _cts.Dispose();
    }
}

/// <summary>
/// 一条公开弹幕（SSE 帧、<c>/recent</c>、<c>/history</c>、发送回执都是同一个结构）。
///
/// 画得出来的字段放主构造参数：Id / Text / Nickname / Color / IsGuest。
/// 其余原样收下、不解读，交给动作层和 UI 自己决定要不要用：
/// <list type="bullet">
/// <item><see cref="Kind"/>：空 = 普通弹幕，<c>ai</c> = 哦鲸鲸的回复，<c>moderation</c> = 管理公告；</item>
/// <item><see cref="ReplyTo"/>：这条回复的是哪条（AI 回复靠它挂到你的问题上）；</item>
/// <item><see cref="Admin"/> / <see cref="Staff"/> / <see cref="Member"/> / <see cref="Sponsor"/>：身份标记；</item>
/// <item><see cref="RankTag"/> / <see cref="RankTags"/>：<b>装备的身份标签</b>（见 <see cref="VisibleRankTags"/>）；</item>
/// <item><see cref="Uid"/>：站点账号 id（哦鲸鲸固定 0，游客没有这个字段）；</item>
/// <item><see cref="Mentions"/> / <see cref="Likes"/> / <see cref="CreatedAt"/>：@ 关系、赞数、时间戳。</item>
/// </list>
///
/// <b>为什么保留而不是丢弃</b>：站点改一个字段我们最多少画一点装饰，但如果连"这是 AI 回复"
/// 都解析不出来，UI 就永远分不出它和普通弹幕。
/// </summary>
internal sealed record DanmakuMessage(
    string Id,
    string Text,
    string Nickname,
    string Color,
    bool IsGuest)
{
    private const int MaxTextLength = 200;
    private const int MaxNicknameLength = 24;
    private const int MaxMentions = 5;

    private const string AiKind = "ai";
    private const string ModerationKind = "moderation";
    private const string AiColor = "ai-blue";

    /// <summary>站点消息类型：空 = 普通弹幕，<c>ai</c> = 哦鲸鲸，<c>moderation</c> = 管理公告。</summary>
    internal string Kind { get; init; } = string.Empty;

    /// <summary>被回复那条的 id（<c>kind:"ai"</c> 的消息一定带它）。</summary>
    internal string ReplyTo { get; init; } = string.Empty;

    /// <summary>站点账号 id；没这个字段时是 -1（游客）。哦鲸鲸固定 0。</summary>
    internal int Uid { get; init; } = -1;

    internal bool Admin { get; init; }

    /// <summary>staff 的值（<c>owner</c> / <c>admin</c> / <c>moderator</c>），不是标记时为空。</summary>
    internal string Staff { get; init; } = string.Empty;

    internal bool Member { get; init; }

    internal bool Sponsor { get; init; }

    /// <summary>站点给了 <c>anonymous:true</c>（匿名镜像消息）：头行整个不建，也不挂徽章。</summary>
    internal bool Anonymous { get; init; }

    /// <summary>
    /// 站点 <c>RANK_NAMES</c> 的六个徽章键（<c>assets/danmaku-renderer.js:48-56</c>），顺序即站点顺序。
    /// </summary>
    internal static readonly string[] RankTagKeys = ["owner", "admin", "moderator", "sponsor", "star-scout", "vice-city"];

    /// <summary>站点「这次不挂徽章」的哨兵值（<c>assets/danmaku-renderer.js:113</c>）。</summary>
    internal const string RankTagNone = "none";

    /// <summary>
    /// 这条弹幕<b>装备的那一个</b>身份标签（站点旧字段 <c>rankTag</c>）：六个徽章键之一，
    /// <see cref="RankTagNone"/> 表示「明确不挂」，空串表示站点没给这个字段（自动模式）。
    /// 站点只在 <c>member === true</c>、非匿名、非公告时下发（<c>assets/danmaku-renderer.js:96</c>）。
    /// </summary>
    internal string RankTag { get; init; } = string.Empty;

    /// <summary>
    /// 这条弹幕<b>装备的身份标签列表</b>（站点 <c>rankTags</c>，顺序就是显示顺序）：
    /// <c>null</c> = 站点没给这个字段（自动模式 → 退回 staff + sponsor）；
    /// 空列表 = 明确一个都不挂。站点 <c>member === true</c> 且非匿名、非公告时才认这个字段
    /// （<c>assets/danmaku-renderer.js:78-81</c>）。这<b>不是</b>"账号拥有的全部"：
    /// 站点把发送方选中的那几个原样回填到消息里（<c>api/_danmaku.js:889-923</c> 校验过授权）。
    /// </summary>
    internal IReadOnlyList<string>? RankTags { get; init; }

    /// <summary>
    /// 这条弹幕该挂哪些徽章，逐条对照站点 <c>visibleRankTags</c>（<c>assets/danmaku-renderer.js:111-116</c>）：
    /// <list type="number">
    /// <item>有 <c>rankTags</c> 数组 → <b>原样用它</b>（顺序也不动，站点就是这样画的）；</item>
    /// <item>否则 <c>rankTag === 'none'</c> → 空（明确不挂）；</item>
    /// <item>否则 <c>rankTag</c> 有值 → 就那一个；</item>
    /// <item>两个字段都没有 → <c>[staff, sponsor]</c>，staff 在前、共创在后（站点自己的自动档）。</item>
    /// </list>
    /// <para>AI 不在这里：站点是 <c>appendIdentity</c> 直接给「AI 纪委」并 return
    /// （<c>assets/danmaku-renderer.js:151-157</c>），由调用方先判 <see cref="IsAi"/>。</para>
    /// </summary>
    internal IReadOnlyList<string> VisibleRankTags
    {
        get
        {
            if (RankTags is { } tags)
                return tags;
            if (string.Equals(RankTag, RankTagNone, StringComparison.Ordinal))
                return [];
            if (RankTag.Length > 0)
                return [RankTag];

            // 站点 parseItem 的第 71 行：staff 只认 owner / admin / moderator，认不出但 admin 为真时算 admin。
            string staff = StaffKey;
            return (staff.Length, Sponsor) switch
            {
                (0, false) => [],
                (0, true) => ["sponsor"],
                (_, false) => [staff],
                (_, true) => [staff, "sponsor"],
            };
        }
    }

    /// <summary>
    /// 站点认的 staff 键（<c>assets/danmaku-renderer.js:70-71</c>）：公告与 AI 一律<b>不算</b> staff
    /// （站点那两个分支是 <c>!isModeration &amp;&amp; !ai &amp;&amp; …</c>），
    /// 值不认识但 <see cref="Admin"/> 为真时算 <c>admin</c>，否则空。
    /// </summary>
    internal string StaffKey
    {
        get
        {
            if (IsModeration || IsAi)
                return string.Empty;
            string staff = Staff.Trim().ToLowerInvariant();
            if (staff is "owner" or "admin" or "moderator")
                return staff;
            return Admin ? "admin" : string.Empty;
        }
    }

    /// <summary>服务器给的赞数；没有这个字段就是 0。</summary>
    internal int Likes { get; init; }

    /// <summary>被 @ 的人的 uid（站点在消息里放的是 <c>{uid,name}</c> 对象，这里只留 uid）。</summary>
    internal IReadOnlyList<int> Mentions { get; init; } = [];

    /// <summary>发布时间（ISO 8601 字符串，站点原样给的）。</summary>
    internal string CreatedAt { get; init; } = string.Empty;

    /// <summary>这是一条 AI 回复吗（宽松）：站点用 <c>kind:"ai"</c> 记号鲸鲸。</summary>
    internal bool IsAi => string.Equals(Kind, AiKind, StringComparison.Ordinal);

    /// <summary>这是一条管理公告吗。</summary>
    internal bool IsModeration => string.Equals(Kind, ModerationKind, StringComparison.Ordinal);

    /// <summary>
    /// 「这是哦鲸鲸在回复某条弹幕」的判定，逐条对照站点 <c>isBotReply()</c>：
    /// <c>kind === 'ai'</c> 且 <c>uid === 0</c> 且昵称是哦鲸鲸（简繁两体）且颜色 <c>ai-blue</c>
    /// 且 <c>replyTo</c> 是字符串。比只认 <see cref="IsAi"/> 严一格 —— 只认 kind 会把
    /// 「管理员伪造一个 kind:ai」也当成机器人，认全五个字段不会。
    /// </summary>
    internal bool IsAiReply =>
        IsAi && Uid == 0 && ReplyTo.Length > 0 &&
        string.Equals(Color, AiColor, StringComparison.Ordinal) &&
        (Nickname == "哦鲸鲸" || Nickname == "哦鯨鯨");

    /// <summary>
    /// 宽容解析：只认字符串 / 数字两种形态，正文缺失就整条丢掉（记日志由调用方做）。
    /// 身份与类型字段只做「认得出来就留」，认不出来就是默认值，绝不因此丢消息。
    /// </summary>
    internal static bool TryParse(string json, out DanmakuMessage? message)
    {
        message = null;
        if (json.Length is 0 or > 8192)
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            JsonElement root = document.RootElement;

            string text = ReadString(root, "text").Trim();
            if (text.Length == 0)
                return false;
            if (text.Length > MaxTextLength)
                text = text[..MaxTextLength];

            string nickname = ReadString(root, "nickname").Trim();
            if (nickname.Length > MaxNicknameLength)
                nickname = nickname[..MaxNicknameLength];

            string id = ReadId(root);
            if (id.Length == 0)
                id = Guid.NewGuid().ToString("N");

            string kind = ReadString(root, "kind");
            bool member = ReadFlag(root, "member");
            bool admin = ReadFlag(root, "admin");
            // 站点的 staff 是**字符串角色**（owner / admin / moderator），不是布尔。
            // 以前先按布尔读，读成功就把角色吞成占位串 "staff"，颜色只能靠兜底。
            string staff = ReadString(root, "staff");
            if (staff.Length == 0 && ReadFlag(root, "staff"))
                staff = "staff";
            bool sponsor = ReadFlag(root, "sponsor");
            bool anonymous = ReadFlag(root, "anonymous");

            // 身份标签：站点只认 member、非匿名、非公告这三条同时成立时的 rankTag / rankTags
            // （assets/danmaku-renderer.js:96-97 的 gate ＋ api/_danmaku-history.js:39-45 的校验）。
            // 两个字段同时出现算无效（站点的 hasMixedRankTags），整对当没给 → 退回自动档。
            // 这里只"认得出来就留"：值不合法就是"站点没给"，绝不因此丢消息。
            string rankTag = string.Empty;
            IReadOnlyList<string>? rankTags = null;
            bool hasRankTag = root.TryGetProperty("rankTag", out JsonElement rankTagValue);
            bool hasRankTags = root.TryGetProperty("rankTags", out JsonElement rankTagsValue);
            if (member && !anonymous && kind.Length == 0 && !(hasRankTag && hasRankTags))
            {
                if (hasRankTags)
                    rankTags = ReadRankTagList(rankTagsValue);
                else if (hasRankTag && rankTagValue.ValueKind == JsonValueKind.String)
                {
                    string value = rankTagValue.GetString() ?? string.Empty;
                    if (IsKnownRankTag(value) || string.Equals(value, RankTagNone, StringComparison.Ordinal))
                        rankTag = value;
                }
            }

            // AI 回复和系统公告不是"游客"：把游客显示关掉时，它们不该跟着消失。
            bool guest = !member && !admin && staff.Length == 0 && !sponsor && kind.Length == 0;

            message = new DanmakuMessage(id, text, nickname, ReadString(root, "color"), IsGuest: guest)
            {
                Kind = kind,
                ReplyTo = ReadString(root, "replyTo"),
                Uid = ReadInt(root, "uid", -1),
                Admin = admin,
                Staff = staff,
                Member = member,
                Sponsor = sponsor,
                Anonymous = anonymous,
                RankTag = rankTag,
                RankTags = rankTags,
                Likes = ReadInt(root, "likes", 0),
                Mentions = ReadMentions(root),
                CreatedAt = ReadString(root, "createdAt"),
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
            return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out int number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => fallback,
        };
    }

    /// <summary>@ 关系：站点发 <c>[{uid,name}]</c>，发送请求收 <c>[uid]</c>，两种都认。</summary>
    private static IReadOnlyList<int> ReadMentions(JsonElement root)
    {
        if (!root.TryGetProperty("mentions", out JsonElement value) || value.ValueKind != JsonValueKind.Array)
            return [];

        var uids = new List<int>();
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt32(out int plain))
                uids.Add(plain);
            else if (entry.ValueKind == JsonValueKind.Object &&
                     entry.TryGetProperty("uid", out JsonElement nested) &&
                     nested.ValueKind == JsonValueKind.Number && nested.TryGetInt32(out int uid))
                uids.Add(uid);

            if (uids.Count >= MaxMentions)
                break;
        }
        return uids;
    }

    /// <summary>
    /// <c>rankTags</c>：必须是数组、不重复、每一项都在 <see cref="RankTagKeys"/> 里、最多六项
    /// （站点 <c>hasValidRankTags</c>，<c>api/_danmaku-history.js:39-42</c>）。
    /// 空数组是合法的「一个都不挂」；不合法就返回 <c>null</c>，等同于站点没给这个字段。
    /// </summary>
    private static IReadOnlyList<string>? ReadRankTagList(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
            return null;

        var keys = new List<string>(RankTagKeys.Length);
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
                return null;
            string key = entry.GetString() ?? string.Empty;
            if (!IsKnownRankTag(key) || keys.Contains(key, StringComparer.Ordinal))
                return null;
            keys.Add(key);
            if (keys.Count > RankTagKeys.Length)
                return null;
        }
        return keys;
    }

    private static bool IsKnownRankTag(string value)
    {
        foreach (string key in RankTagKeys)
        {
            if (string.Equals(key, value, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool ReadFlag(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => value.GetString() is { Length: > 0 } text
                                    && !string.Equals(text, "false", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static string ReadId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out JsonElement value))
            return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }

    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "{0}（{1}）", Text,
            IsAiReply ? "AI 回复" : IsGuest ? "游客" : "成员");
}

/// <summary>
/// 一帧 <c>event: like</c>：哪条弹幕、当前赞数。站点只广播"变大了的那个值"，
/// 调用方自己决定要不要接受（站点前端的规则是：比本地大才接受）。
/// </summary>
internal sealed record DanmakuLikeCount(string MessageId, int Count);

/// <summary>一条「哦鲸鲸正在想」的状态：pending=开始、done=结束，phase 是六个公开相位之一。</summary>
internal sealed record DanmakuThinkingState(string MessageId, bool Pending, string Phase);

/// <summary>
/// 站点下发的禁言状态，就是 <c>event: mute</c> 那一帧的负载。
///
/// <para><b>真实形状</b>（<c>api/_danmaku.js:1523-1530、1335-1342、1576</c>）：
/// <c>{ "muted": true|false, "expiresAt": "ISO 时间"|null, "source": "community"(可选) }</c>。
/// 没有 <c>reason</c>、没有对象 id —— 被禁的是谁？这一帧本来就是「发给被禁的那个人」的，
/// 所以只有状态。永久封禁是 <c>expiresAt:null</c>，社区投票禁言额外带 <c>source:"community"</c>。</para>
/// </summary>
internal sealed record DanmakuMuteState(bool Muted, DateTimeOffset? ExpiresAt, bool Community)
{
    /// <summary>「没被禁言」：初始值，也是解禁帧归一化之后的样子。</summary>
    internal static readonly DanmakuMuteState Clean = new(false, null, false);

    /// <summary>没有到期时间 = 站点说的永久封禁（<c>expiresAt:null</c>）。</summary>
    internal bool Permanent => Muted && ExpiresAt is null;

    /// <summary>日志用的一句话。不含令牌、账号、设备标识（站点这一帧里也没有这些）。</summary>
    internal string Describe() => !Muted
        ? "可以发送"
        : Permanent
            ? Community ? "社区禁言（无到期时间）" : "禁言（无到期时间）"
            : string.Format(CultureInfo.InvariantCulture, "{0}至 {1:yyyy-MM-dd HH:mm}",
                Community ? "社区禁言 " : "禁言 ", ExpiresAt!.Value.ToLocalTime());

    /// <summary>
    /// 宽容解析，判据照抄站点 <c>setMute()</c>（<c>assets/danmaku.js:3335-3341</c>）：
    /// <c>muted</c> 必须是布尔；<c>muted:true</c> 且带到期时间时必须能解析，过期帧算解禁。
    /// </summary>
    internal static bool TryParse(string json, out DanmakuMuteState state)
    {
        state = Clean;
        if (json.Length is 0 or > 512)
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("muted", out JsonElement mutedValue) ||
                mutedValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            bool muted = mutedValue.GetBoolean();
            string expiresAt = root.TryGetProperty("expiresAt", out JsonElement expiryValue) &&
                               expiryValue.ValueKind == JsonValueKind.String
                ? expiryValue.GetString() ?? string.Empty
                : string.Empty;

            DateTimeOffset? until = null;
            if (expiresAt.Length > 0)
            {
                if (!TryParseTimestamp(expiresAt, out DateTimeOffset deadline))
                    return false;
                until = deadline;
            }

            // 断线重放 / 计时器晚到的一帧：时间已经过去，就当解禁。
            if (muted && until is { } expired && expired <= DateTimeOffset.Now)
            {
                state = Clean;
                return true;
            }

            bool community = muted && until is not null &&
                             root.TryGetProperty("source", out JsonElement source) &&
                             source.ValueKind == JsonValueKind.String &&
                             string.Equals(source.GetString(), "community", StringComparison.Ordinal);

            state = new DanmakuMuteState(muted, muted ? until : null, community);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>站点的时间戳都是 <c>toISOString()</c> 出来的；顺带认不带偏移的写法。</summary>
    internal static bool TryParseTimestamp(string value, out DateTimeOffset parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out parsed);
    }
}

/// <summary>
/// 禁言状态的全局中枢：<see cref="DanmakuStream"/> 收到 <c>event: mute</c> 就往这里投一份，
/// <see cref="DanmakuOverlay"/> 订阅它来算输入框能不能用。
///
/// <para><b>为什么是 static</b>：本插件里 Stream 由 <c>DanmakuPlugin</c> 创建、浮层由它另外创建，
/// 两者之间没有互相引用（那个装配文件不在本次改动范围）。中枢只做「最后一次状态 + 订阅者」，
/// 不持有网络、不持有 UI，也不缓存任何身份信息。订阅方断开时必须把返回的句柄 Dispose 掉，
/// 否则插件重载后旧浮层会被幽灵调用。</para>
/// </summary>
internal static class DanmakuMuteHub
{
    private static readonly object Sync = new();
    private static readonly List<Action<DanmakuMuteState>> Sinks = [];
    private static DanmakuMuteState _current = DanmakuMuteState.Clean;

    /// <summary>当前已知状态（没收到过任何帧就是「没被禁言」）。</summary>
    internal static DanmakuMuteState Current
    {
        get
        {
            lock (Sync)
                return _current;
        }
    }

    /// <summary>
    /// 订阅，并<b>立刻</b>拿到当前状态一次（晚挂上的浮层也能马上禁用输入框）。
    /// 返回的句柄 Dispose 时退订。
    /// </summary>
    internal static IDisposable Observe(Action<DanmakuMuteState> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        DanmakuMuteState snapshot;
        lock (Sync)
        {
            Sinks.Add(sink);
            snapshot = _current;
        }

        try
        {
            sink(snapshot);
        }
        catch (Exception)
        {
            // 订阅方自己炸不该挡住别人（也不能让读流线程看见异常）。
        }

        return new Subscription(sink);
    }

    /// <summary>投递一帧状态。读流线程调用，订阅方负责切线程。</summary>
    internal static void Publish(DanmakuMuteState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        Action<DanmakuMuteState>[] sinks;
        lock (Sync)
        {
            _current = state;
            sinks = [.. Sinks];
        }

        foreach (Action<DanmakuMuteState> sink in sinks)
        {
            try
            {
                sink(state);
            }
            catch (Exception)
            {
                // 同上：一个订阅者坏掉不影响其它订阅者。
            }
        }
    }

    private sealed class Subscription(Action<DanmakuMuteState> sink) : IDisposable
    {
        private Action<DanmakuMuteState>? _sink = sink;

        public void Dispose()
        {
            Action<DanmakuMuteState>? target = Interlocked.Exchange(ref _sink, null);
            if (target is null)
                return;
            lock (Sync)
                Sinks.Remove(target);
        }
    }
}
