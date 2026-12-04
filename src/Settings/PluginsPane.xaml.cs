using System.Globalization;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// The 插件 settings page: list what is installed, switch it on or off, install a folder
/// and remove it again.
///
/// Kept as its own <see cref="UserControl"/> — the same shape as ConnectionPane and
/// GameDirectoryPane — so the settings shell only needs a one-line reference and this
/// feature stays self-contained.
/// </summary>
public sealed partial class PluginsPane : UserControl
{
    /// <summary>Raised when a plugin was enabled, disabled, installed or removed.</summary>
    internal event EventHandler? PluginsChanged;

    /// <summary>面板不自己播音效，只发事件，由主窗口统一播（见 agent.md 第 4 节）。</summary>
    internal event EventHandler<string>? SoundRequested;

    private Func<string, string> _text = static key => key;
    private LauncherPluginHost? _host;
    private bool _busy;

    private Brush _cardBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _lineBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _textBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _mutedBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _accentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _softBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public PluginsPane()
    {
        InitializeComponent();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        HeadingText.Text = _text("pluginsHeading");
        HintText.Text = _text("pluginsHint");
        InstallButton.Content = _text("pluginsInstall");
        OpenFolderButton.Content = _text("pluginsOpenFolder");
        EmptyText.Text = _text("pluginsEmpty");
        Refresh();
    }

