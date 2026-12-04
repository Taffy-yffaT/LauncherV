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
            // availability 是实时区总开关，其余命名事件（like / mute / remove / community-vote /
            // ai-thinking / word-review）一期不处理：插件只负责"显示别人发的弹幕"。
            if (eventName == "availability" && payload != _availability)
            {
                _availability = payload;
                _log.Info($"实时区状态：{payload}");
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
/// 一条公开弹幕。只保留画得出来的字段：站点协议里的 mentions / links / avatar / rankTags
/// 一期不渲染，多解析一分就多一分"站点改字段"的风险。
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

    /// <summary>
    /// 宽容解析：只认字符串 / 数字两种形态，任何一项不对就整条丢掉（记日志由调用方做）。
    /// </summary>
    internal static bool TryParse(string json, out DanmakuMessage? message)
    {
        message = null;
        if (json.Length is 0 or > 8192)
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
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

            bool member = ReadFlag(root, "member");
            bool admin = ReadFlag(root, "admin");
            bool staff = ReadFlag(root, "staff") || ReadString(root, "staff").Length > 0;
            bool sponsor = ReadFlag(root, "sponsor");

            message = new DanmakuMessage(id, text, nickname, ReadString(root, "color"),
                IsGuest: !member && !admin && !staff && !sponsor);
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
        string.Format(CultureInfo.InvariantCulture, "{0}（{1}）", Text, IsGuest ? "游客" : "成员");
}

