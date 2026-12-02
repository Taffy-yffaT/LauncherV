using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void InitializeLabels()
    {
        LaunchLabel.Text = _text.Get("launch");
        RepositoryPicker.ApplyLocalization(_text);
        RepositoryPickerPanel.ApplyLocalization(_text);
        ConsolePane.ApplyLocalization(_text);
        ParamsFlyout.ApplyLocalization(_text);
        ApplyDashboardShortcutLocalization();
        string settings = _text.Get("settings");
        AutomationProperties.SetName(SettingsButton, settings);
        ToolTipService.SetToolTip(SettingsButton, settings);
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
        string paramsLabel = _text.Get("paramsFlyoutHeading");
        AutomationProperties.SetName(ParamsButton, paramsLabel);
        ToolTipService.SetToolTip(ParamsButton, paramsLabel);
        string consoleLabel = _text.Get("consoleHeading");
        AutomationProperties.SetName(ConsoleButton, consoleLabel);
        ToolTipService.SetToolTip(ConsoleButton, consoleLabel);
    }

    private void ApplyConfiguration(LauncherConfiguration config)
    {
        _configuration = config;
        RefreshRepositoryList();
        ApplyStageAppearance();
        UpdateGreeting();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }

    private async Task RefreshConfigurationAsync(CancellationToken cancellation)
    {
        try
        {
            var config = await LauncherConfiguration.FetchAsync(cancellation);
            if (config is null || _closed)
                return;

            // Avoid rebuilding the list while the user is picking an item.
            if (RepositoryPicker.IsOpen)
            {
                void OnClosed(object? sender, EventArgs args)
                {
                    RepositoryPicker.SelectionChanged -= OnClosed;
                    if (!_closed)
                        ApplyConfiguration(config);
                }
                RepositoryPicker.SelectionChanged += OnClosed;
            }
            else
                ApplyConfiguration(config);

            if (Uri.TryCreate(config.Background.ImageUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo))
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                attempt.CancelAfter(TimeSpan.FromSeconds(8));
                var data = await LauncherData.GetAsync(uri, 8 * 1024 * 1024, attempt.Token);
                if (_closed)
                    return;
                var image = await DecodeImageAsync(data, 1440);
                if (!_closed && image is not null)
                {
                    BackdropImage.Source = image;
                    ApplyStageAppearance();
                    if (!_reduceMotion && BackdropLayer.Visibility == Visibility.Visible)
                        AnimateEntrance(BackdropLayer, TimeSpan.Zero);
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // The built-in configuration keeps the window useful while the console is offline.
        }
    }

    private void UpdateGreeting()
    {
        var now = DateTime.Now;
        var entry = _configuration.Greetings.FirstOrDefault(item => item is not null && item.Matches(now));
        var greeting = NormalizeGreeting(entry is null ? _text.Get("unknownGreeting") : _text.Greeting(entry));
        if (GreetingText.Text != greeting)
        {
            bool animate = !_reduceMotion && GreetingText.IsLoaded && GreetingText.Text.Length != 0;
            GreetingText.Text = greeting;
            if (animate)
                AnimateEntrance(GreetingText, TimeSpan.Zero);
        }
    }

    private string NormalizeGreeting(string value)
    {
        const int compactLimit = 6;
        var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return _text.Get("unknownGreeting");

        var line = new StringInfo(string.Join(' ', words));
        // Legacy console entries can still be long. Preserve complete graphemes
        // in CJK and substitute a short phrase rather than chopping English words.
        if (_text.Language == "en")
            return words.Length <= compactLimit && line.LengthInTextElements <= 30 ? line.String : _text.Get("unknownGreeting");

        return line.LengthInTextElements <= compactLimit ? line.String
            : line.SubstringByTextElements(0, compactLimit).TrimEnd();
    }

    private void UpdateLaunchHint()
    {
        if (LaunchHint is null || _launchLoadingScreenOpen || _inlineLaunchLoading)
            return;
        SetLaunchHint(SelectedRepository is null ? _text.Get("chooseRepository") : null);
    }

    private void SetLaunchHint(string? hint)
    {
        LaunchHint.Text = hint ?? string.Empty;
        LaunchHint.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static async Task<ImageSource?> DecodeImageAsync(byte[] data, int width)
    {
        try
        {
            using var memory = new MemoryStream(data, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var image = new BitmapImage { DecodePixelWidth = width };
            await image.SetSourceAsync(stream);
            return image;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException or IOException)
        {
            return null;
        }
    }
}
