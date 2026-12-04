using LauncherVI.Plugins;
using Microsoft.UI.Xaml;

namespace LauncherV.Danmaku;

/// <summary>
/// 原生弹幕：把站点 <c>/api/danmaku/events</c> 的 SSE 流画成盖在启动器上的浮层。
///
/// 一期只做「显示」——不发送、不带登录态、不解析 @提及 / 引用 / AI 气泡。走的是
/// <see cref="IOverlaySurfaceProvider"/>（不占主页舞台，和画布插件可以同时开着），
/// 联网走宿主的 <see cref="IHttpAccess"/>（跟着设置里的代理走），最小化暂停用宿主的
/// <see cref="IHostWindowState"/>。
///
/// 整个插件对宿主只暴露两件事：一个 <see cref="ILauncherPlugin"/>（生命周期）和一个
/// 浮层。所有异常都在这里吃掉并记 <see cref="IPluginLog"/>，宿主看到的永远是"没弹幕"，
/// 不是"启动器崩了"。
/// </summary>
public sealed class DanmakuPlugin : ILauncherPlugin, IOverlaySurfaceProvider, IPluginSettingsObserver
{
    private IPluginHost? _host;
    private DanmakuSettings? _settings;
    private DanmakuCanvas? _canvas;
    private DanmakuStream? _stream;
    private IHostWindowState? _window;
    private IPluginLog? _log;
    private EventHandler<bool>? _minimizedHandler;

    public void Initialize(IPluginHost host) => _host = host;

    /// <summary>
    /// 宿主在 设置 → 插件 →「⋯」里改了一个值之后调这里：重读配置、重算轨道、清屏。
    /// 不重连流（地址可能没变，白断一次反而丢弹幕）；<c>streamUrl</c> 改了要到下次重连才生效，
    /// 这也是那句话「配置改了下次重连就读到新值」的实现。
    /// </summary>
    public void OnSettingsChanged()
    {
        try
        {
            _settings?.Reload();
            _canvas?.ApplySettings();
            _log?.Info($"设置已更新：{_settings?.Describe() ?? "（未挂载）"}");
        }
        catch (Exception error)
        {
            _log?.Error("应用新设置失败", error);
        }
    }

    public FrameworkElement? CreateOverlay(IOverlayContext context)
    {
        try
        {
            if (_host is null)
            {
                context.Log.Warn("宿主还没就绪，跳过浮层");
                return null;
            }

            var settings = new DanmakuSettings(context.Settings);
            settings.EnsureDefaultsWritten();
            _settings = settings;
            _log = context.Log;
            context.Log.Info($"弹幕插件启动：{settings.Describe()}");

            _canvas = new DanmakuCanvas(context, settings);

            // 流只依赖"当前 URL 是什么"，配置改了下次重连就读到新值。
            _stream = new DanmakuStream(context.Log, _host.Http,
                () => _settings?.StreamUrl ?? DanmakuSettings.DefaultStreamUrl);
            _stream.Received += OnMessage;

            // 最小化：停解析、停绘制，连接留着（对应网页那边的 document.hidden）。
            _window = context.Window;
            _minimizedHandler = (_, minimized) =>
            {
                _stream?.SetPaused(minimized);
                _canvas?.SetPaused(minimized);
            };
            _window.MinimizedChanged += _minimizedHandler;
            _stream.SetPaused(_window.IsMinimized);
            _canvas.SetPaused(_window.IsMinimized);

            _stream.Start();
            return _canvas.Root;
        }
        catch (Exception error)
        {
            // 浮层是"额外一层画面"，建不起来只是没有弹幕。
            context.Log.Error("弹幕浮层初始化失败", error);
            Shutdown();
            return null;
        }
    }

    private void OnMessage(DanmakuMessage message) => _canvas?.Submit(message);

    /// <summary>
    /// 幂等收尾：断流、停定时器、摘事件。宿主停用插件和卸载浮层都会各调一次，
    /// 所以这里不能假设自己只被调一次。
    /// </summary>
    public void Shutdown()
    {
        var stream = _stream;
        var canvas = _canvas;
        var window = _window;
        var handler = _minimizedHandler;

        _stream = null;
        _canvas = null;
        _window = null;
        _minimizedHandler = null;

        if (window is not null && handler is not null)
        {
            try
            {
                window.MinimizedChanged -= handler;
            }
            catch (Exception error)
            {
                // 宿主窗口已经关掉了：事件源没了，不订阅也就不存在泄漏。
                _ = error;
            }
        }

        try
        {
            stream?.Dispose();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }

        try
        {
            canvas?.Dispose();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }
    }
}
