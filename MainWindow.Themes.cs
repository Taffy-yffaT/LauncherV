using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherThemePackStore? _themePackStore;
    private IReadOnlyList<LauncherThemePack> _installedThemePacks = Array.Empty<LauncherThemePack>();
    private LauncherThemePack? _activeThemePack;
    private readonly LauncherThemeSoundPlayer _themeSoundPlayer = new();
    private CancellationTokenSource? _themePreviewCancellation;
    private bool _launchLoadingScreenOpen;
    private bool _returningFromLaunchLoading;
    private bool _inlineLaunchLoading;
    private bool _hasProtocolActivation;
    private bool _themeStoreUnavailable;
    private bool _themeImportPending;
    private bool _suppressNextRepositoryPickerOpenSound;
    private readonly HashSet<Control> _themePointerTargets = new();
    private readonly ConditionalWeakTable<UIElement, object> _themeSoundKeyScopes = new();
    private PointerEventHandler? _themeSliderReleaseHandler;
    private object? _pendingThemeKeySound;

    private void InitializeThemeSystem()
    {
        try
        {
            var store = new LauncherThemePackStore();
            _themePackStore = store;
            try
            {
                _installedThemePacks = store.LoadInstalled();
            }
            catch (Exception error) when (IsThemeStoreError(error))
            {
                _themeStoreUnavailable = true;
                _installedThemePacks = Array.Empty<LauncherThemePack>();
            }
        }
        catch (Exception error) when (IsThemeStoreError(error))
        {
            _themeStoreUnavailable = true;
            _themePackStore = null;
            _installedThemePacks = Array.Empty<LauncherThemePack>();
        }

        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        PreferencesPane.SetThemePacks(_installedThemePacks);
        if (_themeStoreUnavailable)
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
        PreferencesPane.ThemePackInstallRequested += ThemePackInstallRequested;
        PreferencesPane.ThemePreviewRequested += ThemePreviewRequested;
        PreferencesPane.ThemePackUninstallRequested += ThemePackUninstallRequested;
        ThemePlayback.ReturnRequested += (_, _) =>
        {
            PlayThemeSound("back");
            _ = ReturnFromLaunchLoadingAsync();
        };
        Root.PreviewKeyDown += InlineLaunch_PreviewKeyDown;
        InitializeThemeSounds();
        ThemePlayback.SetPalette(_palette, _highContrast,
            _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null);
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);
        ApplyAppearance();
    }

    private static bool IsThemeStoreError(Exception error) => error is LauncherThemePackStoreException or IOException or
        UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
    private async void ThemePackInstallRequested(object? sender, EventArgs args)
    {
        if (_closed || _themeImportPending)
            return;
        if (_themePackStore is not { } store)
        {
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
            return;
        }

        _themeImportPending = true;
        bool picking = true;
        try
        {
            var selectedPath = LauncherThemeFilePicker.Pick(
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id), _text.Get("themePackInstall"));
            if (selectedPath is null || _closed)
                return;

            picking = false;
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInstalling"));
            LauncherThemePack installed = await store.InstallArchiveAsync(selectedPath, _lifetime.Token);
            if (_closed)
                return;

            RefreshInstalledThemePacks();
            if (!_themeStoreUnavailable)
                PreferencesPane.SetThemePackStatus(string.Format(_text.Get("themePackInstalledFormat"), installed.DisplayName));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            if (_closed)
                return;
            string key = picking ? "themePackPickerFailed" : error switch
            {
                LauncherThemePackAlreadyInstalledException => "themePackInstallConflict",
                LauncherThemePackValidationException { InnerException: NotSupportedException } => "themePackInstallUnsupported",
                LauncherThemePackValidationException or InvalidDataException => "themePackInstallInvalid",
                LauncherThemePackSpaceException => "themePackNoSpace",
                UnauthorizedAccessException or System.Security.SecurityException => "themePackInstallAccessDenied",
                IOException { HResult: unchecked((int)0x80070005) } => "themePackInstallAccessDenied",
                IOException => "themePackInstallStorageError",
                NotSupportedException => "themePackInstallUnsupported",
                _ => "themePackInstallFailed"
            };
            string message = _text.Get(key);
            if (picking || key is "themePackInstallFailed" or "themePackInstallAccessDenied" or "themePackInstallStorageError")
                message += $" (0x{error.HResult:X8})";
            PreferencesPane.SetThemePackStatus(message, error: true);
        }
        finally
        {
            _themeImportPending = false;
        }
    }
    private async void ThemePreviewRequested(LauncherThemePreviewKind kind)
    {
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || _activeThemePack is null)
            return;

        if (PreferencesPane.IsOpen)
            await PreferencesPane.DismissForThemePreviewAsync();
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || _activeThemePack is null)
            return;

        if (kind == LauncherThemePreviewKind.LauncherIntro)
        {
            if (_activeThemePack.LauncherIntroFrames.Count == 0 && _activeThemePack.LauncherIntroVideo is null && !_activeThemePack.SupportsLayeredScenePlayback)
                return;
            SetMainInteractive(false);
            try
            {
                await ThemePlayback.PlayLauncherIntroAsync(_activeThemePack, _text.Get, _reduceMotion);
            }
            finally
            {
                if (!_closed && !_launchLoadingScreenOpen)
                {
                    SetMainInteractive(true);
                    LaunchButton.Focus(FocusState.Programmatic);
                }
            }
            return;
        }

        await ShowGameLoadingPreviewAsync();
    }

    internal void SetGameLaunchLoadingStatus(string? information, double? percentage = null)
    {
        var layout = _activeThemePack?.LoadingTextLayout ?? LauncherThemeLoadingTextLayout.Vi;
        if (_launchLoadingScreenOpen)
        {
            ThemePlayback.SetLoadingStatus(information, percentage);
            return;
        }
        if (_inlineLaunchLoading)
        {
            string caption = LauncherThemePlayback.FormatLoadingStatus(layout, information, percentage, _text.Get);
            SetLaunchHint(string.IsNullOrWhiteSpace(information) ? null : caption);
            LaunchProgressBar.IsIndeterminate = percentage is null;
            if (percentage is { } value)
                LaunchProgressBar.Value = Math.Clamp(value, 0, 100);
            LaunchProgressBar.Visibility = Visibility.Visible;
        }
    }

    private async Task BeginGameLaunchLoadingAsync()
    {
        if (_launchLoadingScreenOpen || _inlineLaunchLoading || _closed)
            return;

        if (_activeThemePack is not { } theme || !_appearance.UseGameLoadingScreen)
        {
            _inlineLaunchLoading = true;
            SetLaunchButtonState(starting: true);
            return;
        }

        _launchLoadingScreenOpen = true;
        ApplySettingsRail();
        SetLaunchButtonState(starting: true);
        if (!await ThemePlayback.ShowGameLaunchAsync(theme, _text.Get, _reduceMotion,
                _appearance.LoadingStatusBarScalePercent))
        {
            // No playback layer could be attached. Keep the inline launch state cancellable.
            _launchLoadingScreenOpen = false;
            _inlineLaunchLoading = true;
        }
    }

    private void SetLaunchButtonState(bool starting)
    {
        if (starting && LaunchButton.FocusState != FocusState.Unfocused)
            RepositoryPicker.Focus(FocusState.Programmatic);
        LaunchButton.IsEnabled = !starting;
        LaunchLabel.Text = _text.Get(starting ? "themeLoadingInlineLabel" : "launch");
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
        LaunchProgressBar.IsIndeterminate = false;
        LaunchProgressBar.Value = 0;
        LaunchProgressBar.Visibility = Visibility.Collapsed;
        if (starting)
            SetLaunchHint(null);
        else
            UpdateLaunchHint();
    }

    private async Task ShowGameLoadingPreviewAsync()
    {
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || _activeThemePack is not { } theme)
            return;

        _launchLoadingScreenOpen = true;
        ApplySettingsRail();
        LaunchButton.IsEnabled = false;
        _themePreviewCancellation?.Cancel();
        _themePreviewCancellation?.Dispose();
        _themePreviewCancellation = new CancellationTokenSource();
        CancellationToken cancellation = _themePreviewCancellation.Token;
        bool attached = await ThemePlayback.ShowGameLaunchAsync(theme, _text.Get, _reduceMotion,
            _appearance.LoadingStatusBarScalePercent);
        if (_closed || cancellation.IsCancellationRequested)
            return;
        if (!attached)
        {
            await ReturnFromLaunchLoadingAsync();
            return;
        }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(12), cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        if (!cancellation.IsCancellationRequested && !_closed)
            await ReturnFromLaunchLoadingAsync();
    }

    private async void ThemePackUninstallRequested(string id) => await UninstallThemePackAsync(id);

    private async Task UninstallThemePackAsync(string id)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            CornerRadius = new CornerRadius(_appearance.WindowStyle == AppearanceWindowStyle.Windows11 ? 8 : 0),
            Title = _text.Get("themePackConfirmRemoveTitle"),
            Content = _text.Get("themePackConfirmRemoveBody"),
            PrimaryButtonText = _text.Get("themePackRemove"),
            CloseButtonText = _text.Get("close"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed)
            return;

        var store = _themePackStore;
        if (store is null)
            return;
        try
        {
            bool wasActive = _appearance.ActiveThemePackId == id;
            if (!store.Uninstall(id))
                return;

            if (wasActive)
            {
                _appearance = _appearance with
                {
                    ActiveThemePackId = null,
                    UseLauncherIntro = false,
                    UseThemeColorOverride = false,
                    UseGameLoadingScreen = false
                };
                _ = LauncherAppearanceFile.Save(_appearance);
            }
            RefreshInstalledThemePacks();
            ApplyAppearance();
            PreferencesPane.SetThemePackStatus(_text.Get("themePackRemoved"));
        }
        catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException)
        {
            if (!_closed)
                PreferencesPane.SetThemePackStatus(_text.Get("themePackInstallFailed"), error: true);
        }
    }

    private void RefreshInstalledThemePacks()
    {
        var store = _themePackStore;
        if (store is null)
        {
            _installedThemePacks = Array.Empty<LauncherThemePack>();
            _activeThemePack = null;
            PreferencesPane.SetThemePacks(_installedThemePacks);
            ThemePlayback.SetPalette(_palette, _highContrast,
                _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null);
            return;
        }

        try
        {
            _installedThemePacks = store.LoadInstalled();
            _themeStoreUnavailable = false;
        }
        catch (Exception error) when (IsThemeStoreError(error))
        {
            _installedThemePacks = Array.Empty<LauncherThemePack>();
            _themeStoreUnavailable = true;
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
        }
        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        PreferencesPane.SetThemePacks(_installedThemePacks);
        ThemePlayback.SetPalette(_palette, _highContrast,
            _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null);
    }
    private void InlineLaunch_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!_inlineLaunchLoading || args.Handled || args.Key is not (VirtualKey.Escape or VirtualKey.Back))
            return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown)
        {
            PlayThemeSound("back");
            CancelPendingLaunch();
            _ = ReturnFromLaunchLoadingAsync();
        }
    }

    private void InitializeThemeSounds()
    {
        PreferencesPane.BackNavigationRequested += (_, _) => PlayThemeSound("back");
        PreferencesPane.KeyboardCategorySoundRequested += (_, _) => PlayThemeSound("select");
        PreferencesPane.SliderProgressSoundRequested += (_, _) => PlayThemeSound("progress");
        AttachThemeSoundKeyScope(Root);
        Root.Loaded += (_, _) => AttachThemeSoundHandlers();
    }

    private void AttachThemeSoundKeyScope(UIElement scope)
    {
        if (_themeSoundKeyScopes.TryGetValue(scope, out _))
            return;
        _themeSoundKeyScopes.Add(scope, new object());
        scope.PreviewKeyDown += ThemeNavigation_PreviewKeyDown;
        scope.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => _pendingThemeKeySound = null), handledEventsToo: true);
    }

    private void ThemeNavigation_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || _closed || Root.XamlRoot is not { } xamlRoot)
            return;

        _pendingThemeKeySound = null;
        var previousFocus = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
        var source = args.OriginalSource as DependencyObject ?? previousFocus;
        var selector = FindThemeSoundSelector(source) ?? FindThemeSoundSelector(previousFocus);
        var combo = selector as ComboBox;
        var key = args.Key;
        bool isAlt = args.KeyStatus.IsMenuKeyDown;

        // Let Alt+Down open the combo before the settings pane handles Down as focus navigation.
        if (key == VirtualKey.Down && isAlt && combo is { IsEnabled: true, IsDropDownOpen: false })
        {
            args.Handled = true;
            combo.IsDropDownOpen = true;
            return;
        }

        if (combo is { IsDropDownOpen: true })
        {
            if (key == VirtualKey.Escape)
            {
                // Keep native Escape cancellation (including restoring any tentative selection).
                QueueThemeKeySound("back", () => !combo.IsDropDownOpen);
                return;
            }
            if (key == VirtualKey.Back && !combo.IsEditable)
            {
                args.Handled = true;
                combo.IsDropDownOpen = false;
                PlayThemeSound("back");
                return;
            }
        }

        if (isAlt || key is not (VirtualKey.Tab or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down) ||
            (key is VirtualKey.Left or VirtualKey.Right && FindVisualAncestor<Slider>(source) is not null))
            return;

        int? previousIndex = selector?.SelectedIndex;
        bool dropdownWasOpen = combo?.IsDropDownOpen == true;
        QueueThemeKeySound("select", () =>
        {
            var currentFocus = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
            if (combo is not null && combo.IsDropDownOpen != dropdownWasOpen)
            {
                // Opening has its own sound; closing with Tab counts only if focus leaves the combo.
                return dropdownWasOpen && key == VirtualKey.Tab && currentFocus is not null &&
                    !Equals(combo, FindThemeSoundSelector(currentFocus));
            }
            return (currentFocus is not null && !Equals(previousFocus, currentFocus)) ||
                selector?.SelectedIndex != previousIndex;
        });
    }

    private static Selector? FindThemeSoundSelector(DependencyObject? element) =>
        (FindVisualAncestor<SelectorItem>(element) is { } item
            ? ItemsControl.ItemsControlFromItemContainer(item) as Selector
            : null) ?? FindVisualAncestor<Selector>(element);

    private LauncherThemePack? FindThemeSoundPack(string profileId) => _installedThemePacks.FirstOrDefault(theme =>
        ReferenceEquals(theme, _activeThemePack) && theme.ButtonSounds.Any(sound => sound.ProfileId == profileId)) ??
        _installedThemePacks.FirstOrDefault(theme => theme.ButtonSounds.Any(sound => sound.ProfileId == profileId));

    private void QueueThemeKeySound(string actionId, Func<bool> didNavigate)
    {
        if (_appearance.SelectedKeySoundProfileId is not { } profileId || FindThemeSoundPack(profileId) is not { } soundTheme)
            return;

        // Navigation may complete after PreviewKeyDown. Only the newest still-current input may speak.
        var request = new object();
        _pendingThemeKeySound = request;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !ReferenceEquals(_pendingThemeKeySound, request))
                return;
            _pendingThemeKeySound = null;
            if (_appearance.SelectedKeySoundProfileId == profileId && didNavigate())
                _themeSoundPlayer.Play(FindThemeSoundPack(profileId) ?? soundTheme, profileId, actionId);
        }))
            _pendingThemeKeySound = null;
    }

    private void ThemeCombo_DropDownOpened(object? sender, object args)
    {
        bool suppressOpenSound = ReferenceEquals(sender, RepositoryPicker) && _suppressNextRepositoryPickerOpenSound;
        if (suppressOpenSound)
            _suppressNextRepositoryPickerOpenSound = false;
        else
            PlayThemeSound("selected");

        // Native drop-downs route keys through the popup tree, not always through Root.
        if (sender is ComboBox { XamlRoot: { } xamlRoot })
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
                if (popup.Child is { } child)
                    AttachThemeSoundKeyScope(child);
    }

    private void ThemeSound_Click(object sender, RoutedEventArgs args)
    {
        PlayThemeSound("selected");
    }

    private void SuppressNextRepositoryPickerOpenSound() =>
        _suppressNextRepositoryPickerOpenSound = true;

    private void ThemeSlider_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not Slider { IsEnabled: true } slider)
            return;
        var point = args.GetCurrentPoint(slider);
        if (point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.LeftButtonReleased)
            PlayThemeSound("progress");
    }

    private void ThemeSound_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Control control)
            _themePointerTargets.Add(control);
    }

    private void ThemeSound_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Control control)
            _themePointerTargets.Remove(control);
    }

    private void TrackThemeSoundPointer(Control control)
    {
        control.PointerEntered -= ThemeSound_PointerEntered;
        control.PointerEntered += ThemeSound_PointerEntered;
        control.PointerExited -= ThemeSound_PointerExited;
        control.PointerExited += ThemeSound_PointerExited;
    }

    private void AttachThemeSoundHandlers()
    {
        foreach (var control in FindThemeSoundTargets(Root))
        {
            switch (control)
            {
                case ButtonBase button:
                    string automationId = AutomationProperties.GetAutomationId(button);
                    button.Click -= ThemeSound_Click;
                    if (!ReferenceEquals(button, LaunchButton) &&
                        automationId != "SettingsBackButton" && button.Name != "BackButton")
                    {
                        button.Click += ThemeSound_Click;
                    }
                    break;
                case ComboBox combo:
                    combo.DropDownOpened -= ThemeCombo_DropDownOpened;
                    combo.DropDownOpened += ThemeCombo_DropDownOpened;
                    break;
                case Slider slider:
                    // The thumb/track can mark release handled before the slider sees it.
                    var release = _themeSliderReleaseHandler ??= ThemeSlider_PointerReleased;
                    slider.RemoveHandler(UIElement.PointerReleasedEvent, release);
                    slider.AddHandler(UIElement.PointerReleasedEvent, release, handledEventsToo: true);
                    break;
                case ToggleSwitch toggle:
                    toggle.Toggled -= ThemeToggle_Toggled;
                    toggle.Toggled += ThemeToggle_Toggled;
                    TrackThemeSoundPointer(toggle);
                    break;
            }
        }
    }

    private static IEnumerable<Control> FindThemeSoundTargets(DependencyObject root)
    {
        var visited = new HashSet<DependencyObject>();
        return Visit(root);

        IEnumerable<Control> Visit(DependencyObject element)
        {
            if (!visited.Add(element))
                yield break;
            if (element is Control control)
                yield return control;

            var content = element is UserControl pane ? pane.Content : (element as ContentControl)?.Content;
            if (content is UIElement child)
                foreach (var target in Visit(child))
                    yield return target;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
                foreach (var target in Visit(VisualTreeHelper.GetChild(element, index)))
                    yield return target;
        }
    }

    private void ThemeToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleSwitch { IsEnabled: true } toggle &&
            (toggle.FocusState != FocusState.Unfocused || _themePointerTargets.Contains(toggle)))
            PlayThemeSound("toggle");
    }

    private void PlayThemeSound(string actionId)
    {
        _pendingThemeKeySound = null;
        if (!_closed && _appearance.SelectedKeySoundProfileId is { } profileId)
        {
            _themeSoundPlayer.Play(FindThemeSoundPack(profileId), profileId, actionId);
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        for (var current = start; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is T match)
                return match;
        return null;
    }

    private async Task ReturnFromLaunchLoadingAsync()
    {
        if (_inlineLaunchLoading)
        {
            _inlineLaunchLoading = false;
            SetLaunchButtonState(starting: false);
            if (!PreferencesPane.IsOpen)
                LaunchButton.Focus(FocusState.Programmatic);
            return;
        }
        if (!_launchLoadingScreenOpen || _returningFromLaunchLoading)
            return;

        _returningFromLaunchLoading = true;
        _themePreviewCancellation?.Cancel();
        _themePreviewCancellation?.Dispose();
        _themePreviewCancellation = null;
        await ThemePlayback.HideAsync();
        _launchLoadingScreenOpen = false;
        _returningFromLaunchLoading = false;
        ApplySettingsRail();
        if (_closed)
            return;
        SetLaunchButtonState(starting: false);
        if (!PreferencesPane.IsOpen)
        {
            SetMainInteractive(true);
            LaunchButton.Focus(FocusState.Programmatic);
        }
    }
    private async Task PlayStartupThemeIntroAsync()
    {
        if (_closed || _hasProtocolActivation || PreferencesPane.IsOpen || !_appearance.UseLauncherIntro ||
            _activeThemePack is not { } theme ||
            (theme.LauncherIntroFrames.Count == 0 && theme.LauncherIntroVideo is null && !theme.SupportsLayeredScenePlayback))
            return;

        SetMainInteractive(false);
        try
        {
            await ThemePlayback.PlayLauncherIntroAsync(theme, _text.Get, _reduceMotion);
        }
        finally
        {
            if (!_closed && !_hasProtocolActivation && !PreferencesPane.IsOpen && !_launchLoadingScreenOpen)
            {
                SetMainInteractive(true);
                LaunchButton.Focus(FocusState.Programmatic);
            }
        }
    }
}
