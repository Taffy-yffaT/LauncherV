using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane : UserControl
{
    private bool _highContrast;
    private bool _accountPreferencesReady;
    private bool _accountPreferenceBusy;
    private bool _accountPreferenceLoadPending;
    private readonly Button[] _categories;
    private readonly Border[] _categoryMarkers;
    private readonly Control[] _appearanceFields;
    private readonly Border[] _appearanceCards;
    private Control? _returnFocus;
    private Func<string, string> _text = static key => key;
    private LauncherText? _launcherText;
    private bool _reduceMotion;
    private bool _isOpen;
    private bool _isClosing;
    private bool _pageTransitioning;
    private bool _focusDetailAfterTransition;
    private bool _appearanceReady;
    private int _animationGeneration;
    private int _selectedIndex = -1;
    private int _lastCategoryIndex;
    private Storyboard? _activeStoryboard;
    private Storyboard? _pageStoryboard;
    private Storyboard? _appearanceStoryboard;
    private Storyboard? _scaleFieldStoryboard;
    private Storyboard? _updatesStoryboard;
    private Storyboard? _aboutStoryboard;
    private Storyboard? _accountStoryboard;
    private Storyboard? _emptyStoryboard;
    private Storyboard? _selectionStoryboard;
    private bool _scaleFieldShown;
    private string? _nickname;
    private string? _username;
    private string? _uid;
    private ImageSource? _avatar;
    private string? _statusKey;
    private bool _pending;
    private bool _authorizationPageReady;
    private bool _updateStateSet;
    private bool _updateSourceConfigured;
    private string _updateStatus = string.Empty;
    private string? _availableVersion;
    private bool _updateWorking;
    private double? _updateProgress;
    private bool _canInstallUpdate;
    private LauncherAppearanceSettings _appearance = LauncherAppearanceSettings.Defaults;
    private LauncherAccountPreferencesResponse? _accountPreferences;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _sliderRepeatTimer;

    public ImageSource? AccountAvatarSource => _avatar;
    public string AccountNickname => _nickname ?? string.Empty;
    public string AccountInitials => string.IsNullOrWhiteSpace(_nickname) ? string.Empty : _nickname.Trim()[..1];

    public SettingsPane()
    {
        InitializeComponent();
        DashboardCardsSettingsControl.OptionsChanged += (_, args) => DashboardCardsChanged?.Invoke(this, args);
        // Order mirrors the visual order in SettingsPane.xaml, grouped as
        // basics / game / deploy / look.
        _categories = [GeneralButton, AccountButton, ConnectionButton,
            RepositoriesButton, GameDirectoryButton, LaunchParamsButton, SavesButton, PrecompileButton,
            UpdatesButton, SourceBuildButton, CloudSourcesButton,
            PersonalizationButton, AboutButton];
        _categoryMarkers = [GeneralMarker, AccountMarker, ConnectionMarker,
            RepositoriesMarker, GameDirectoryMarker, LaunchParamsMarker, SavesMarker, PrecompileMarker,
            UpdatesMarker, SourceBuildMarker, CloudSourcesMarker,
            PersonalizationMarker, AboutMarker];
        foreach (var button in _categories)
        {
            if (button.Content is Grid { Children: { Count: > 2 } } item && item.Children[2] is TextBlock label)
            {
                item.ColumnSpacing = 6;
                label.FontSize = 12;
            }
        }
        _appearanceFields = [ThemeComboBox, WindowStyleComboBox, AccountStyleComboBox, LauncherAccentComboBox, ActiveThemePackComboBox, ThemeIntroToggle, ThemeColorOverrideToggle, ThemeLoadingToggle, ThemePackInstallButton,
            ThemePackPreviewIntroButton, ThemePackPreviewLoadingButton, ThemePackRemoveButton, ThemeStatusBarScaleSlider, ThemeKeySoundComboBox,
            MaterialComboBox, UiScaleModeComboBox, UiScaleNumberBox, WindowRatioComboBox, SettingsRailToggle, RailGeneralCheckBox, RailAccountCheckBox,
            RailConnectionCheckBox, RailRepositoryCheckBox, RailGameDirectoryCheckBox, RailLaunchParamsCheckBox,
            RailSavesCheckBox, RailPrecompileCheckBox, RailPersonalizationCheckBox, RailUpdatesCheckBox,
            RailSourceBuildCheckBox, RailCloudSourcesCheckBox, RailAboutCheckBox,
            WallpaperEnableToggle, WallpaperSourceComboBox, WallpaperPickButton, WallpaperClearButton, WallpaperDimSlider,
            WallpaperBlurSlider, WallpaperEngineComboBox, WallpaperEngineRefreshButton, WallpaperEnginePlayButton];
        _appearanceCards = [ThemeCard, WindowStyleCard, AccountStyleCard, LauncherAccentCard, ThemePacksCard, ThemeSoundCard, WallpaperCard, MaterialCard, ScaleCard, WindowRatioCard, SettingsRailCard];
        _sliderRepeatTimer = DispatcherQueue.CreateTimer();
        _sliderRepeatTimer.Interval = TimeSpan.FromMilliseconds(50);
        _sliderRepeatTimer.Tick += (_, _) =>
        {
            if (_isOpen && !_isClosing && _selectedIndex == Array.IndexOf(_categories, PersonalizationButton) &&
                XamlRoot is { } root && ReferenceEquals(FindAppearanceField(FocusManager.GetFocusedElement(root)), ThemeStatusBarScaleSlider))
                SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
            else
                StopSliderRepeatSound();
        };
        ThemeStatusBarScaleSlider.LostFocus += (_, _) => StopSliderRepeatSound();
        UiScaleNumberBox.Minimum = LauncherAppearanceSettings.MinimumUiScale;
        UiScaleNumberBox.Maximum = LauncherAppearanceSettings.MaximumUiScale;
        SetCategoryText();
        UpdateAppearanceLabels();
        UpdateAppearanceControls();
        UpdateResponsiveLayout();
        UpdateCurrentVersionValue.Text = LauncherBuildInfo.Version;
        AboutVersionValue.Text = LauncherBuildInfo.DisplayVersion;
        SidebarVersionValue.Text = "v" + LauncherBuildInfo.DisplayVersion;
    }

    public event EventHandler? Dismissed;
    internal event EventHandler? Opened;
    internal event EventHandler? BackNavigationRequested;
    internal event EventHandler? KeyboardCategorySoundRequested;
    internal event EventHandler? SliderProgressSoundRequested;
    public event EventHandler? AccountActionRequested;
    public event EventHandler? AccountPreferencesLoadRequested;
    public event EventHandler? AccountPreferencesSignOutRequested;
    internal event EventHandler<LauncherAccountPreferenceSelection>? AccountPreferencesSaveRequested;
    public event EventHandler? AuthorizationPageRequested;
    public event EventHandler? UpdateCheckRequested;
    public event EventHandler? UpdateInstallRequested;
    public event EventHandler<LauncherDashboardCardsChangedEventArgs>? DashboardCardsChanged;
    internal event EventHandler<LauncherAppearanceSettings>? AppearanceChanged;
    public bool IsOpen => _isOpen;

    public void SetUpdateState(string status, string? version = null, bool isWorking = false, double? progress = null, bool canInstall = false)
    {
        _updateStatus = status ?? string.Empty;
        _updateStateSet = true;
        _updateSourceConfigured = !string.IsNullOrWhiteSpace(status) && !string.Equals(status, _text("updateSourceNotConfigured"), StringComparison.Ordinal);
        _availableVersion = string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        _updateWorking = isWorking;
        _updateProgress = progress is { } value && double.IsFinite(value) ? Math.Clamp(value, 0, 100) : null;
        _canInstallUpdate = canInstall;
        if (UpdateStatusValue is null)
            return;
        UpdateStatusValue.Text = _updateStatus;
        UpdateSourceValue.Text = _text(_updateSourceConfigured ? "updateSourceConfigured" : "updateSourceNotConfigured");
        UpdateAvailableValue.Text = _availableVersion is null ? string.Empty : string.Format(_text("updateAvailableFormat"), _availableVersion);
        UpdateAvailableValue.Visibility = _availableVersion is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateProgressRing.IsActive = _updateWorking;
        UpdateProgressRing.Visibility = _updateWorking ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgressBar.Visibility = _updateProgress is null ? Visibility.Collapsed : Visibility.Visible;
        if (_updateProgress is { } progressValue)
            UpdateProgressBar.Value = progressValue;
        InstallUpdateButton.Visibility = _canInstallUpdate ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.IsEnabled = _canInstallUpdate && !_updateWorking;
        CheckUpdatesButton.IsEnabled = !_updateWorking;
        UpdateNoteText.Text = _text("updateSafetyNote");
    }
    private LauncherDanmakuStyle? _accountDanmakuStyle;

    internal void SetAccountDanmakuStyle(LauncherDanmakuStyle? style)
    {
        _accountDanmakuStyle = style;
        UpdateAccountDanmakuStyle();
    }

    internal void ApplyAppearance(LauncherAppearanceSettings settings, LauncherPalette palette, LauncherText text,
        bool highContrast, bool signedIn, LauncherDanmakuStyle? style)
    {
        _appearance = settings;
        _highContrast = highContrast;
        _text = text.Get;
        _launcherText = text;
        ConnectionSettingsControl.ApplyLocalization(text);
        GameDirectoryControl.ApplyLocalization(text);
        LaunchParamsControl.ApplyLocalization(text);
        PrecompileControl.ApplyLocalization(text);
        SourceBuildControl.ApplyLocalization(text);
        CloudSourcesControl.ApplyLocalization(text);
        ApplyPortUpdateLocalization();
        ApplyWallpaperThemeLocalization();
        SyncWallpaperThemeToggle();
        SetPaletteResources(palette, highContrast);
        ApplyConnectionPalette();
        ApplyPortUpdatePalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        GameDirectoryControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        LaunchParamsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        PrecompileControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        SourceBuildControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        CloudSourcesControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        RepositorySettingsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TitleBrush"], (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        DashboardCardsSettingsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TitleBrush"], (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        SetCornerRadius(settings.WindowStyle == AppearanceWindowStyle.Windows11 ? 8 : 0);
        Color backdropTint = palette.Background;
        Color paneTint = palette.Surface;
        BackdropAcrylic.TintColor = backdropTint;
        BackdropAcrylic.TintOpacity = highContrast ? 1 : palette.IsDark ? 0.58 : 0.46;
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.62 : 0.78;
        BackdropAcrylic.FallbackColor = highContrast ? palette.Background : LauncherPalette.Mix(palette.Background, palette.Surface, 0.34);
        PaneAcrylic.TintColor = paneTint;
        PaneAcrylic.TintOpacity = highContrast ? 1 : palette.IsDark ? 0.78 : 0.74;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.76 : 0.92;
        PaneAcrylic.FallbackColor = highContrast ? palette.Surface : LauncherPalette.Mix(palette.Surface, palette.Background, 0.08);
        Backdrop.Background = highContrast ? Brush(palette.Background) : BackdropAcrylic;
        NavigationSurface.Background = highContrast ? Brush(palette.Surface) : PaneAcrylic;
        PaneSurface.BorderBrush = (Brush)Resources["LineBrush"];
        SetCategoryText();
        UpdateAppearanceLabels();
        UpdateAppearanceControls();
        LimitedStyleLabel.Text = _text("styleLimited");
        LimitedStyleLabel.Visibility = style?.Limited == true ? Visibility.Visible : Visibility.Collapsed;
        AccountStyleSwatch.Fill = style is { } accountStyle && LauncherPalette.TryParseColor(accountStyle.Accent, out var accountAccent)
            ? Brush(accountAccent) : Brush(palette.Accent);
        RefreshWallpaper();
        LauncherAccentSwatch.Fill = Brush(palette.Accent);
        AccountStyleSwatch.Visibility = style is null ? Visibility.Collapsed : Visibility.Visible;
        _accountDanmakuStyle = style;
        UpdateAccountDanmakuStyle();
    }

    internal void SetAppearanceSaveFailed(bool failed)
    {
        AppearanceSaveStatus.Text = _text("appearanceSaveUnavailable");
        _saveStatusStoryboard?.Stop();
        _saveStatusStoryboard = null;
        if (_reduceMotion)
        {
            AppearanceSaveStatus.Opacity = failed ? 1 : 0;
            AppearanceSaveStatus.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (failed)
            AppearanceSaveStatus.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation { To = failed ? 1 : 0, Duration = TimeSpan.FromMilliseconds(failed ? 220 : 140), EasingFunction = new CubicEase { EasingMode = failed ? EasingMode.EaseOut : EasingMode.EaseIn }, EnableDependentAnimation = true };
        Storyboard.SetTarget(animation, AppearanceSaveStatus);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_saveStatusStoryboard, storyboard))
                return;
            _saveStatusStoryboard = null;
            if (!failed)
                AppearanceSaveStatus.Visibility = Visibility.Collapsed;
            storyboard.Stop();
        };
        _saveStatusStoryboard = storyboard;
        storyboard.Begin();
    }

    private Storyboard? _saveStatusStoryboard;

    internal void SetAccountDetails(string? nickname, string? username, string? uid, ImageSource? avatar, bool pending, bool canEditPreferences, string? statusKey)
    {
        var previousNickname = _nickname;
        _nickname = Clean(nickname); _username = Clean(username); _uid = Clean(uid); _avatar = avatar;
        if (previousNickname is not null && _nickname is null) AccountPreferencesSignOutRequested?.Invoke(this, EventArgs.Empty);
        _pending = pending; _statusKey = Clean(statusKey); RefreshAccountContent();
        if (canEditPreferences && _nickname is not null && !_accountPreferencesReady && !_accountPreferenceLoadPending)
        {
            _accountPreferenceLoadPending = true;
            AccountPreferencesLoadRequested?.Invoke(this, EventArgs.Empty);
        }
        if (_nickname is null)
        {
            _accountPreferences = null;
            _accountPreferencesReady = _accountPreferenceLoadPending = _accountPreferenceBusy = false;
            AccountPreferencesCard.Visibility = AccountBundlesSection.Visibility = Visibility.Collapsed;
            AccountBundleItems.ItemsSource = null;
            AccountTitleListView.ItemsSource = null;
            UpdateAccountDanmakuStyle();
        }
    }

    internal void SetWornRankBadges(LauncherRankBadgeData[] badges)
    {
        AccountRankBadges.ItemsSource = badges;
        AccountRankBadges.Visibility = badges.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RankValue.Visibility = badges.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetAccountPreferences(LauncherAccountPreferencesResponse? result, string? status = null)
    {
        if (result is not null)
        {
            _accountPreferences = result;
            var bundles = (result.Bundles ?? Array.Empty<string>()).Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Bundle(id)!))).ToArray();
            AccountBundleItems.ItemsSource = bundles;
            AccountBundlesLabel.Text = _text("accountBundlesHeading");
            AccountBundlesEmptyText.Text = _text("accountBundlesEmpty");
            AccountBundleItems.Visibility = bundles.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            AccountBundlesEmptyText.Visibility = bundles.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            AccountBundlesSection.Visibility = result.Bundles is null ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(AccountBundleItems, AccountBundlesLabel.Text);
            _accountPreferencesReady = false;
            AccountColorComboBox.ItemsSource = result.Colors.Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Color(id)))).ToArray();
            AccountTitleModeComboBox.ItemsSource = new[]
            {
                new LauncherPreferenceOption("auto", _text("accountPreferenceAuto")),
                new LauncherPreferenceOption("none", _text("accountPreferenceNone")),
                new LauncherPreferenceOption("custom", _text("accountPreferenceCustom")),
            };
            var titleOptions = LauncherRankBadgeData.Create(result.RankTags, _text, result.Preferences.Color, _highContrast, _reduceMotion);
            AccountTitleListView.ItemsSource = titleOptions;
            AccountColorComboBox.SelectedValue = result.Preferences.Color;
            string mode = result.Preferences.RankTags is null ? "auto" : result.Preferences.RankTags.Length == 0 ? "none" : "custom";
            AccountTitleModeComboBox.SelectedValue = mode;
            AccountTitleListView.SelectedItems.Clear();
            if (result.Preferences.RankTags is { Length: > 0 } selectedRanks)
                foreach (var option in titleOptions.Where(option => selectedRanks.Contains(option.Id, StringComparer.Ordinal)))
                    AccountTitleListView.SelectedItems.Add(option);
            AccountTitleListView.IsEnabled = mode == "custom";
            AccountTitleListView.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(AccountColorComboBox, AccountColorLabel.Text);
            AutomationProperties.SetName(AccountTitleModeComboBox, AccountTitleLabel.Text);
            _accountPreferencesReady = true;
            UpdateAccountDanmakuStyle();
            AccountPreferencesCard.Visibility = Visibility.Visible;
        }
        else
        {
            _accountPreferences = null;
            AccountBundleItems.ItemsSource = Array.Empty<LauncherPreferenceOption>();
            AccountBundlesSection.Visibility = Visibility.Collapsed;
        }
        AccountPreferencesStatus.Text = status ?? string.Empty;
        _accountPreferenceLoadPending = false;
        if (result is null && status is not null) AccountPreferencesCard.Visibility = Visibility.Visible;
        _accountPreferenceBusy = false;
        AccountPreferencesSaveButton.IsEnabled = result is not null;
    }

    internal void SetAccountPreferencesSaving(bool saving, string? status = null)
    {
        _accountPreferenceBusy = saving;
        AccountPreferencesSaveButton.IsEnabled = !saving && _accountPreferencesReady;
        AccountStyleComboBox.IsEnabled = !saving && _accountPreferencesReady && _accountPreferences is not null;
        AccountPreferencesStatus.Text = status ?? string.Empty;
    }

    private void AccountPreference_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_accountPreferencesReady && !_accountPreferenceBusy) AccountPreferencesSaveButton.IsEnabled = true;
    }

    private void AccountStyleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_accountPreferencesReady || _accountPreferenceBusy || AccountStyleComboBox.SelectedValue is not string color ||
            _accountPreferences is not { } preferences || color == preferences.Preferences.Color)
            return;

        AccountPreferencesSaveRequested?.Invoke(this,
            new LauncherAccountPreferenceSelection(color, preferences.Preferences.RankTags));
    }

    private void AccountTitleMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        string? mode = AccountTitleModeComboBox.SelectedValue as string;
        bool custom = mode == "custom";
        AccountTitleListView.IsEnabled = custom;
        AccountTitleListView.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (_accountPreferencesReady && !_accountPreferenceBusy) AccountPreferencesSaveButton.IsEnabled = true;
    }

    private void AccountTitleListView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_accountPreferencesReady && !_accountPreferenceBusy && AccountTitleModeComboBox.SelectedValue as string == "custom")
            AccountPreferencesSaveButton.IsEnabled = true;
    }

    private void AccountPreferencesSaveButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_accountPreferencesReady || _accountPreferenceBusy || AccountColorComboBox.SelectedValue is not string color ||
            AccountTitleModeComboBox.SelectedValue is not string mode) return;
        string[]? tags = mode switch
        {
            "auto" => null,
            "none" => Array.Empty<string>(),
            "custom" => AccountTitleListView.SelectedItems.OfType<LauncherRankBadgeData>()
                .Select(option => option.Id).Distinct(StringComparer.Ordinal).ToArray(),
            _ => null,
        };
        AccountPreferencesSaveRequested?.Invoke(this, new LauncherAccountPreferenceSelection(color, tags));
    }

    internal void SetAuthorizationPageReady(bool ready)
    {
        _authorizationPageReady = ready;
        RefreshAccountContent();
    }

    internal void SetDismissFocus(Control focus) => _returnFocus = focus;

    public void Open(Control returnFocus, bool reduceMotion, Func<string, string> text, string? initialCategory = null)
    {
        ArgumentNullException.ThrowIfNull(returnFocus); ArgumentNullException.ThrowIfNull(text);
        _pageStoryboard?.Stop();
        _pageStoryboard = null;
        DetailPane.Opacity = 1;
        PageTranslation.X = 0;
        var wasVisible = _isOpen;
        _animationGeneration++; _returnFocus = returnFocus; _reduceMotion = reduceMotion; _text = text;
        _isClosing = false;
        _isOpen = true;
        _pageTransitioning = false;
        _selectedIndex = initialCategory is null ? -1 : Array.FindIndex(_categories, button => string.Equals(button.Tag as string, initialCategory, StringComparison.Ordinal));
        if (_selectedIndex < 0)
            _selectedIndex = -1;
        else
            _lastCategoryIndex = _selectedIndex;
        PaneHeading.Text = _text("settings");
        AutomationProperties.SetName(BackButton, _text("close"));
        SetCategoryText();
        if (!_updateStateSet)
        {
            _updateStatus = _text("updateSourceNotConfigured");
            UpdateStatusValue.Text = _updateStatus;
            UpdateSourceValue.Text = _text("updateSourceNotConfigured");
            UpdateNoteText.Text = _text("updateSafetyNote");
        }
        CategoryHeading.Text = _selectedIndex >= 0 ? _text((string)_categories[_selectedIndex].Tag) : string.Empty;
        DetailPane.Visibility = _selectedIndex >= 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
        if (!wasVisible) { Visibility = Visibility.Visible; OverlayRoot.Opacity = 0; PaneTranslation.X = -PaneWidth; }
        Animate(true, _animationGeneration);
        Opened?.Invoke(this, EventArgs.Empty);
    }

    internal Task DismissForThemePreviewAsync()
    {
        if (!_isOpen)
            return Task.CompletedTask;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? dismissed = null;
        dismissed = (_, _) =>
        {
            if (dismissed is not null)
                Dismissed -= dismissed;
            completion.TrySetResult();
        };
        Dismissed += dismissed;
        RequestDismiss();
        return completion.Task;
    }

    private void SetCategoryText()
    {
        DashboardCardsSettingsControl.ApplyLocalization(_text);
        if (_launcherText is not null)
            ConnectionSettingsControl.ApplyLocalization(_launcherText);
        RepositorySettingsControl.ApplyLocalization(_text);
        CategoryGroupBasics.Text = _text("settingsGroupBasics");
        CategoryGroupGame.Text = _text("settingsGroupGame");
        CategoryGroupDeploy.Text = _text("settingsGroupDeploy");
        CategoryGroupLook.Text = _text("settingsGroupLook");
        for (var i = 0; i < _categories.Length; i++)
        {
            var label = _text((string)_categories[i].Tag);
            if (_categories[i].Content is Grid item && item.Children.Count > 2 && item.Children[2] is TextBlock textBlock)
                textBlock.Text = label;
            AutomationProperties.SetName(_categories[i], label);
        }
        AutomationProperties.SetName(BackButton, _text(_selectedIndex < 0 ? "close" : "back"));
        if (_selectedIndex >= 0)
            CategoryHeading.Text = _text((string)_categories[_selectedIndex].Tag);
        UsernameLabel.Text = _text("accountUsername"); UidLabel.Text = _text("accountUid"); RankLabel.Text = _text("accountRank");
        AccountDanmakuStyleLabel.Text = _text("accountDanmakuStyle");
        OpenAuthorizationText.Text = _text("accountOpenPage");
        AuthorizationPageHint.Text = _text("accountOpenHint");
        AutomationProperties.SetName(OpenAuthorizationButton, OpenAuthorizationText.Text);
        UpdateCurrentVersionLabel.Text = _text("updateCurrentVersion");
        AboutVersionLabel.Text = _text("aboutVersion");
        SettingsRailLabel.Text = _text("settingsRailLabel");
        SettingsRailDescription.Text = _text("settingsRailDescription");
        SettingsRailPagesHeading.Text = _text("settingsRailPages");
        RailGeneralCheckBox.Content = _text("general");
        RailAccountCheckBox.Content = _text("account");
        RailConnectionCheckBox.Content = _text("connection");
        RailRepositoryCheckBox.Content = _text("repositorySection");
        RailGameDirectoryCheckBox.Content = _text("gameDirectory");
        RailLaunchParamsCheckBox.Content = _text("launchParams");
        RailSavesCheckBox.Content = _text("savesSection");
        RailPrecompileCheckBox.Content = _text("precompile");
        RailPersonalizationCheckBox.Content = _text("personalization");
        RailUpdatesCheckBox.Content = _text("updates");
        RailSourceBuildCheckBox.Content = _text("sourceBuild");
        RailCloudSourcesCheckBox.Content = _text("cloudSources");
        RailAboutCheckBox.Content = _text("about");
        AutomationProperties.SetName(SettingsRailToggle, _text("settingsRailToggle"));
        foreach (var pageCheckBox in SettingsRailPageCheckBoxes())
            AutomationProperties.SetName(pageCheckBox, pageCheckBox.Content?.ToString() ?? string.Empty);
        AboutVersionValue.Text = LauncherBuildInfo.DisplayVersion;
        UpdateSourceLabel.Text = _text("updateSource");
        UpdateSourceValue.Text = _text(_updateSourceConfigured ? "updateSourceConfigured" : "updateSourceNotConfigured");
        UpdateStatusLabel.Text = _text("updateStatus");
        CheckUpdatesButton.Content = _text("updateCheck");
        InstallUpdateButton.Content = _text("updateInstall");
        UpdateNoteText.Text = _text("updateSafetyNote");
        UpdateStatusValue.Text = _updateStatus;
        UpdateAvailableValue.Text = _availableVersion is null ? string.Empty : string.Format(_text("updateAvailableFormat"), _availableVersion);
        RefreshAccountContent();
    }

    private void UpdateAccountDanmakuStyle()
    {
        if (AccountStyleComboBox is null)
            return;

        AccountDanmakuStyleLimited.Text = _text("styleLimited");
        AccountDanmakuStyleLimited.Visibility = _accountDanmakuStyle?.Limited == true ? Visibility.Visible : Visibility.Collapsed;
        AccountDanmakuStyleSwatch.Fill = _accountDanmakuStyle is { } style && LauncherPalette.TryParseColor(style.Accent, out var color)
            ? Brush(color) : (Brush)Resources["CardBrush"];
        AccountDanmakuStyleSwatch.Visibility = _accountDanmakuStyle is null ? Visibility.Collapsed : Visibility.Visible;
        LauncherPreferenceOption[] options = _accountPreferences is { } preferences
            ? preferences.Colors.Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Color(id)))).ToArray()
            : _accountDanmakuStyle is { LabelKey: { } labelKey } current
                ? [new LauncherPreferenceOption(current.Id, _text(labelKey))]
                : [new LauncherPreferenceOption(string.Empty, _text(_nickname is null ? "styleSignIn" : "styleUnavailable"))];
        AccountStyleComboBox.ItemsSource = options;
        string? selectedId = _accountPreferences?.Preferences.Color ?? _accountDanmakuStyle?.Id;
        AccountStyleComboBox.SelectedValue = options.Any(option => option.Id == selectedId) ? selectedId : options[0].Id;
        AccountStyleComboBox.IsEnabled = _accountPreferencesReady && !_accountPreferenceBusy && _accountPreferences is not null;
        AutomationProperties.SetName(AccountStyleComboBox, AccountStyleLabel.Text);
    }

    private void UpdateAppearanceLabels()
    {
        ThemeLabel.Text = _text("appearanceTheme");
        WindowStyleLabel.Text = _text("appearanceWindowStyle");
        AccountStyleLabel.Text = _text("appearanceAccountThemeColor");
        LauncherAccentLabel.Text = _text("launcherAccentLabel");
        LauncherAccentDescription.Text = _text("launcherAccentDescription");
        MaterialLabel.Text = _text("appearanceMaterial");
        ScaleLabel.Text = _text("appearanceScale");
        WindowRatioLabel.Text = _text("appearanceWindowRatio");
        ApplyWallpaperLabels();
        AutomationProperties.SetLabeledBy(ThemeComboBox, ThemeLabel);
        AutomationProperties.SetLabeledBy(WindowStyleComboBox, WindowStyleLabel);
        AutomationProperties.SetLabeledBy(AccountStyleComboBox, AccountStyleLabel);
        AutomationProperties.SetLabeledBy(LauncherAccentComboBox, LauncherAccentLabel);
        AutomationProperties.SetLabeledBy(MaterialComboBox, MaterialLabel);
        AutomationProperties.SetLabeledBy(UiScaleModeComboBox, ScaleLabel);
        AutomationProperties.SetName(UiScaleNumberBox, _text("appearanceScalePercent"));
        AutomationProperties.SetLabeledBy(WindowRatioComboBox, WindowRatioLabel);
        SetItemText(ThemeComboBox, ["appearanceLight", "appearanceDark", "appearanceSystem"]);
        SetItemText(LauncherAccentComboBox, ["launcherAccentFollowCurrent", "launcherAccentDefault", "launcherAccentMint",
            "launcherAccentSky", "launcherAccentRose", "launcherAccentLemon", "launcherAccentStarScout", "launcherAccentOwnerRed",
            "launcherAccentAdminTeal", "launcherAccentModeratorTeal", "launcherAccentHatsuneGreen", "launcherAccentGold",
            "launcherAccentOrange", "launcherAccentKotoriRed", "launcherAccentViceCityPink"]);
        SetItemText(WindowStyleComboBox, ["appearanceWindowStyle", "appearanceWindowStyle"], ["Windows 10", "Windows 11"]);
        SetItemText(MaterialComboBox, ["appearanceMica", "appearanceMicaAlt", "appearanceAcrylicThin", "appearanceAcrylicBase", "appearanceSolid"]);
        SetItemText(UiScaleModeComboBox, ["appearanceSystem", "appearanceAdaptive", "appearanceCustom"]);
        ApplyThemePackLabels();
    }

    private CheckBox[] SettingsRailPageCheckBoxes() => [RailGeneralCheckBox, RailAccountCheckBox, RailConnectionCheckBox,
        RailRepositoryCheckBox, RailGameDirectoryCheckBox, RailLaunchParamsCheckBox, RailSavesCheckBox,
        RailPrecompileCheckBox, RailPersonalizationCheckBox, RailUpdatesCheckBox, RailSourceBuildCheckBox,
        RailCloudSourcesCheckBox, RailAboutCheckBox];

    private void SettingsRailToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_appearanceReady)
            Commit(_appearance with { EnableSettingsRail = SettingsRailToggle.IsOn });
    }

    private void SettingsRailPage_Changed(object sender, RoutedEventArgs args)
    {
        if (!_appearanceReady)
            return;

        string[] pages = SettingsRailPageCheckBoxes()
            .Where(checkBox => checkBox.IsChecked == true && checkBox.Tag is string)
            .Select(checkBox => (string)checkBox.Tag!)
            .ToArray();
        if (_appearance.PinnedSettingsPages.SequenceEqual(pages, StringComparer.Ordinal))
            return;
        Commit(_appearance with { PinnedSettingsPages = pages });
    }

    private void SetItemText(ComboBox comboBox, string[] keys, string[]? fallback = null)
    {
        for (var i = 0; i < comboBox.Items.Count && i < keys.Length; i++)
            if (comboBox.Items[i] is ComboBoxItem item) item.Content = fallback is not null && i < fallback.Length ? fallback[i] : _text(keys[i]);
    }

    private void UpdateAppearanceControls()
    {
        _appearanceReady = false;
        ThemeComboBox.SelectedIndex = _appearance.Theme switch { AppearanceTheme.Light => 0, AppearanceTheme.Dark => 1, _ => 2 };
        WindowStyleComboBox.SelectedIndex = _appearance.WindowStyle == AppearanceWindowStyle.Windows10 ? 0 : 1;
        string selectedAccentId = _appearance.LauncherAccentId ?? string.Empty;
        LauncherAccentComboBox.SelectedIndex = 0;
        for (int i = 0; i < LauncherAccentComboBox.Items.Count; i++)
            if (LauncherAccentComboBox.Items[i] is ComboBoxItem item && (item.Tag as string ?? string.Empty) == selectedAccentId)
            {
                LauncherAccentComboBox.SelectedIndex = i;
                break;
            }
        MaterialComboBox.SelectedIndex = _appearance.Material switch { AppearanceMaterial.Mica => 0, AppearanceMaterial.MicaAlt => 1, AppearanceMaterial.AcrylicThin => 2, AppearanceMaterial.AcrylicBase => 3, _ => 4 };
        WindowRatioComboBox.SelectedIndex = _appearance.WindowRatio == AppearanceAspectRatio.Ratio16x10 ? 1 : 0;
        SettingsRailToggle.IsOn = _appearance.EnableSettingsRail;
        var pinned = _appearance.PinnedSettingsPages.ToHashSet(StringComparer.Ordinal);
        foreach (var pageCheckBox in SettingsRailPageCheckBoxes())
            pageCheckBox.IsChecked = pageCheckBox.Tag is string page && pinned.Contains(page);
        UiScaleModeComboBox.SelectedIndex = _appearance.ScaleMode switch
        {
            AppearanceScaleMode.Adaptive => 1,
            AppearanceScaleMode.Custom => 2,
            _ => 0
        };
        if (_appearance.UiScale is int scale && UiScaleNumberBox.Value != scale)
            UiScaleNumberBox.Value = scale;
        SetScaleFieldVisibility(_appearance.ScaleMode == AppearanceScaleMode.Custom);
        _appearanceReady = true;
        UpdateThemePackControls();
    }

    private void SetPaletteResources(LauncherPalette palette, bool highContrast)
    {
        Color panel = palette.Surface;
        Color elevated = highContrast ? palette.Surface : LauncherPalette.Mix(palette.Surface, palette.Background, palette.IsDark ? 0.16 : 0.045);
        Color secondary = palette.Background;
        Color text = palette.Text;
        Color muted = palette.Muted;
        Color line = palette.Line;
        Color accentSoft = palette.AccentSoft;
        SetBrush("SurfaceBrush", panel);
        SetBrush("SecondaryNavigationBrush", secondary);
        SetBrush("CardBrush", elevated);
        SetBrush("TitleBrush", text);
        SetBrush("TextBrush", text);
        SetBrush("MutedBrush", muted);
        SetBrush("LineBrush", line);
        SetBrush("AccentBrush", palette.Accent);
        // Templates retain these brush instances, including when the page is already open.
        // In high contrast the palette provides the system highlight and highlight text.
        var detail = ContentArea.Resources;
        SetDetailBrush("DetailAccent", palette.Accent);
        SetDetailBrush("DetailAccentHover", highContrast ? palette.Accent : LauncherPalette.Mix(palette.Accent, elevated, 0.10));
        SetDetailBrush("DetailAccentPressed", highContrast ? palette.Accent : LauncherPalette.Mix(palette.Accent, elevated, 0.20));
        SetDetailBrush("DetailOnAccent", palette.AccentText);
        void SetDetailBrush(string key, Color color)
        {
            if (detail[key] is SolidColorBrush brush && brush.Color != color)
                brush.Color = color;
        }
        SetBrush("AccentStrongBrush", palette.AccentStrong);
        SetBrush("AccentSoftBrush", accentSoft);
        SetBrush("OnAccentSoftBrush", palette.OnAccentSoft);
        SetBrush("CategoryButtonBrush", default);
        SetBrush("SelectedCategoryBrush", accentSoft);
        SetBrush("CategoryTextBrush", muted);
        SetBrush("SelectedCategoryTextBrush", highContrast ? palette.OnAccentSoft : text);
        SetBrush("CategoryMarkerBrush", palette.AccentStrong);
    }
    private void SetBrush(string key, Color color) { if (Resources[key] is SolidColorBrush brush) brush.Color = color; }
    private static SolidColorBrush Brush(Color color) => new(color);
    private void SetCornerRadius(double radius)
    {
        if (ThemeCard.CornerRadius.TopLeft == radius && SettingsRailCard.CornerRadius.TopLeft == radius && AccountDetails.CornerRadius.TopLeft == radius && AccountPreferencesCard.CornerRadius.TopLeft == radius &&
            BackButton.CornerRadius.TopLeft == radius / 2)
            return;

        var surface = new CornerRadius(radius);
        var control = new CornerRadius(radius / 2);
        foreach (var button in _categories)
            button.CornerRadius = control;
        foreach (var field in _appearanceFields)
            field.CornerRadius = control;
        AccountColorComboBox.CornerRadius = AccountTitleModeComboBox.CornerRadius = control;
        foreach (var card in _appearanceCards)
            card.CornerRadius = surface;
        AccountDetails.CornerRadius = AccountPreferencesCard.CornerRadius = surface;
        BackButton.CornerRadius = AccountActionButton.CornerRadius = control;
        HeadingAccent.CornerRadius = new CornerRadius(radius == 0 ? 0 : 2);
    }

    private void SetScaleFieldVisibility(bool show)
    {
        if (_scaleFieldShown == show)
            return;

        _scaleFieldShown = show;
        UiScaleNumberBox.IsEnabled = show;
        double from = ScaleValuePanel.Visibility == Visibility.Visible ? ScaleValuePanel.Opacity : 0;
        _scaleFieldStoryboard?.Stop();
        _scaleFieldStoryboard = null;
        if (_reduceMotion || !_isOpen)
        {
            ScaleValuePanel.Opacity = show ? 1 : 0;
            ScaleValuePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (show)
            ScaleValuePanel.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation
        {
            From = from, To = show ? 1 : 0, Duration = TimeSpan.FromMilliseconds(160),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(animation, ScaleValuePanel);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_scaleFieldStoryboard, storyboard))
                return;
            _scaleFieldStoryboard = null;
            ScaleValuePanel.Opacity = show ? 1 : 0;
            ScaleValuePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            storyboard.Stop();
        };
        _scaleFieldStoryboard = storyboard;
        storyboard.Begin();
    }

    private void UpdateResponsiveLayout()
    {
        if (ActualWidth <= 0)
            return;

        bool navigationOnly = _selectedIndex < 0;
        double availableWidth = Math.Max(0, ActualWidth);
        // Choose the navigation width from the window, never from whether a detail is open.
        double navigationWidth = Math.Min(availableWidth, Math.Clamp(availableWidth - 300, 176, NavigationPaneWidth));
        double width = navigationOnly ? navigationWidth : availableWidth;
        PaneSurface.MaxWidth = availableWidth;
        PaneSurface.Width = width;
        NavigationColumn.Width = new GridLength(Math.Max(0, navigationWidth - 1));
        PaneTranslation.X = Math.Clamp(PaneTranslation.X, -width, 0);
        bool shortPane = ActualHeight is > 0 and < 445;
        double detailWidth = Math.Max(0, width - navigationWidth - ContentArea.Margin.Left - ContentArea.Margin.Right);
        bool stackCards = !navigationOnly && detailWidth < 450;
        PaneHeader.Margin = new Thickness(22, 18, 20, shortPane ? 7 : 14);
        PersonalizationContent.Spacing = shortPane ? 10 : 14;
        foreach (var card in _appearanceCards)
        {
            card.Padding = shortPane ? new Thickness(16, 9, 16, 9) : new Thickness(16, 13, 16, 13);
            card.MinHeight = shortPane ? 56 : 64;
            if (card.Child is not Grid row)
                continue;
            row.ColumnDefinitions[1].Width = new GridLength(stackCards ? 0 : detailWidth < 540 ? 132 : 168);
            row.ColumnSpacing = stackCards ? 0 : 12;
            row.RowSpacing = stackCards ? 5 : 0;
            if (row.Children[0] is FrameworkElement label && row.Children[1] is FrameworkElement field)
            {
                Grid.SetColumnSpan(label, stackCards ? 2 : 1);
                Grid.SetColumn(field, stackCards ? 0 : 1);
                Grid.SetColumnSpan(field, stackCards ? 2 : 1);
                Grid.SetRow(field, stackCards ? 1 : 0);
            }
        }
        Grid.SetColumn(ScaleValuePanel, stackCards ? 0 : 1);
        Grid.SetColumnSpan(ScaleValuePanel, stackCards ? 2 : 1);
        Grid.SetRow(ScaleValuePanel, stackCards ? 2 : 1);
    }
    private void Pane_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateResponsiveLayout();
    private void DetailPane_SizeChanged(object sender, SizeChangedEventArgs args) =>
        DetailPaneClip.Rect = new Windows.Foundation.Rect(0, 0, args.NewSize.Width, args.NewSize.Height);

    private void CategoryButton_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button button)
            OpenCategoryPage(Array.IndexOf(_categories, button));
    }
    private void SelectCategory(int index)
    {
        if (index < 0 || index >= _categories.Length)
            return;

        if (_selectedIndex < 0)
        {
            _lastCategoryIndex = index;
            UpdateSelectionVisuals();
        }
    }

    private void OpenCategoryPage(int index, bool focusDetail = false)
    {
        if (!_isOpen || _isClosing || _pageTransitioning || index < 0 || index >= _categories.Length)
            return;

        if (_selectedIndex == index)
        {
            if (focusDetail && FirstCategoryFocusStop(index) is { } currentFirst)
                FocusControl(currentFirst);
            return;
        }

        _selectedIndex = _lastCategoryIndex = index;
        if (focusDetail)
            KeyboardCategorySoundRequested?.Invoke(this, EventArgs.Empty);
        _focusDetailAfterTransition = focusDetail;
        CategoryHeading.Text = _text((string)_categories[index].Tag);
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
        DetailPane.Visibility = Visibility.Visible;
        AutomationProperties.SetName(BackButton, _text("back"));
        _pageTransitioning = true;
        AnimatePageTransition(show: true);

    }

    private Control? FirstCategoryFocusStop(int index) =>
        index == Array.IndexOf(_categories, PersonalizationButton) ? _appearanceFields.FirstOrDefault(control => control.IsEnabled)
            : index == Array.IndexOf(_categories, AccountButton) ? AccountPreferenceStops().FirstOrDefault() ?? AccountActionButton
            : index == Array.IndexOf(_categories, ConnectionButton) ? ConnectionFocusStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, RepositoriesButton) || index == Array.IndexOf(_categories, SavesButton)
                ? RepositorySettingsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, UpdatesButton) ? CheckUpdatesButton
                : index == Array.IndexOf(_categories, GeneralButton) ? GeneralSettingsFocusStops().FirstOrDefault() ?? BackButton
                : BackButton;

    private void ReturnToNavigation()
    {
        if (!_isOpen || _isClosing || _pageTransitioning)
            return;
        if (_selectedIndex < 0)
        {
            RequestDismiss();
            return;
        }

        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        ReturnToNavigationWithoutSound();
    }

    internal void HandleEscapeFromOutside()
    {
        if (!_isOpen || _isClosing)
            return;
        NavigateBackOrDismiss();
    }

    private void NavigateBackOrDismiss()
    {
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedIndex >= 0)
            ReturnToNavigationWithoutSound();
        else
            RequestDismiss();
    }

    internal bool HasOpenTransientPopup => _appearanceFields.OfType<ComboBox>()
        .Append(AccountColorComboBox).Append(AccountTitleModeComboBox).Append(ConnectionSettingsControl.OpenComboBox)
        .Any(combo => combo?.IsDropDownOpen == true) || RepositorySettingsControl.IsMenuOpen;

    internal bool IsFocusWithinPane(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, this))
                return true;
        return false;
    }

    private void ReturnToNavigationWithoutSound()
    {
        if (!_isOpen || _isClosing || _pageTransitioning || _selectedIndex < 0)
            return;
        _pageTransitioning = true;
        AnimatePageTransition(show: false);
    }

    private void BackButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || _pageTransitioning)
            return;
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedIndex >= 0)
            ReturnToNavigationWithoutSound();
        else
            RequestDismiss();
    }

    private void StartSliderRepeatSound(VirtualKey key)
    {
        if (_sliderRepeatTimer.IsRunning)
            return;
        SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
        _sliderRepeatTimer.Start();
    }

    private void StopSliderRepeatSound() => _sliderRepeatTimer.Stop();

    private void Pane_PreviewKeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Left or VirtualKey.Right)
            StopSliderRepeatSound();
    }

    private void AnimatePageTransition(bool show)
    {
        double offset = Math.Max(0, PaneSurface.Width - NavigationColumn.Width.Value);
        PageTranslation.X = show ? -offset : 0;
        DetailPane.Opacity = show ? 0 : 1;
        if (_reduceMotion)
        {
            PageTranslation.X = 0;
            DetailPane.Opacity = 1;
            CompletePageTransition(show);
            return;
        }

        try
        {
            var storyboard = CreatePageTransitionStoryboard(show);
            storyboard.Completed += (_, _) =>
            {
                if (ReferenceEquals(_pageStoryboard, storyboard))
                    CompletePageTransition(show);
            };
            _pageStoryboard = storyboard;
            storyboard.Begin();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Settings page transition could not start: {ex}");
            CompletePageTransition(show);
        }
    }

    private Storyboard CreatePageTransitionStoryboard(bool show)
    {
        var storyboard = new Storyboard();
        double offset = Math.Max(0, PaneSurface.Width - NavigationColumn.Width.Value);
        AddAnimation(PageTranslation, nameof(TranslateTransform.X), show ? -offset : 0, show ? 0 : -offset, show ? 380 : 300);
        AddAnimation(DetailPane, nameof(UIElement.Opacity), show ? 0 : 1, show ? 1 : 0, show ? 320 : 250);
        return storyboard;

        void AddAnimation(DependencyObject target, string property, double from, double to, int durationMs)
        {
            var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = from
            });
            animation.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs)),
                Value = to,
                // WinUI requires a separate KeySpline for each key frame.
                KeySpline = new KeySpline
                {
                    ControlPoint1 = show ? new(0, 0) : new(0.4, 0),
                    ControlPoint2 = show ? new(0.2, 1) : new(1, 1)
                }
            });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
    }

    private void CompletePageTransition(bool show)
    {
        _pageTransitioning = false;
        DetailPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var storyboard = _pageStoryboard;
        _pageStoryboard = null;
        storyboard?.Stop();
        ContentArea.Opacity = 1;
        PageTranslation.X = 0;

        DetailPane.Opacity = 1;
        if (show)
        {
            if (_focusDetailAfterTransition && FirstCategoryFocusStop(_selectedIndex) is { } first)
                FocusControl(first);
            _focusDetailAfterTransition = false;
            return;
        }

        _focusDetailAfterTransition = false;
        StopSliderRepeatSound();
        int returnCategory = _selectedIndex;
        _selectedIndex = -1;
        _lastCategoryIndex = returnCategory;
        CategoryHeading.Text = string.Empty;
        AutomationProperties.SetName(BackButton, _text("close"));
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
        FocusControl(_categories[_lastCategoryIndex]);
    }

    private void UpdateCategoryContent()
    {
        var account = _selectedIndex == Array.IndexOf(_categories, AccountButton);
        var personalization = _selectedIndex == Array.IndexOf(_categories, PersonalizationButton);
        var updates = _selectedIndex == Array.IndexOf(_categories, UpdatesButton);
        var about = _selectedIndex == Array.IndexOf(_categories, AboutButton);
        var general = _selectedIndex == Array.IndexOf(_categories, GeneralButton);
        var connection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton);
        var repository = _selectedIndex == Array.IndexOf(_categories, RepositoriesButton);
        var saves = _selectedIndex == Array.IndexOf(_categories, SavesButton);
        var gameDirectory = _selectedIndex == Array.IndexOf(_categories, GameDirectoryButton);
        var launchParams = _selectedIndex == Array.IndexOf(_categories, LaunchParamsButton);
        var precompile = _selectedIndex == Array.IndexOf(_categories, PrecompileButton);
        var sourceBuild = _selectedIndex == Array.IndexOf(_categories, SourceBuildButton);
        var cloudSources = _selectedIndex == Array.IndexOf(_categories, CloudSourcesButton);

        AccountScrollViewer.Visibility = account ? Visibility.Visible : Visibility.Collapsed;
        GeneralSettingsScrollViewer.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
        PersonalizationScrollViewer.Visibility = personalization ? Visibility.Visible : Visibility.Collapsed;
        UpdatesScrollViewer.Visibility = updates ? Visibility.Visible : Visibility.Collapsed;
        AboutScrollViewer.Visibility = about ? Visibility.Visible : Visibility.Collapsed;
        EmptyContent.Visibility = Visibility.Collapsed;
        ConnectionSettingsControl.Visibility = connection ? Visibility.Visible : Visibility.Collapsed;
        RepositorySettingsControl.Visibility = repository || saves ? Visibility.Visible : Visibility.Collapsed;
        GameDirectoryControl.Visibility = gameDirectory ? Visibility.Visible : Visibility.Collapsed;
        LaunchParamsControl.Visibility = launchParams ? Visibility.Visible : Visibility.Collapsed;
        PrecompileControl.Visibility = precompile ? Visibility.Visible : Visibility.Collapsed;
        SourceBuildControl.Visibility = sourceBuild ? Visibility.Visible : Visibility.Collapsed;
        CloudSourcesControl.Visibility = cloudSources ? Visibility.Visible : Visibility.Collapsed;
        if (repository || saves)
            RepositorySettingsControl.ShowSection(saves, _reduceMotion);
        EmptySectionMessage.Text = string.Empty;
        EmptySectionIcon.Glyph = "\uE839";
        if (!connection)
            ConnectionSettingsControl.CancelPendingProbe();
        if (!precompile)
            PrecompileControl.CancelPendingRun();
        if (!sourceBuild)
            SourceBuildControl.CancelPendingBuild();
        if (!cloudSources)
            CloudSourcesControl.CancelPendingRefresh();

        if (account)
        {
            RefreshAccountContent();
            AnimateAccountContent();
        }
        if (general)
        {
            GeneralSettingsScrollViewer.ChangeView(null, 0, null, true);
            DashboardCardsSettingsControl.AnimateEntrance(_reduceMotion);
        }
        if (connection)
        {
            ConnectionSettingsControl.RefreshFromRuntime();
            ConnectionSettingsControl.AnimateEntrance(_reduceMotion);
        }
        if (personalization)
        {
            PersonalizationScrollViewer.ChangeView(null, 0, null, true);
            AnimateAppearanceCards();
        }
        if (updates)
        {
            UpdatesScrollViewer.ChangeView(null, 0, null, true);
            AnimateUpdatesContent();
        }
        if (about)
        {
            AboutScrollViewer.ChangeView(null, 0, null, true);
            AnimateAboutContent();
        }
        if (gameDirectory)
        {
            GameDirectoryControl.Refresh();
            GameDirectoryControl.AnimateEntrance(_reduceMotion);
        }
        if (launchParams)
        {
            LaunchParamsControl.Refresh();
            LaunchParamsControl.AnimateEntrance(_reduceMotion);
        }
        if (precompile)
        {
            PrecompileControl.Refresh();
            PrecompileControl.AnimateEntrance(_reduceMotion);
        }
        if (sourceBuild)
        {
            SourceBuildControl.Refresh();
            SourceBuildControl.AnimateEntrance(_reduceMotion);
        }
        if (cloudSources)
        {
            CloudSourcesControl.Refresh();
            CloudSourcesControl.AnimateEntrance(_reduceMotion);
        }
        if (!account && XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), AccountActionButton))
            AccountButton.Focus(FocusState.Programmatic);
    }

    private void AnimateAccountContent()
    {
        _accountStoryboard?.Stop();
        if (_reduceMotion)
        {
            AccountContent.Opacity = 1;
            AccountTranslation.Y = 0;
            return;
        }

        AccountContent.Opacity = 0;
        AccountTranslation.Y = 10;
        var storyboard = CreateContentEntrance(AccountContent, AccountTranslation, 230, 290);
        _accountStoryboard = storyboard;
        storyboard.Begin();
    }

    private void AnimateEmptyContent()
    {
        _emptyStoryboard?.Stop();
        if (_reduceMotion)
        {
            EmptyContent.Opacity = 1;
            EmptyTranslation.Y = 0;
            return;
        }

        EmptyContent.Opacity = 0;
        EmptyTranslation.Y = 8;
        var storyboard = CreateContentEntrance(EmptyContent, EmptyTranslation, 220, 280);
        _emptyStoryboard = storyboard;
        storyboard.Begin();
    }

    private static Storyboard CreateContentEntrance(FrameworkElement content, TranslateTransform translation,
        int fadeMilliseconds, int moveMilliseconds)
    {
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(fadeMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(fade, content);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(moveMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(move, translation);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        return storyboard;
    }
    private void AnimateUpdatesContent()
    {
        _updatesStoryboard?.Stop();
        if (_reduceMotion) { UpdatesContent.Opacity = 1; UpdatesTranslation.Y = 0; return; }
        UpdatesContent.Opacity = 0; UpdatesTranslation.Y = 12;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(260), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true };
        Storyboard.SetTarget(fade, UpdatesContent); Storyboard.SetTargetProperty(fade, "Opacity"); storyboard.Children.Add(fade);
        var move = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(320), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true };
        Storyboard.SetTarget(move, UpdatesTranslation); Storyboard.SetTargetProperty(move, "Y"); storyboard.Children.Add(move);
        _updatesStoryboard = storyboard; storyboard.Begin();
    }
    private void AnimateAboutContent()
    {
        _aboutStoryboard?.Stop();
        if (_reduceMotion) { AboutContent.Opacity = 1; AboutTranslation.Y = 0; return; }
        AboutContent.Opacity = 0; AboutTranslation.Y = 12;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(240), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true };
        Storyboard.SetTarget(fade, AboutContent); Storyboard.SetTargetProperty(fade, "Opacity"); storyboard.Children.Add(fade);
        var move = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(300), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true };
        Storyboard.SetTarget(move, AboutTranslation); Storyboard.SetTargetProperty(move, "Y"); storyboard.Children.Add(move);
        _aboutStoryboard = storyboard; storyboard.Begin();
    }
    private void AnimateAppearanceCards()
    {
        _appearanceStoryboard?.Stop();
        _appearanceStoryboard = null;
        if (_reduceMotion) { PersonalizationContent.Opacity = 1; PersonalizationTranslation.Y = 0; foreach (var card in _appearanceCards) card.Opacity = 1; return; }
        PersonalizationContent.Opacity = 0; PersonalizationTranslation.Y = 12; var storyboard = new Storyboard();
        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(260), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true }; Storyboard.SetTarget(fade, PersonalizationContent); Storyboard.SetTargetProperty(fade, "Opacity"); storyboard.Children.Add(fade);
        var move = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(320), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true }; Storyboard.SetTarget(move, PersonalizationTranslation); Storyboard.SetTargetProperty(move, "Y"); storyboard.Children.Add(move);
        for (var i = 0; i < _appearanceCards.Length; i++) { var card = _appearanceCards[i]; card.Opacity = 0; var cardFade = new DoubleAnimation { To = 1, BeginTime = TimeSpan.FromMilliseconds(55 + i * 42), Duration = TimeSpan.FromMilliseconds(230), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true }; Storyboard.SetTarget(cardFade, card); Storyboard.SetTargetProperty(cardFade, "Opacity"); storyboard.Children.Add(cardFade); }
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_appearanceStoryboard, storyboard))
                return;
            _appearanceStoryboard = null;
            PersonalizationContent.Opacity = 1;
            PersonalizationTranslation.Y = 0;
            foreach (var card in _appearanceCards)
                card.Opacity = 1;
            storyboard.Stop();
        };
        _appearanceStoryboard = storyboard;
        storyboard.Begin();
    }

    private void RefreshAccountContent()
    {
        if (AccountContent is null)
            return;

        AccountNicknameText.Text = _nickname ?? string.Empty;
        AccountNicknameText.Visibility = _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        AccountWaitingText.Text = _pending && _nickname is not null ? _text("accountWaiting") : string.Empty;
        AccountWaitingText.Visibility = _pending && _nickname is not null ? Visibility.Visible : Visibility.Collapsed;
        AccountStatusText.Text = _statusKey is null ? string.Empty : _text(_statusKey);
        AccountStatusText.Visibility = _statusKey is null ? Visibility.Collapsed : Visibility.Visible;
        AuthorizationPageHint.Visibility = _pending && _authorizationPageReady ? Visibility.Visible : Visibility.Collapsed;
        AccountDetails.Visibility = _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        AccountPreferencesCard.Visibility = _nickname is null || !_accountPreferencesReady ? Visibility.Collapsed : Visibility.Visible;
        UsernameValue.Text = _username ?? string.Empty;
        UidValue.Text = _uid ?? string.Empty;
        RankValue.Text = _text("accountNoRank");
        AccountActionText.Text = _text(_nickname is not null ? "accountSignOut" : _pending ? "accountCancel" : "accountSignIn");
        AccountActionIcon.Glyph = _pending ? "\uE711" : _nickname is null ? "\uE774" : "\uE8AC";
        OpenAuthorizationButton.Visibility = _pending && _authorizationPageReady &&
            _selectedIndex == Array.IndexOf(_categories, AccountButton) ? Visibility.Visible : Visibility.Collapsed;
        AccountActionButton.Visibility = _selectedIndex == Array.IndexOf(_categories, AccountButton) ? Visibility.Visible : Visibility.Collapsed;
        AccountPreferencesHeading.Text = _text("accountPreferencesHeading");
        AccountColorLabel.Text = _text("accountPreferenceColor");
        AccountTitleLabel.Text = _text("accountPreferenceTitle");
        AutomationProperties.SetName(AccountTitleListView, AccountTitleLabel.Text);
        AccountPreferencesSaveButton.Content = _text("accountPreferenceSave");
        AccountTitleHint.Text = _text("accountPreferenceTitleHint");
        AccountBundlesLabel.Text = _text("accountBundlesHeading");
        AccountBundlesEmptyText.Text = _text("accountBundlesEmpty");
        AccountAvatar.ProfilePicture = _avatar;
        AccountAvatar.DisplayName = _nickname ?? string.Empty;
        AccountAvatar.Initials = AccountInitials;
        AutomationProperties.SetName(AccountActionButton, AccountActionText.Text);
    }
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private void AccountActionButton_Click(object sender, RoutedEventArgs args) => AccountActionRequested?.Invoke(this, EventArgs.Empty);
    private void OpenAuthorizationButton_Click(object sender, RoutedEventArgs args) => AuthorizationPageRequested?.Invoke(this, EventArgs.Empty);
    private void UpdateSelectionVisuals()
    {
        _selectionStoryboard?.Stop();
        _selectionStoryboard = null;
        var storyboard = _reduceMotion ? null : new Storyboard();
        for (var i = 0; i < _categories.Length; i++)
        {
            bool selected = i == (_selectedIndex >= 0 ? _selectedIndex : _lastCategoryIndex);
            _categories[i].Background = selected ? (Brush)Resources["SelectedCategoryBrush"] : (Brush)Resources["TransparentBrush"];
            var foreground = (Brush)Resources[selected ? "SelectedCategoryTextBrush" : "CategoryTextBrush"];
            _categories[i].Foreground = foreground;
            if (_categories[i].Content is Grid { Children: { Count: > 2 } } item &&
                item.Children[1] is FontIcon icon && item.Children[2] is TextBlock label)
            {
                icon.Foreground = foreground;
                label.Foreground = foreground;
            }
            var marker = _categoryMarkers[i];
            if (storyboard is null)
            {
                marker.Opacity = selected ? 1 : 0;
                continue;
            }

            var animation = new DoubleAnimation
            {
                From = marker.Opacity,
                To = selected ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(170),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(animation, marker);
            Storyboard.SetTargetProperty(animation, "Opacity");
            storyboard.Children.Add(animation);
        }

        if (storyboard is not null)
        {
            _selectionStoryboard = storyboard;
            storyboard.Begin();
        }
    }
    private void FocusSelectedCategory()
    {
        if (!_isOpen || _isClosing)
            return;
        UpdateSelectionVisuals();
        if (_selectedIndex < 0)
            _categories[_lastCategoryIndex].Focus(FocusState.Programmatic);
        else if (FirstCategoryFocusStop(_selectedIndex) is { } first)
            FocusControl(first);
        else
            BackButton.Focus(FocusState.Programmatic);
    }

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || XamlRoot is not { } root)
            return;

        var focused = FocusManager.GetFocusedElement(root);
        var key = args.Key;
        var openCombo = _appearanceFields.OfType<ComboBox>().Append(AccountColorComboBox).Append(AccountTitleModeComboBox)
            .Append(ConnectionSettingsControl.OpenComboBox).FirstOrDefault(combo => combo?.IsDropDownOpen == true);
        bool repositoryMenuOpen = _selectedIndex >= 0 &&
            (_selectedIndex == Array.IndexOf(_categories, RepositoriesButton) || _selectedIndex == Array.IndexOf(_categories, SavesButton)) &&
            RepositorySettingsControl.IsMenuOpen;
        if (repositoryMenuOpen)
            return;
        if (key == VirtualKey.Enter && focused is ToggleSwitch toggleSwitch)
        {
            args.Handled = true;
            if (toggleSwitch.IsEnabled && !args.KeyStatus.WasKeyDown)
                toggleSwitch.IsOn = !toggleSwitch.IsOn;
            return;
        }
        if (key is VirtualKey.Escape or VirtualKey.Back)
        {
            if (key == VirtualKey.Back && focused is TextBox)
                return;
            args.Handled = true;
            if (openCombo is not null)
            {
                openCombo.IsDropDownOpen = false;
                return;
            }
            NavigateBackOrDismiss();
            return;
        }
        var connectionField = ConnectionSettingsControl.FindField(focused);
        var field = FindAppearanceField(focused);
        var accountPreferenceField = FindAccountPreferenceField(focused);
        var category = Array.IndexOf(_categories, focused as Button);
        if (_selectedIndex < 0)
        {
            if (key == VirtualKey.Tab)
            {
                args.Handled = true;
                bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                MoveTab(focused, null, shift);
                return;
            }
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                int current = category >= 0 ? category : _lastCategoryIndex;
                int next = Math.Clamp(current + (key == VirtualKey.Down ? 1 : -1), 0, _categories.Length - 1);
                _lastCategoryIndex = next;
                UpdateSelectionVisuals();
                FocusControl(_categories[next]);
                return;
            }
            if (key == VirtualKey.Enter && category >= 0)
            {
                args.Handled = true;
                OpenCategoryPage(category, focusDetail: true);
                return;
            }
            if (key == VirtualKey.Right && (category >= 0 || ReferenceEquals(focused, BackButton)))
            {
                args.Handled = true;
                OpenCategoryPage(category >= 0 ? category : _lastCategoryIndex, focusDetail: true);
                return;
            }
            return;
        }
        if (category >= 0 && (key is VirtualKey.Enter or VirtualKey.Space))
        {
            args.Handled = true;
            OpenCategoryPage(category, focusDetail: true);
            return;
        }
        if (field is Slider slider && (key is VirtualKey.Left or VirtualKey.Right) &&
            ReferenceEquals(slider, ThemeStatusBarScaleSlider))
            StartSliderRepeatSound(key);

        bool generalPage = _selectedIndex == Array.IndexOf(_categories, GeneralButton);
        bool repositoryPage = ReferenceEquals(_categories[_selectedIndex], RepositoriesButton) ||
                              ReferenceEquals(_categories[_selectedIndex], SavesButton);
        if (repositoryPage && RepositorySettingsControl.IsMenuOpen)
            return; // The native popup owns arrows, Tab and Escape while open.
        var previewStops = generalPage ? GeneralSettingsFocusStops()
            : repositoryPage ? RepositorySettingsControl.FocusStops() : Array.Empty<Control>();
        var previewField = FindSettingsFocusStop(focused, previewStops);
        if (openCombo is not null)
            return;
        if (_selectedIndex >= 0 && ReferenceEquals(focused, BackButton) && (key is VirtualKey.Up or VirtualKey.Down))
        {
            args.Handled = true;
            return;
        }
        if (key == VirtualKey.Tab)
        {
            args.Handled = true;
            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            MoveTab(focused, field ?? previewField ?? connectionField ?? accountPreferenceField, shift);
            return;
        }

        if (previewField is not null)
        {
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                int direction = key == VirtualKey.Down ? 1 : -1;
                int target = Array.IndexOf(previewStops, previewField) + direction;
                var sameRow = repositoryPage ? RepositorySettingsControl.FindHorizontalStop(previewField, direction)
                    : FindGeneralHorizontalStop(previewField, direction);
                if (target >= 0 && target < previewStops.Length && ReferenceEquals(previewStops[target], sameRow))
                    target += direction;
                FocusControl(target >= 0 && target < previewStops.Length ? previewStops[target] : _categories[_selectedIndex]);
                return;
            }
            if (key is VirtualKey.Left or VirtualKey.Right)
            {
                args.Handled = true;
                int direction = key == VirtualKey.Right ? 1 : -1;
                var next = repositoryPage ? RepositorySettingsControl.FindHorizontalStop(previewField, direction)
                    : FindGeneralHorizontalStop(previewField, direction);
                if (next is not null || direction < 0)
                    FocusControl(next ?? _categories[_selectedIndex]);
                return;
            }
            return; // Enter and Space continue to the focused native control.
        }

        bool inConnection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton) && connectionField is not null;
        if (inConnection && key is VirtualKey.Up or VirtualKey.Down && focused is not RadioButton)
        {
            args.Handled = true;
            if (ConnectionSettingsControl.FindAdjacent(connectionField!, key == VirtualKey.Down ? 1 : -1) is { } adjacentConnection)
                FocusControl(adjacentConnection);
            return;
        }
        if (key is VirtualKey.Up or VirtualKey.Down)
        {
            var direction = key == VirtualKey.Down ? 1 : -1;
            if (ReferenceEquals(accountPreferenceField, AccountTitleListView) && focused is ListViewItem rankItem)
            {
                var index = AccountTitleListView.IndexFromContainer(rankItem);
                if (index >= 0 && index + direction >= 0 && index + direction < AccountTitleListView.Items.Count)
                    return; // Let the native multi-select list move between tag choices.
            }
            args.Handled = true;
            if (_selectedIndex == Array.IndexOf(_categories, UpdatesButton) && focused is Button updateButton &&
                (ReferenceEquals(updateButton, CheckUpdatesButton) || ReferenceEquals(updateButton, InstallUpdateButton)))
            {
                var updateStops = new Control[] { CheckUpdatesButton, InstallUpdateButton }
                    .Where(control => control.Visibility == Visibility.Visible && control.IsEnabled).ToArray();
                int current = Array.IndexOf(updateStops, updateButton);
                int target = current + direction;
                if (target >= 0 && target < updateStops.Length)
                    FocusControl(updateStops[target]);
                return;
            }
            if (_selectedIndex == Array.IndexOf(_categories, AccountButton) && accountPreferenceField is not null)
            {
                if (FindAdjacentAccountPreference(accountPreferenceField, direction) is { } adjacent)
                    FocusControl(adjacent);
            }
            else if (field is not null && !IsAccountPreferenceField(field))
            {
                if (FindAdjacentField(field, direction) is { } adjacent)
                    FocusControl(adjacent);
            }
            else
            {
                int current = category >= 0 ? category : _selectedIndex;
                int target = (current + direction + _categories.Length) % _categories.Length;
                SelectCategory(target);
                FocusControl(_categories[target]);
            }
            return;
        }
        if (key == VirtualKey.Enter && field is ComboBox selectedCombo)
        {
            args.Handled = true;
            selectedCombo.IsDropDownOpen = true;
            return;
        }
        if (key == VirtualKey.Enter && connectionField is ComboBox routeCombo)
        {
            args.Handled = true;
            routeCombo.IsDropDownOpen = true;
            return;
        }
        if (key == VirtualKey.Right && category >= 0)
        {
            args.Handled = true;
            OpenCategoryPage(category, focusDetail: true);
            return;
        }
        if (key == VirtualKey.Left && ReferenceEquals(focused, BackButton))
        {
            args.Handled = true;
            ReturnToNavigation();
            return;
        }
        if (key == VirtualKey.Left && field is Slider)
            return;
        if (key == VirtualKey.Left && !ReferenceEquals(field, UiScaleNumberBox))
        {
            bool fromConnection = connectionField is not null && focused is not TextBox && focused is not RadioButton;
            bool fromDetail = field is not null || fromConnection || ReferenceEquals(focused, AccountActionButton)
                || ReferenceEquals(focused, CheckUpdatesButton) || ReferenceEquals(focused, InstallUpdateButton);
            if (category >= 0)
            {
                args.Handled = true;
                return;
            }
            if (fromDetail)
            {
                args.Handled = true;
                FocusControl(_categories[_selectedIndex]);
            }
            return;
        }
    }

    private Control? FindAppearanceField(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null && !ReferenceEquals(element, this); element = VisualTreeHelper.GetParent(element))
            if (element is Control control && (_appearanceFields.Contains(control) || IsAccountPreferenceField(control)))
                return control;
        return null;
    }

    private Control? FindAccountPreferenceField(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null && !ReferenceEquals(element, this); element = VisualTreeHelper.GetParent(element))
            if (element is Control control && IsAccountPreferenceField(control))
                return control;
        return null;
    }

    private bool IsAccountPreferenceField(Control control) =>
        ReferenceEquals(control, AccountColorComboBox) || ReferenceEquals(control, AccountTitleModeComboBox) ||
        ReferenceEquals(control, AccountTitleListView) || ReferenceEquals(control, AccountPreferencesSaveButton);

    private Control[] AccountPreferenceStops()
    {
        if (!_accountPreferencesReady || AccountPreferencesCard.Visibility != Visibility.Visible)
            return Array.Empty<Control>();
        return new Control[]
        {
            AccountColorComboBox, AccountTitleModeComboBox, AccountTitleListView, AccountPreferencesSaveButton,
        }.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled).ToArray();
    }

    private Control? FindAdjacentAccountPreference(Control field, int direction)
    {
        var stops = AccountPreferenceStops();
        int next = Array.IndexOf(stops, field) + direction;
        return next >= 0 && next < stops.Length ? stops[next] : null;
    }

    private Control? FindAdjacentField(Control field, int direction)
    {
        for (int i = Array.IndexOf(_appearanceFields, field) + direction; i >= 0 && i < _appearanceFields.Length; i += direction)
            if (_appearanceFields[i].IsEnabled)
                return _appearanceFields[i];
        return null;
    }

    private static bool IsWithin(DependencyObject? element, DependencyObject ancestor)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, ancestor))
                return true;
        return false;
    }

    private void FocusControl(Control control)
    {
        if (control.Focus(FocusState.Keyboard))
            control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = !_reduceMotion });
    }

    private void MoveTab(object? focused, Control? field, bool shift)
    {
        var stops = new List<Control> { BackButton };
        stops.AddRange(_categories.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        if (_selectedIndex == Array.IndexOf(_categories, GeneralButton))
            stops.AddRange(GeneralSettingsFocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, RepositoriesButton) || _selectedIndex == Array.IndexOf(_categories, SavesButton))
            stops.AddRange(RepositorySettingsControl.FocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, PersonalizationButton))
            stops.AddRange(_appearanceFields.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, ConnectionButton))
            stops.AddRange(ConnectionFocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, AccountButton))
        {
            stops.AddRange(AccountPreferenceStops());
            if (OpenAuthorizationButton.Visibility == Visibility.Visible && OpenAuthorizationButton.IsEnabled)
                stops.Add(OpenAuthorizationButton);
            if (AccountActionButton.Visibility == Visibility.Visible && AccountActionButton.IsEnabled)
                stops.Add(AccountActionButton);
        }
        else if (_selectedIndex == Array.IndexOf(_categories, UpdatesButton))
            stops.AddRange(new Control[] { CheckUpdatesButton, InstallUpdateButton }.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));

        int index = stops.IndexOf(field ?? focused as Control ?? BackButton);
        int next = (index + (shift ? -1 : 1) + stops.Count) % stops.Count;
        int categoryIndex = Array.IndexOf(_categories, stops[next] as Button);
        if (_selectedIndex < 0 && categoryIndex >= 0)
        {
            _lastCategoryIndex = categoryIndex;
            UpdateSelectionVisuals();
        }
        FocusControl(stops[next]);
    }
    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, Backdrop))
            return;
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedIndex >= 0)
            ReturnToNavigationWithoutSound();
        else
            RequestDismiss();
    }
    private void CheckUpdatesButton_Click(object sender, RoutedEventArgs args) => UpdateCheckRequested?.Invoke(this, EventArgs.Empty);
    private void InstallUpdateButton_Click(object sender, RoutedEventArgs args) => UpdateInstallRequested?.Invoke(this, EventArgs.Empty);

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && GetTag(ThemeComboBox) is string tag && Enum.TryParse<AppearanceTheme>(tag, true, out var value)) Commit(_appearance with { Theme = value }); }
    private void LauncherAccentComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_appearanceReady || GetTag(LauncherAccentComboBox) is not { } id)
            return;
        Commit(_appearance with { LauncherAccentId = string.IsNullOrEmpty(id) ? null : id });
    }
    private void WindowStyleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && GetTag(WindowStyleComboBox) is string tag && Enum.TryParse<AppearanceWindowStyle>(tag, true, out var value)) Commit(_appearance with { WindowStyle = value }); }
    private void MaterialComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && GetTag(MaterialComboBox) is string tag && Enum.TryParse<AppearanceMaterial>(tag, true, out var value)) Commit(_appearance with { Material = value }); }
    private void WindowRatioComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_appearanceReady && GetTag(WindowRatioComboBox) is string tag && Enum.TryParse<AppearanceAspectRatio>(tag, out var ratio))
            Commit(_appearance with { WindowRatio = ratio });
    }
    private void UiScaleModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_appearanceReady || GetTag(UiScaleModeComboBox) is not { } mode)
            return;

        var scaleMode = mode switch
        {
            "Adaptive" => AppearanceScaleMode.Adaptive,
            "Custom" => AppearanceScaleMode.Custom,
            _ => AppearanceScaleMode.System
        };
        int? scale = scaleMode == AppearanceScaleMode.Custom
            ? double.IsFinite(UiScaleNumberBox.Value) ? ReadScale(UiScaleNumberBox.Value) : 100
            : null;
        Commit(_appearance with { UiScale = scale, ScaleMode = scaleMode });
    }
    private void UiScaleNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_appearanceReady || _appearance.ScaleMode != AppearanceScaleMode.Custom || _appearance.UiScale is not int current)
            return;

        int scale = double.IsFinite(args.NewValue) ? ReadScale(args.NewValue) : current;
        if (sender.Value != scale)
        {
            _appearanceReady = false;
            sender.Value = scale;
            _appearanceReady = true;
        }
        Commit(_appearance with { UiScale = scale });
    }
    private static int ReadScale(double value) => (int)Math.Round(Math.Clamp(value,
        LauncherAppearanceSettings.MinimumUiScale, LauncherAppearanceSettings.MaximumUiScale), MidpointRounding.AwayFromZero);
    private static string? GetTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    private void Commit(LauncherAppearanceSettings settings)
    {
        if (settings == _appearance)
            return;
        _appearance = settings;
        AppearanceChanged?.Invoke(this, settings);
    }

    private void RequestDismiss()
    {
        if (!_isOpen || _isClosing)
            return;
        StopSliderRepeatSound();
        _pageStoryboard?.Stop();
        _pageStoryboard = null;
        _pageTransitioning = false;
        _isClosing = true;
        Animate(false, ++_animationGeneration);
    }
    private void Animate(bool opening, int generation)
    {
        _activeStoryboard?.Stop(); _activeStoryboard = null;
        if (_reduceMotion) { OverlayRoot.Opacity = opening ? 1 : 0; PaneTranslation.X = opening ? 0 : -PaneWidth; CompleteAnimation(opening, generation); return; }
        var duration = TimeSpan.FromMilliseconds(opening ? 360 : 270); var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn }; var storyboard = new Storyboard();
        var slide = new DoubleAnimation { From = PaneTranslation.X, To = opening ? 0 : -PaneWidth, Duration = duration, EasingFunction = easing, EnableDependentAnimation = true }; Storyboard.SetTarget(slide, PaneTranslation); Storyboard.SetTargetProperty(slide, "X"); storyboard.Children.Add(slide);
        var fade = new DoubleAnimation { From = OverlayRoot.Opacity, To = opening ? 1 : 0, Duration = duration, EasingFunction = easing, EnableDependentAnimation = true }; Storyboard.SetTarget(fade, OverlayRoot); Storyboard.SetTargetProperty(fade, "Opacity"); storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation); _activeStoryboard = storyboard; storyboard.Begin();
    }
    private void CompleteAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration) return;
        if (opening)
        {
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            FocusSelectedCategory();
            return;
        }
        PaneTranslation.X = -PaneWidth; OverlayRoot.Opacity = 0; Visibility = Visibility.Collapsed; _isOpen = false; _isClosing = false; _activeStoryboard = null; Dismissed?.Invoke(this, EventArgs.Empty); _returnFocus?.Focus(FocusState.Programmatic);
    }
    private double PaneWidth => PaneSurface.Width > 0 ? PaneSurface.Width : NavigationPaneWidth;
    private const double NavigationPaneWidth = 268;
}
