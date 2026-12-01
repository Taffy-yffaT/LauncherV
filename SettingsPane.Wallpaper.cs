using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private bool _wallpaperReady;
    private bool _wallpaperEngineLoading;
    private bool _wallpaperEngineApplying;
    private List<WallpaperItem> _wallpaperItems = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _wallpaperDebounce;

    private void WallpaperEnableToggle_Toggled(object sender, RoutedEventArgs args) => CommitWallpaper();

    private void WallpaperSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) => CommitWallpaper();

    private void WallpaperDimSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args) =>
        CommitWallpaper(debounce: true);

    private void WallpaperBlurSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args) =>
        CommitWallpaper(debounce: true);

    /// <summary>
    /// A slider drag fires dozens of value changes; coalesce them so the backdrop
    /// still updates while the user is dragging instead of only after dismissal.
    /// </summary>
    private void QueueWallpaperPreview()
    {
        if (_wallpaperDebounce is null)
        {
            _wallpaperDebounce = DispatcherQueue.CreateTimer();
            _wallpaperDebounce.Interval = TimeSpan.FromMilliseconds(140);
            _wallpaperDebounce.IsRepeating = false;
            _wallpaperDebounce.Tick += (_, _) => WallpaperChanged?.Invoke(this, EventArgs.Empty);
        }
        _wallpaperDebounce.Stop();
        _wallpaperDebounce.Start();
    }

    private void ApplyWallpaperLabels()
    {
        WallpaperHeading.Text = _text("wallpaperHeading");
        WallpaperDescription.Text = _text("wallpaperDescription");
        WallpaperEnableLabel.Text = _text("wallpaperEnable");
        WallpaperSourceLabel.Text = _text("wallpaperSource");
        WallpaperDimLabel.Text = _text("wallpaperDim");
        WallpaperBlurLabel.Text = _text("wallpaperBlur");
        WallpaperPickButton.Content = _text("wallpaperPick");
        WallpaperClearButton.Content = _text("wallpaperClear");
        WallpaperEngineRefreshButton.Content = _text("wallpaperEngineRefresh");
        WallpaperEnginePlayButton.Content = _text("wallpaperEnginePlay");
        SetItemText(WallpaperSourceComboBox, ["wallpaperSourceNone", "wallpaperSourceCustom", "wallpaperSourceEngine"]);
        AutomationProperties.SetLabeledBy(WallpaperSourceComboBox, WallpaperSourceLabel);
        AutomationProperties.SetName(WallpaperEnableToggle, WallpaperEnableLabel.Text);
    }

    /// <summary>Refresh the wallpaper card from the launcher settings document.</summary>
    internal void RefreshWallpaper()
    {
        var wallpaper = LauncherRuntime.Settings.Wallpaper;
        _wallpaperReady = false;

        WallpaperEnableToggle.IsOn = wallpaper.Enabled;
        SelectByTag(WallpaperSourceComboBox, wallpaper.Source);
        WallpaperDimSlider.Value = Math.Clamp(wallpaper.Dim, 0, 90);
        WallpaperBlurSlider.Value = Math.Clamp(wallpaper.Blur, 0, 24);
        WallpaperDimValue.Text = $"{wallpaper.Dim}%";
        WallpaperBlurValue.Text = wallpaper.Blur.ToString(CultureInfo.InvariantCulture);

        bool custom = wallpaper.Source == "custom";
        bool engine = wallpaper.Source == "engine";
        WallpaperCustomPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        // Dim and blur apply to any wallpaper, not only a picked file.
        WallpaperEffectsPanel.Visibility = custom || engine ? Visibility.Visible : Visibility.Collapsed;
        WallpaperEnginePanel.Visibility = engine ? Visibility.Visible : Visibility.Collapsed;

        string resolved = LauncherWallpaper.Resolve(wallpaper.File);
        WallpaperFileValue.Text = resolved.Length > 0
            ? Path.GetFileName(resolved)
            : _text("wallpaperFileUnset");
        WallpaperClearButton.IsEnabled = resolved.Length > 0;
        WallpaperStatus.Text = DescribeWallpaperStatus(wallpaper, resolved);

        _wallpaperReady = true;
        if (engine)
            _ = LoadWallpaperEngineLibraryAsync(force: false);
    }

    private string DescribeWallpaperStatus(WallpaperSettings wallpaper, string resolved)
    {
        if (!wallpaper.Enabled)
            return _text("wallpaperStatusDisabled");
        if (wallpaper.Source == "engine")
        {
            var info = LauncherWallpaperEngine.Detect();
            if (!info.Installed)
                return _text("wallpaperEngineMissing");
            return string.Format(CultureInfo.CurrentCulture, _text("wallpaperEngineFoundFormat"),
                wallpaper.WeTitle.Length > 0 ? wallpaper.WeTitle : info.Dir);
        }
        if (wallpaper.Source == "custom")
            return resolved.Length > 0 ? _text("wallpaperStatusCustom") : _text("wallpaperStatusMissing");
        return _text("wallpaperStatusNone");
    }

    private void CommitWallpaper(bool debounce = false)
    {
        if (!_wallpaperReady)
            return;

        var settings = LauncherRuntime.Settings;
        var wallpaper = settings.Wallpaper;
        wallpaper.Enabled = WallpaperEnableToggle.IsOn;
        wallpaper.Source = (WallpaperSourceComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        wallpaper.Dim = (int)Math.Round(WallpaperDimSlider.Value);
        wallpaper.Blur = (int)Math.Round(WallpaperBlurSlider.Value);
        WallpaperDimValue.Text = $"{wallpaper.Dim}%";
        WallpaperBlurValue.Text = wallpaper.Blur.ToString(CultureInfo.InvariantCulture);

        bool custom = wallpaper.Source == "custom";
        bool engine = wallpaper.Source == "engine";
        WallpaperCustomPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        // Dim and blur apply to any wallpaper, not only a picked file.
        WallpaperEffectsPanel.Visibility = custom || engine ? Visibility.Visible : Visibility.Collapsed;
        WallpaperEnginePanel.Visibility = engine ? Visibility.Visible : Visibility.Collapsed;
        WallpaperStatus.Text = DescribeWallpaperStatus(wallpaper, LauncherWallpaper.Resolve(wallpaper.File));

        LauncherRuntime.Save();
        if (debounce)
        {
            QueueWallpaperPreview();
            return;
        }
        WallpaperChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void WallpaperPickButton_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp" })
                picker.FileTypeFilter.Add(extension);
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSingleFileAsync();
            if (file is null)
                return;

            var pick = LauncherWallpaper.Adopt(file.Path);
            if (!pick.Ok)
            {
                WallpaperStatus.Text = string.Format(CultureInfo.CurrentCulture, _text("wallpaperPickFailed"), pick.Error);
                return;
            }

            var settings = LauncherRuntime.Settings;
            settings.Wallpaper.File = pick.File;
            settings.Wallpaper.Source = "custom";
            settings.Wallpaper.Enabled = true;
            LauncherRuntime.Save();
            RefreshWallpaper();
            WallpaperChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or IOException or UnauthorizedAccessException)
        {
            WallpaperStatus.Text = string.Format(CultureInfo.CurrentCulture, _text("wallpaperPickFailed"), error.Message);
        }
    }

    private void WallpaperClearButton_Click(object sender, RoutedEventArgs args)
    {
        LauncherWallpaper.Clear(LauncherRuntime.Settings);
        LauncherRuntime.Save();
        RefreshWallpaper();
        WallpaperChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void WallpaperEngineRefreshButton_Click(object sender, RoutedEventArgs args) =>
        await LoadWallpaperEngineLibraryAsync(force: true);

    private async Task LoadWallpaperEngineLibraryAsync(bool force)
    {
        if (_wallpaperEngineLoading)
            return;
        _wallpaperEngineLoading = true;
        WallpaperEngineRefreshButton.IsEnabled = false;
        WallpaperEngineStatus.Text = _text("wallpaperEngineScanning");
        try
        {
            var info = LauncherWallpaperEngine.Detect();
            if (!info.Installed)
            {
                WallpaperEngineStatus.Text = _text("wallpaperEngineMissing");
                WallpaperEngineComboBox.ItemsSource = null;
                return;
            }

            _wallpaperItems = await Task.Run(() => LauncherWallpaperEngine.Library(48, force));
            if (_wallpaperItems.Count == 0)
            {
                WallpaperEngineStatus.Text = string.Format(CultureInfo.CurrentCulture,
                    _text("wallpaperEngineEmptyFormat"), info.Dir);
                WallpaperEngineComboBox.ItemsSource = null;
                return;
            }

            var options = _wallpaperItems
                .Select(item => new WallpaperEngineOption(item.Id, item.Title, item.Dynamic))
                .ToList();
            _wallpaperEngineApplying = true;
            try
            {
                WallpaperEngineComboBox.ItemsSource = options;
                string selected = LauncherRuntime.Settings.Wallpaper.WeId;
                WallpaperEngineComboBox.SelectedValue = options.Any(option => option.Id == selected) ? selected : options[0].Id;
            }
            finally
            {
                _wallpaperEngineApplying = false;
            }
            WallpaperEngineStatus.Text = string.Format(CultureInfo.CurrentCulture,
                _text("wallpaperEngineLibraryFormat"), options.Count);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Text.Json.JsonException)
        {
            WallpaperEngineStatus.Text = string.Format(CultureInfo.CurrentCulture, _text("wallpaperEngineErrorFormat"), error.Message);
        }
        finally
        {
            _wallpaperEngineLoading = false;
            WallpaperEngineRefreshButton.IsEnabled = true;
        }
    }

    private void WallpaperEngineComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_wallpaperReady || _wallpaperEngineApplying ||
            WallpaperEngineComboBox.SelectedValue is not string id || id.Length == 0)
            return;
        var item = _wallpaperItems.FirstOrDefault(candidate => candidate.Id == id);
        if (item is null)
            return;

        var wallpaper = LauncherRuntime.Settings.Wallpaper;
        wallpaper.Source = "engine";
        wallpaper.WeId = item.Id;
        wallpaper.WeTitle = item.Title;
        wallpaper.WeKind = item.Type;
        wallpaper.WeFile = item.MainPath;
        wallpaper.Enabled = true;
        LauncherRuntime.Save();
        WallpaperStatus.Text = DescribeWallpaperStatus(wallpaper, LauncherWallpaper.Resolve(wallpaper.File));
        WallpaperChanged?.Invoke(this, EventArgs.Empty);
    }

    private void WallpaperEnginePlayButton_Click(object sender, RoutedEventArgs args)
    {
        var wallpaper = LauncherRuntime.Settings.Wallpaper;
        string file = wallpaper.WeFile.Length > 0 ? wallpaper.WeFile : string.Empty;
        if (file.Length == 0)
        {
            WallpaperEngineStatus.Text = _text("wallpaperEngineNoScene");
            return;
        }

        var (ok, error) = LauncherWallpaperEngine.OpenInEngine(file);
        WallpaperEngineStatus.Text = ok ? _text("wallpaperEnginePlayed") : string.Format(
            CultureInfo.CurrentCulture, _text("wallpaperEnginePlayFailed"), error);
    }

    internal event EventHandler? WallpaperChanged;

    private static void SelectByTag(ComboBox comboBox, string? tag)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }
        if (comboBox.Items.Count > 0)
            comboBox.SelectedIndex = 0;
    }

    private sealed record WallpaperEngineOption(string Id, string Title, bool Dynamic)
    {
        public string Label => Dynamic ? $"{Title} · 动态" : Title;
    }
}