    /// <summary>Real brushes from the settings shell; the XAML starts transparent.</summary>
    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush soft)
    {
        _cardBrush = card;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _softBrush = soft;
        ((SolidColorBrush)Resources["PluginCardBrush"]).Color = ((SolidColorBrush)card).Color;
        ((SolidColorBrush)Resources["PluginLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PluginTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PluginMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PluginAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PluginAccentSoftBrush"]).Color = ((SolidColorBrush)soft).Color;
        Refresh();
    }

    /// <summary>Set by the main window once the plugin host exists.</summary>
    internal void AttachHost(LauncherPluginHost host)
    {
        _host = host;
        Refresh();
    }

    /// <summary>Rebuild the list from the host's current state.</summary>
    internal void Refresh()
    {
        if (PluginList is null)
            return;

        PluginList.Children.Clear();

        var plugins = _host?.Plugins ?? [];
        EmptyText.Visibility = plugins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var plugin in plugins)
            PluginList.Children.Add(BuildRow(plugin));
    }

    private FrameworkElement BuildRow(LoadedPlugin plugin)
    {
        var manifest = plugin.Manifest;
        string displayName = manifest.Name.Length > 0 ? manifest.Name : manifest.Id;

        var card = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _lineBrush,
            Background = _cardBrush,
        };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 3 };
        info.Children.Add(new TextBlock
        {
            Text = displayName,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });

        string meta = string.Format(CultureInfo.CurrentCulture, "{0} · v{1}", manifest.Id,
            manifest.Version.Length > 0 ? manifest.Version : "1.0.0");
        if (manifest.Author.Length > 0)
            meta += $" · {manifest.Author}";
        info.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = _mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });

        if (manifest.Description.Length > 0)
        {
            info.Children.Add(new TextBlock
            {
                Text = manifest.Description,
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        info.Children.Add(new TextBlock
        {
            Text = DescribeState(plugin),
            FontSize = 11,
            Foreground = plugin.Enabled ? _accentBrush : _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        grid.Children.Add(info);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var toggle = new ToggleSwitch
        {
            IsOn = plugin.Enabled,
            MinWidth = 0,
            OnContent = string.Empty,
            OffContent = string.Empty,
            IsEnabled = !_busy,
        };
        AutomationProperties.SetName(toggle,
            string.Format(CultureInfo.CurrentCulture, _text("pluginsToggle"), displayName));
        string pluginId = manifest.Id;
        toggle.Toggled += (_, _) =>
        {
            if (_busy || _host is null)
                return;
            SoundRequested?.Invoke(this, "toggle");
            _busy = true;
            try
            {
                bool ok = _host.SetEnabled(pluginId, toggle.IsOn);
                StatusText.Text = ok
                    ? (toggle.IsOn ? _text("pluginsEnabled") : _text("pluginsDisabled"))
                    : _text("pluginsToggleFailed");
            }
            finally
            {
                _busy = false;
            }
            Refresh();
            PluginsChanged?.Invoke(this, EventArgs.Empty);
        };
        actions.Children.Add(toggle);

        var remove = new Button
        {
            Content = _text("pluginsRemove"),
            MinHeight = 30,
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 11,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = _softBrush,
            Foreground = _accentBrush,
            IsEnabled = !_busy,
        };
        AutomationProperties.SetName(remove,
            string.Format(CultureInfo.CurrentCulture, _text("pluginsRemove"), displayName));
        remove.Click += async (_, _) =>
        {
            // async void: anything that escapes here terminates the process, so the whole
            // body is guarded.
            SoundRequested?.Invoke(this, "selected");
            try
            {
                if (_host is null || !await ConfirmRemoveAsync(_host, displayName))
                    return;
                var (_, message) = _host.Remove(pluginId);
                StatusText.Text = message;
                Refresh();
                PluginsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                StatusText.Text = error.Message;
            }
        };
        actions.Children.Add(remove);

        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private string DescribeState(LoadedPlugin plugin)
    {
        if (plugin.UserDisabled)
            return _text("pluginsStateDisabled");
        if (!plugin.Enabled)
            return plugin.Error.Length > 0
                ? string.Format(CultureInfo.CurrentCulture, _text("pluginsStateFailed"), plugin.Error)
                : _text("pluginsStateInactive");

        // A surface plugin contributes an interface, not widgets — saying "0 widgets"
        // would read like something failed.
        if (plugin.SurfaceProvider is not null)
            return _text("pluginsStateSurface");

        int widgets = plugin.CodeWidgets.Count + plugin.DeclarativeWidgets.Count;
        return string.Format(CultureInfo.CurrentCulture, _text("pluginsStateActive"),
            widgets, plugin.Commands.Count);
    }

    /// <summary>
    /// Ask before removing a plugin. The dialog explains that the files may outlive the
    /// session, and can be told to stop asking.
    /// </summary>
    private async Task<bool> ConfirmRemoveAsync(LauncherPluginHost host, string pluginName)
    {
        if (host.GetPreference(LauncherPluginHost.SkipRemoveWarningKey, false))
            return true;
        if (XamlRoot is null)
            return true;

        var checkbox = new CheckBox
        {
            Content = _text("pluginsRemoveDontAsk"),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
        };

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, _text("pluginsRemoveBody"), pluginName),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
        });
        body.Children.Add(checkbox);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _text("pluginsRemoveTitle"),
            Content = body,
            PrimaryButtonText = _text("pluginsRemove"),
            CloseButtonText = _text("cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception error)
        {
            // WinUI throws a COMException (0x80000019) when another dialog already owns
            // the root, and an uncaught exception inside an async void handler takes the
            // whole process down. Refuse the removal and say why.
            StatusText.Text = error.Message;
            return false;
        }

        if (result != ContentDialogResult.Primary)
        {
            SoundRequested?.Invoke(this, "back");
            return false;
        }

        if (checkbox.IsChecked == true)
            host.SetPreference(LauncherPluginHost.SkipRemoveWarningKey, true);
        return true;
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs args)
    {
        SoundRequested?.Invoke(this, "selected");
        try
        {
            await InstallAsync();
        }
        catch (Exception error)
        {
            StatusText.Text = error.Message;
        }
    }

    private async Task InstallAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
        };
        picker.FileTypeFilter.Add("*");
        if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);

        Windows.Storage.StorageFolder? folder;
        try
        {
            folder = await picker.PickSingleFolderAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            StatusText.Text = error.Message;
            return;
        }
        if (folder is null || _host is null)
            return;

        var (_, message) = _host.Install(folder.Path);
        StatusText.Text = message;
        Refresh();
        PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs args)
    {
        SoundRequested?.Invoke(this, "selected");
        try
        {
            string root = LauncherPluginHost.PluginRootForManagement();
            Directory.CreateDirectory(root);
            Engine.LauncherPaths.RevealInExplorer(root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = error.Message;
        }
    }
}
