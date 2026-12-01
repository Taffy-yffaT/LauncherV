using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Microsoft.VisualBasic;

namespace LauncherVI;

internal sealed class LauncherText
{
    private readonly Dictionary<string, Dictionary<string, string>> _strings =
        LauncherData.ReadResource<Dictionary<string, Dictionary<string, string>>>("LauncherVI.Strings");

    internal string Language { get; }

    internal LauncherText(CultureInfo culture)
    {
        Language = culture.Name.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
                   culture.Name is "zh-TW" or "zh-HK" or "zh-MO" ? "zh-Hant" : culture.TwoLetterISOLanguageName switch
        {
            "en" => "en",
            "ja" => "ja",
            _ => "zh-CN"
        };
    }

    internal string Get(string key) => TranslateChinese(_strings.GetValueOrDefault(Language)?.GetValueOrDefault(key) ??
                                                        _strings["zh-CN"].GetValueOrDefault(key) ?? key);

    internal string Greeting(LauncherGreeting entry) =>
        entry.Translations?.GetValueOrDefault(Language) is { Length: > 0 } value ? value : TranslateChinese(entry.Text);

    private string TranslateChinese(string value) => Language == "zh-Hant"
        ? Strings.StrConv(value, VbStrConv.TraditionalChinese, 0x0404) ?? value
        : value;
}

internal sealed record LauncherRepository(string Id, string Name, bool Enabled);

internal sealed record LauncherGreeting(string Id, string Text, Dictionary<string, string>? Translations,
                                        int[] Days, string Start, string End, bool Enabled)
{
    internal bool Matches(DateTime localTime)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(Text) || Days is null)
            return false;

        var day = (int)localTime.DayOfWeek;
        if (Start == "" && End == "")
            return Days.Length == 0 || Days.Contains(day);

        if (!TimeOnly.TryParseExact(Start, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(End, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || start == end)
            return false;

        var time = TimeOnly.FromDateTime(localTime);
        if (start < end)
            return time >= start && time < end && (Days.Length == 0 || Days.Contains(day));

        // After midnight, match against the day the greeting interval began.
        if (time < end)
            day = (day + 6) % 7;
        else if (time < start)
            return false;
        return Days.Length == 0 || Days.Contains(day);
    }
}

internal sealed record LauncherBackground(string Color, string ImageUrl);

internal sealed record LauncherConfiguration(int Version, LauncherRepository[] Repositories, LauncherGreeting[] Greetings,
                                             LauncherBackground Background)
{
    internal static LauncherConfiguration BuiltIn() => LauncherData.ReadResource<LauncherConfiguration>("LauncherVI.DefaultConfig");

    internal static async Task<LauncherConfiguration?> FetchAsync(CancellationToken cancellation)
    {
        var origin = LauncherData.ServiceOrigin("LAUNCHER_CONFIG_ORIGIN", "https://launcher.vi.ramirinko.top");
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attempt.CancelAfter(TimeSpan.FromSeconds(6));
        var data = await LauncherData.GetPublicAsync(new Uri(origin, "/api/launcher/config"), 384 * 1024, attempt.Token);
        var config = JsonSerializer.Deserialize<LauncherConfiguration>(data, LauncherData.Json);
        return config is { Version: 1, Repositories.Length: <= 200, Greetings.Length: <= 200, Background: not null } ? config : null;
    }
}

internal static class LauncherData
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };
    internal static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    });

    internal static T ReadResource<T>(string name)
    {
        using var raw = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException(name);
        // Embedded payloads are gzip-compressed; decompress when the gzip magic is present
        // so both compressed and legacy plain-text resources deserialize identically.
        System.IO.Stream stream = raw;
        System.IO.Compression.GZipStream? decompressed = null;
        if (raw.CanSeek)
        {
            long origin = raw.Position;
            Span<byte> magic = stackalloc byte[2];
            int read = raw.Read(magic);
            raw.Position = origin;
            if (read == 2 && magic[0] == 0x1F && magic[1] == 0x8B)
            {
                decompressed = new System.IO.Compression.GZipStream(raw, System.IO.Compression.CompressionMode.Decompress);
                stream = decompressed;
            }
        }

        try
        {
            return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidOperationException(name);
        }
        finally
        {
            decompressed?.Dispose();
        }
    }

    // Developer overrides are limited to an explicitly ported IPv4 loopback origin.
    internal static Uri ServiceOrigin(string variable, string production)
    {
        var local = Environment.GetEnvironmentVariable(variable);
        return Uri.TryCreate(local, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp &&
               uri.Host == "127.0.0.1" && !uri.IsDefaultPort && uri.Port > 0 &&
               uri.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment | UriComponents.UserInfo, UriFormat.UriEscaped) == "/" &&
               (local == uri.GetLeftPart(UriPartial.Authority) || local == uri.GetLeftPart(UriPartial.Authority) + "/")
            ? uri : new Uri(production);
    }

    internal static async Task<byte[]> GetAsync(Uri uri, int maxBytes, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        return await RequestAsync(request, maxBytes, cancellation).ConfigureAwait(false);
    }

    internal static async Task<byte[]> GetPublicAsync(Uri uri, int maxBytes, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        return await RequestPublicAsync(request, maxBytes, cancellation).ConfigureAwait(false);
    }

    // Explicit opt-in for the anonymous website content/configuration/heartbeat call sites only.
    // Account and OAuth code continue using the original direct, cookie-free client.
    internal static Task<byte[]> RequestPublicAsync(HttpRequestMessage request, int maxBytes, CancellationToken cancellation)
    {
        if (!LauncherConnectionHttp.IsPublicWebsiteRequest(request))
            throw new InvalidOperationException("This request is not eligible for the public website proxy.");

        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        return RequestPublicOwnedAsync(client, request, maxBytes, cancellation);
    }

    private static async Task<byte[]> RequestPublicOwnedAsync(HttpClient client, HttpRequestMessage request, int maxBytes,
        CancellationToken cancellation)
    {
        using (client)
            return await RequestWithClientAsync(client, request, maxBytes, cancellation).ConfigureAwait(false);
    }

    internal static Task<byte[]> RequestAsync(HttpRequestMessage request, int maxBytes, CancellationToken cancellation) =>
        RequestWithClientAsync(Http, request, maxBytes, cancellation);

    private static async Task<byte[]> RequestWithClientAsync(HttpClient client, HttpRequestMessage request, int maxBytes,
        CancellationToken cancellation)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Launcher service request failed.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("Launcher response exceeded the size limit.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) > 0)
        {
            if (bytes.Length + count > maxBytes)
                throw new InvalidDataException("Launcher response exceeded the size limit.");
            bytes.Write(buffer, 0, count);
        }
        return bytes.ToArray();
    }
}
