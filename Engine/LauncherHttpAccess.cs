using System.Net.Http;

namespace LauncherVI.Engine;

/// <summary>
/// Shared HTTP client for every engine (cloud archive, GitHub, release downloads).
/// The 连接 page owns the proxy configuration, so engines must not build their own
/// handlers — they reuse <see cref="LauncherConnectionHttp"/> and the Download scope,
/// which keeps the "no ambient credentials to a mirror" rule in one place.
/// </summary>
internal static class LauncherHttpAccess
{
    private static readonly HttpClient ClientInstance = Build();

    internal static HttpClient Client => ClientInstance;

    private static HttpClient Build()
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download);
        handler.AllowAutoRedirect = true;
        handler.MaxAutomaticRedirections = 6;
        handler.AutomaticDecompression = System.Net.DecompressionMethods.GZip
            | System.Net.DecompressionMethods.Deflate
            | System.Net.DecompressionMethods.Brotli;
        handler.ConnectTimeout = TimeSpan.FromSeconds(15);
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherNet.UserAgent);
        return client;
    }
}
