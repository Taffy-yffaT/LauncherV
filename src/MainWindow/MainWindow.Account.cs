using LauncherVI.Engine;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Uri? _authorizationPage;
    private Uri? _openingAuthorizationPage;
    private bool _personalCenterOpening;
    private const int AccountAvatarSourcePixels = 128;
    private byte[]? _accountAvatarPng;
    private ImageSource? _greetingAvatarSource;
    private (int Greeting, int Details) _accountAvatarSampleSize;
    private bool _accountAvatarResampling;

    private static readonly string[] RankIds = ["owner", "admin", "moderator", "sponsor", "star-scout", "vice-city"];

    private async void AccountActionRequested(object? sender, EventArgs args)
    {
        if (_closed)
            return;
        if (_signIn is not null)
        {
            _signIn.Cancel();
            return;
        }
        if (_account is not null)
        {
            _account = null;
            _accountAvatar = null;
            _greetingAvatarSource = null;
            _accountAvatarPng = null;
            _accountAvatarSampleSize = default;
            _accountStatus = null;
            ApplyAppearance();
            UpdateAccountDisplay();
            if (!_closed)
                ShowLauncherNotice(_text.Get("accountSignOut"), _text.Get("guest"));
            return;
        }

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token, timeout.Token);
        var signInToken = cancellation.Token;
        var dispatcher = DispatcherQueue;
        _signIn = attempt;
        _accountStatus = "accountConnecting";
        UpdateAccountDisplay();
        try
        {
            var account = await LauncherAccountClient.SignInAsync(_text.Language, _text.Get("accountReturn"),
                _text.Get("accountReturnOpen"), signInToken, uri =>
            {
                // The network continuation can run off-thread; the page and WinRT launcher cannot.
                if (!dispatcher.TryEnqueue(() =>
                {
                    if (_closed || signInToken.IsCancellationRequested || !ReferenceEquals(_signIn, attempt))
                        return;
                    _authorizationPage = uri;
                    _accountStatus = "accountWaiting";
                    UpdateAccountDisplay();
                    PreferencesPane.SetAuthorizationPageReady(true);
                    _ = OpenPendingAuthorizationPageAsync(uri);
                }))
                    throw new InvalidOperationException("The launcher dispatcher is shutting down.");
            });
            signInToken.ThrowIfCancellationRequested();

            await ApplyAccountAsync(account, signInToken).ConfigureAwait(true);
            var nickname = string.IsNullOrWhiteSpace(account.Nickname) ? _text.Get("accountNoNickname") : account.Nickname;
            if (!_closed)
                ShowLauncherNotice(_text.Get("account"), $"{_text.Get("accountNickname")}: {nickname}");
        }
        catch (LauncherAuthorizationDeniedException)
        {
            _accountStatus = "accountDenied";
            if (!_closed)
                ShowLauncherNotice(_text.Get("account"), _text.Get("accountDenied"));
        }
        catch (OperationCanceledException)
        {
            _ = LauncherAccountClient.RevokeAsync();
            _accountStatus = timeout.IsCancellationRequested && !attempt.IsCancellationRequested ? "accountTimedOut" : null;
            if (timeout.IsCancellationRequested && !attempt.IsCancellationRequested)
                if (!_closed)
                    ShowLauncherNotice(_text.Get("account"), _text.Get("accountTimedOut"));
        }
        catch (Exception error) when (error is LauncherAuthorizationFailedException or LauncherAuthorizationUnavailableException
            or HttpRequestException or IOException or SocketException or JsonException or InvalidDataException
            or Win32Exception or InvalidOperationException or TimeoutException)
        {
            _accountStatus = error is TimeoutException ? "accountTimedOut" : "accountUnavailable";
            if (!_closed)
                ShowLauncherNotice(_text.Get("account"), _text.Get(_accountStatus));
        }
        finally
        {
            _signIn = null;
            _authorizationPage = null;
            if (!_closed)
            {
                PreferencesPane.SetAuthorizationPageReady(false);
                UpdateAccountDisplay();
            }
        }
    }

    private async void AuthorizationPageRequested(object? sender, EventArgs args)
    {
        if (_authorizationPage is { } uri)
            await OpenPendingAuthorizationPageAsync(uri);
    }

    private async Task OpenPendingAuthorizationPageAsync(Uri uri)
    {
        if (_closed || _signIn is not { IsCancellationRequested: false } || ReferenceEquals(_openingAuthorizationPage, uri))
            return;

        _openingAuthorizationPage = uri;
        bool opened;
        try
        {
            opened = await LauncherAccountClient.OpenAuthorizationPageAsync(uri);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or COMException or OperationCanceledException)
        {
            opened = false;
        }
        finally
        {
            if (ReferenceEquals(_openingAuthorizationPage, uri))
                _openingAuthorizationPage = null;
        }

        if (_closed || !ReferenceEquals(_authorizationPage, uri) || _signIn is not { IsCancellationRequested: false })
            return;
        string status = opened ? "accountWaiting" : "accountOpenFailed";
        if (_accountStatus != status)
        {
            _accountStatus = status;
            UpdateAccountDisplay();
        }
    }

    private async Task OpenPersonalCenterAsync()
    {
        if (_closed || _account is not { } account || _personalCenterOpening)
            return;

        _personalCenterOpening = true;
        try
        {
            Uri uri = await LauncherAccountClient.GetPersonalCenterUriAsync(_text.Language, _lifetime.Token);
            if (!_closed && _account?.Uid == account.Uid && !await LauncherAccountClient.OpenAuthorizationPageAsync(uri) && !_closed)
                ShowLauncherNotice(_text.Get("accountMenuPersonalCenter"), _text.Get("accountOpenFailed"));
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or COMException or OperationCanceledException)
        {
            if (!_closed)
                ShowLauncherNotice(_text.Get("accountMenuPersonalCenter"), _text.Get("accountOpenFailed"));
        }
        finally
        {
            _personalCenterOpening = false;
        }
    }


    private void UpdateAccountDisplay()
    {
        string? nickname = _account is null ? null : string.IsNullOrWhiteSpace(_account.Nickname)
            ? _text.Get("accountNoNickname") : _account.Nickname;

        var nextName = nickname ?? string.Empty;
        GreetingIdentity.Visibility = nickname is null ? Visibility.Collapsed : Visibility.Visible;
        bool badgesChanged = RefreshNicknameRankBadges();
        UpdateGreetingProfile(nickname, _account?.Uid);
        bool changed = NicknameText.Text != nextName || badgesChanged;
        NicknameText.Text = nextName;
        if (nickname is not null && changed && NicknameText.IsLoaded && !_reduceMotion)
            AnimateEntrance(GreetingIdentity, TimeSpan.Zero);

        PreferencesPane.SetAccountDanmakuStyle(_account?.DanmakuStyle);
        PreferencesPane.SetAccountDetails(nickname, _account?.Username, _account?.Uid.ToString(CultureInfo.InvariantCulture),
            _accountAvatar, _signIn is not null, LauncherAccountClient.CanEditPreferences, _accountStatus);
        RequestAccountAvatarResample();

        // 账号这一份状态也要到插件那里：登录完成、退出登录、换账号都在这里汇合，
        // 插件订阅 IPluginAccount.Changed 就能回落到匿名或切到带身份发送。
        _pluginHost?.NotifyAccountChanged();
    }

    private static byte[]? ReadAccountAvatar(string? data)
    {
        const string prefix = "data:image/png;base64,";
        const int maxBytes = 72 * 1024;
        if (data is null || data.Length > prefix.Length + ((maxBytes + 2) / 3 * 4) ||
            !data.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        byte[] png = new byte[maxBytes];
        if (!Convert.TryFromBase64Chars(data.AsSpan(prefix.Length), png, out int count) || count < 24 ||
            BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504E470D0A1A0A ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != AccountAvatarSourcePixels ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != AccountAvatarSourcePixels)
            return null;
        return png[..count];
    }

    private (int Greeting, int Details) GetAccountAvatarSampleSize()
    {
        // The Viewbox applies UiScale after layout. Convert those DIPs to the monitor's physical pixels.
        double pixelsPerDip = (_appearance.UiScale ?? 100) / 100d * (Root.XamlRoot?.RasterizationScale ?? 1);
        int SampleSize(double diameter) => Math.Clamp((int)Math.Round(diameter * pixelsPerDip,
            MidpointRounding.AwayFromZero), 1, AccountAvatarSourcePixels);
        return (SampleSize(GreetingAvatar.Width),
            PreferencesPane.FindName("AccountAvatar") is FrameworkElement { Width: > 0 } details
                ? SampleSize(details.Width) : AccountAvatarSourcePixels);
    }

    private void RequestAccountAvatarResample()
    {
        if (_closed || _accountAvatarResampling || _accountAvatarPng is not { } png)
            return;
        var size = GetAccountAvatarSampleSize();
        if (size != _accountAvatarSampleSize)
            _ = ResampleAccountAvatarAsync(png, size);
    }

    private async Task ResampleAccountAvatarAsync(byte[] png, (int Greeting, int Details) size)
    {
        _accountAvatarResampling = true;
        try
        {
            var pictures = await DecodeAccountAvatarAsync(png, size);
            if (_closed || !ReferenceEquals(_accountAvatarPng, png) || GetAccountAvatarSampleSize() != size)
                return;

            _accountAvatarSampleSize = size;
            if (pictures.Details is not null)
            {
                (_greetingAvatarSource, _accountAvatar) = pictures;
                UpdateAccountDisplay();
            }
        }
        finally
        {
            _accountAvatarResampling = false;
            // Coalesce layout changes and never apply a result to a different account or DPI.
            RequestAccountAvatarResample();
        }
    }

    private static async Task<(ImageSource? Greeting, ImageSource? Details)> DecodeAccountAvatarAsync(
        byte[] png, (int Greeting, int Details) size)
    {
        try
        {
            using var memory = new MemoryStream(png, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream);
            var greeting = await SampleAccountAvatarAsync(decoder, size.Greeting);
            var details = size.Details == size.Greeting ? greeting : await SampleAccountAvatarAsync(decoder, size.Details);
            return (greeting, details);
        }
        catch (Exception error) when (error is COMException or ArgumentException or IOException)
        {
            var original = await DecodeImageAsync(png, AccountAvatarSourcePixels);
            return (original, original);
        }
    }

    private static async Task<ImageSource> SampleAccountAvatarAsync(BitmapDecoder decoder, int pixels)
    {
        // Area averaging retains thin outlines when shrinking; premultiplied BGRA preserves alpha in XAML.
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)pixels,
            ScaledHeight = (uint)pixels,
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var source = new WriteableBitmap(pixels, pixels);
        bitmap.CopyToBuffer(source.PixelBuffer);
        source.Invalidate();
        return source;
    }

    /// <summary>把账号应用到界面：登录成功与启动恢复共用这一段。</summary>
    private async Task ApplyAccountAsync(LauncherAccount account, CancellationToken cancellation)
    {
        var png = ReadAccountAvatar(account.Avatar);
        var sampleSize = GetAccountAvatarSampleSize();
        (ImageSource? Greeting, ImageSource? Details) pictures = png is null
            ? default : await DecodeAccountAvatarAsync(png, sampleSize);
        cancellation.ThrowIfCancellationRequested();
        _accountAvatarPng = pictures.Details is null ? null : png;
        _accountAvatarSampleSize = sampleSize;
        (_greetingAvatarSource, _accountAvatar) = pictures;
        _account = account;
        _accountStatus = LauncherAccountClient.CanEditPreferences ? null : "accountPreferencesReadOnly";
        ApplyAppearance();
        UpdateAccountDisplay();
    }

    /// <summary>启动时续用上次的登录（本地会话解不开或没存过就当游客）。</summary>
    private async Task RestoreAccountAsync()
    {
        if (_closed || _account is not null)
            return;
        if (LauncherAccountClient.RestoreStoredSession() is not { } account)
            return;
        try
        {
            await ApplyAccountAsync(account, _lifetime.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException
                                          or ArgumentException or System.ComponentModel.Win32Exception)
        {
            LauncherLog.Write("account", $"续用登录状态失败：{error.Message}");
        }
    }
}
