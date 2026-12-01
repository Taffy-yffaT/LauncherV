using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// Cloud sources: the dashboard endpoint, the remote adapter manifest, refresh
/// policy and the proxy used for the git/cargo downloads a source build needs.
/// Remote manifests stay metadata only — nothing here downloads executables.
/// </summary>
public sealed partial class CloudSourcesPane : UserControl
{
    private Storyboard? _entranceStoryboard;

    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    private CancellationTokenSource? _cancellation;

    public CloudSourcesPane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _loc = text.Get;
        DashboardTitle.Text = _loc("cloudSourcesDashboardTitle");
        DashboardHint.Text = _loc("cloudSourcesDashboardHint");
        RefreshDashboardButton.Content = _loc("cloudSourcesRefreshNow");
        AdaptersTitle.Text = _loc("cloudSourcesAdaptersTitle");
        AdaptersHint.Text = _loc("cloudSourcesAdaptersHint");
        InstallAdaptersButton.Content = _loc("cloudSourcesInstallAdapters");
        ClearAdaptersButton.Content = _loc("cloudSourcesClearAdapters");
        RefreshTitle.Text = _loc("cloudSourcesPolicyTitle");
        RefreshHint.Text = _loc("cloudSourcesPolicyHint");
        AutoRefreshToggle.Header = _loc("cloudSourcesAutoRefresh");
        TtlLabel.Text = _loc("cloudSourcesTtlLabel");
        ProxyLabel.Text = _loc("cloudSourcesProxyLabel");
        Refresh();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [DashboardBox, RefreshDashboardButton, AdaptersBox, InstallAdaptersButton,
            ClearAdaptersButton, AutoRefreshToggle, TtlBox, ProxyBox];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        var cloud = settings.Cloud;
        _loading = true;
        DashboardBox.Text = cloud.DashboardUrl;
        AdaptersBox.Text = cloud.AdaptersUrl;
        AutoRefreshToggle.IsOn = cloud.AutoRefresh;
        TtlBox.Value = cloud.ManifestTtlMinutes;
        ProxyBox.Text = cloud.Proxy;
        _loading = false;
        UpdateDashboardStatus();
        UpdateAdaptersStatus();
    }

    private void UpdateDashboardStatus()
    {
        var catalog = LauncherRuntime.Catalog;
        var (total, deployable, installed, stars) = catalog.Summary();
        var lines = new List<string>
        {
            string.Format(_loc("cloudSourcesDashboardSummary"), total, deployable, installed, stars),
        };
        lines.Add(catalog.UsingSeed
            ? _loc("cloudSourcesDashboardSeed")
            : string.Format(_loc("cloudSourcesDashboardCached"), catalog.GeneratedAt));
        if (catalog.LastError.Length > 0)
            lines.Add(string.Format(_loc("cloudSourcesDashboardError"), catalog.LastError));
        DashboardStatus.Text = string.Join(Environment.NewLine, lines.Where(line => line.Length > 0));
    }

    private void UpdateAdaptersStatus()
    {
        var adapters = LauncherRuntime.Adapters;
        var lines = new List<string>
        {
            string.Format(_loc("cloudSourcesAdaptersSummary"), adapters.BundledCount, adapters.RemoteCount),
        };
        if (adapters.RemoteCount > 0 && adapters.RemoteGeneratedAt.Length > 0)
            lines.Add(string.Format(_loc("cloudSourcesAdaptersRemoteAt"), adapters.RemoteGeneratedAt));
        AdaptersStatus.Text = string.Join(Environment.NewLine, lines.Where(line => line.Length > 0));
        ClearAdaptersButton.IsEnabled = adapters.RemoteCount > 0;
    }

    private void Dashboard_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Cloud.DashboardUrl = (DashboardBox.Text ?? string.Empty).Trim();
        LauncherRuntime.Save();
    }

    private void Adapters_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Cloud.AdaptersUrl = (AdaptersBox.Text ?? string.Empty).Trim();
        LauncherRuntime.Save();
        InstallAdaptersButton.IsEnabled = LauncherNet.IsHttpsUrl(LauncherRuntime.Settings.Cloud.AdaptersUrl);
    }

    private void AutoRefresh_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Cloud.AutoRefresh = AutoRefreshToggle.IsOn;
        LauncherRuntime.Save();
    }

    private void Ttl_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        LauncherRuntime.Settings.Cloud.ManifestTtlMinutes = (int)Math.Clamp(args.NewValue, 5, 10080);
        LauncherRuntime.Save();
    }

    private void Proxy_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Cloud.Proxy = (ProxyBox.Text ?? string.Empty).Trim();
        LauncherRuntime.Save();
    }

    private async void RefreshDashboard_Click(object sender, RoutedEventArgs args)
    {
        if (_cancellation is not null)
            return;
        _cancellation = new CancellationTokenSource();
        RefreshDashboardButton.IsEnabled = false;
        DashboardStatus.Text = _loc("cloudSourcesRefreshing");
        try
        {
            var result = await LauncherRuntime.Catalog.RefreshAsync(true, _cancellation.Token).ConfigureAwait(true);
            DashboardStatus.Text = result.Ok
                ? _loc(result.Cached ? "cloudSourcesRefreshCached" : "cloudSourcesRefreshDone")
                : string.Format(_loc("cloudSourcesRefreshFailed"), result.Error);
        }
        catch (OperationCanceledException)
        {
            DashboardStatus.Text = _loc("cloudSourcesRefreshFailed");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            RefreshDashboardButton.IsEnabled = true;
            UpdateDashboardStatus();
        }
    }

    private async void InstallAdapters_Click(object sender, RoutedEventArgs args)
    {
        if (_cancellation is not null)
            return;
        string url = (AdaptersBox.Text ?? string.Empty).Trim();
        if (!LauncherNet.IsHttpsUrl(url))
        {
            AdaptersStatus.Text = _loc("cloudSourcesAdaptersHttpsOnly");
            return;
        }

        _cancellation = new CancellationTokenSource();
        InstallAdaptersButton.IsEnabled = false;
        AdaptersStatus.Text = _loc("cloudSourcesAdaptersInstalling");
        try
        {
            int count = await LauncherRuntime.Adapters.InstallRemoteAsync(url, _cancellation.Token).ConfigureAwait(true);
            LauncherRuntime.Settings.Cloud.AdaptersUrl = url;
            LauncherRuntime.Save();
            AdaptersStatus.Text = string.Format(_loc("cloudSourcesAdaptersInstalled"), count);
        }
        catch (OperationCanceledException)
        {
            AdaptersStatus.Text = _loc("cloudSourcesAdaptersInstallFailed");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or System.Text.Json.JsonException or ArgumentException)
        {
            AdaptersStatus.Text = string.Format(_loc("cloudSourcesAdaptersInstallFailed"), error.Message);
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            InstallAdaptersButton.IsEnabled = true;
            UpdateAdaptersStatus();
        }
    }

    private void ClearAdapters_Click(object sender, RoutedEventArgs args)
    {
        LauncherRuntime.Adapters.ClearRemote();
        UpdateAdaptersStatus();
    }

    internal void CancelPendingRefresh()
    {
        _cancellation?.Cancel();
    }

    internal void AnimateEntrance(bool reduceMotion)
    {
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }
}
