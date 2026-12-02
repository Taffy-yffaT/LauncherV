using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using WinRT;
using Color = Windows.UI.Color;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private const uint GetHighContrast = 0x42;
    private const int HighContrastOn = 1;
    private const uint SystemColorChangedMessage = 0x0015;
    private const uint SettingChangedMessage = 0x001A;
    private const uint ThemeChangedMessage = 0x031A;
    private readonly UISettings _systemColors = new();
    private DispatcherQueue? _appearanceDispatcher;
    private nint _appearanceHwnd;
    private WindowSubclassProc? _appearanceSubclass;
    private int _systemUpdateQueued;
    private LauncherAppearanceSettings _appearance = LauncherAppearanceSettings.Defaults;
    private LauncherPalette _palette;
    private AppearanceWindowStyle? _appliedWindowStyle;
    private ISystemBackdropControllerWithTargets? _backdropController;
    private SystemBackdropConfiguration? _backdropConfiguration;
    private AppearanceMaterial _appliedMaterial;
    private bool _windowActive;
    private bool _highContrast;

    private void InitializeAppearance()
    {
        _appearance = LauncherAppearanceFile.Load();
        _appearanceDispatcher = DispatcherQueue;
        _appearanceHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        _appearanceSubclass = HandleSystemAppearanceMessage;
        if (!SetWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1, 0))
            _appearanceSubclass = null;
        PreferencesPane.AppearanceChanged += AppearanceChanged;
        _systemColors.ColorValuesChanged += SystemColorsChanged;
        ContentViewport.SizeChanged += AdaptiveViewportChanged;
        Activated += (_, args) =>
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            if (_backdropConfiguration is not null)
                _backdropConfiguration.IsInputActive = _windowActive;
        };
        ApplyAppearance();
    }

    private void DisposeAppearance()
    {
        _systemColors.ColorValuesChanged -= SystemColorsChanged;
        ContentViewport.SizeChanged -= AdaptiveViewportChanged;
        if (_appearanceSubclass is not null)
            RemoveWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1);
        PreferencesPane.AppearanceChanged -= AppearanceChanged;
        ReleaseBackdrop();
    }

    private void AppearanceChanged(object? sender, LauncherAppearanceSettings settings)
    {
        if (settings == _appearance)
            return;

        bool ratioChanged = settings.WindowRatio != _appearance.WindowRatio;
        _appearance = settings;
        if (ratioChanged)
            ApplyWindowRatio();
        ApplyAppearance();
        PreferencesPane.SetAppearanceSaveFailed(!LauncherAppearanceFile.Save(settings));
    }

    private void SystemColorsChanged(UISettings sender, object args) => QueueSystemAppearance();

    private void AdaptiveViewportChanged(object sender, SizeChangedEventArgs args)
    {
        if (_appearance.ScaleMode != AppearanceScaleMode.Adaptive || args.NewSize.Width <= 0 || args.NewSize.Height <= 0)
            return;

        int scale = _appearance.EffectiveScalePercent(args.NewSize.Width, args.NewSize.Height);
        if (_appearance.UiScale == scale)
            return;

        _appearance = _appearance with { UiScale = scale };
        ResizeScaledContent(args.NewSize.Width, args.NewSize.Height);
    }

    private nint HandleSystemAppearanceMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (ShouldSuppressMaximize(message, wParam))
            return 0;

        if (message is SystemColorChangedMessage or SettingChangedMessage or ThemeChangedMessage or DpiChangedMessage)
            QueueSystemAppearance();
        nint result = DefSubclassProc(hwnd, message, wParam, lParam);
        return TryConstrainSizing(message, wParam, lParam) ? 1 : HitTestFallbackCaption(message, lParam, result);
    }

    private void QueueSystemAppearance()
    {
        if (Interlocked.Exchange(ref _systemUpdateQueued, 1) != 0)
            return;

        if (_appearanceDispatcher?.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _systemUpdateQueued, 0);
            if (!_closed)
                ApplyAppearance();
        }) != true)
            Interlocked.Exchange(ref _systemUpdateQueued, 0);
    }

    private void ApplyAppearance()
    {
        var contrast = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
        _highContrast = SystemParametersInfoW(GetHighContrast, contrast.Size, ref contrast, 0) && (contrast.Flags & HighContrastOn) != 0;
        var systemForeground = _systemColors.GetColorValue(UIColorType.Foreground);
        bool dark = _appearance.Theme == AppearanceTheme.Dark || (_appearance.Theme == AppearanceTheme.System &&
            2 * systemForeground.R + 5 * systemForeground.G + systemForeground.B > 8 * 128);
        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        var accountStyle = _account?.DanmakuStyle;
        string? themeAccent = _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null;
        _palette = LauncherPalette.Create(_systemColors, dark, _highContrast, accountStyle, themeAccent, _appearance.LauncherAccentId);
        ApplySystemAccentResources();
        ThemePlayback.SetPalette(_palette, _highContrast, themeAccent);
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);

        var requestedTheme = _highContrast ? ElementTheme.Default
            : dark ? ElementTheme.Dark : ElementTheme.Light;
        bool rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11;
        bool changedStyle = ApplyWindowStyle(rounded);
        if (changedStyle && Root.IsLoaded && Root.RequestedTheme == requestedTheme)
        {
            // Re-resolve the native popup templates' corner resources in the same frame.
            Root.RequestedTheme = Root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        }
        Root.RequestedTheme = requestedTheme;

        ApplyWindowMaterial(_highContrast ? AppearanceMaterial.Solid : _appearance.Material);
        bool translucent = _backdropController is not null;

        SetBrush(Root.Resources, "SurfaceBrush", _palette.Surface);
        SetBrush(Root.Resources, "LineBrush", _palette.Line);
        SetBrush(Root.Resources, "TextBrush", _palette.Text);
        SetBrush(Root.Resources, "MutedBrush", _palette.Muted);
        SetBrush(Root.Resources, "AccentBrush", _palette.Accent);
        SetBrush(Root.Resources, "AccentLabelBrush", _palette.AccentText);
        SetBrush(Root.Resources, "GreetingAccentBrush", _palette.AccentStrong);
        SetBrush(Root.Resources, "GreetingOnlineBrush", _highContrast ? _palette.Text
            : _palette.IsDark ? ColorHelper.FromArgb(255, 44, 203, 108) : ColorHelper.FromArgb(255, 22, 116, 71));
        SetBrush(Root.Resources, "FocusBrush", _palette.AccentStrong);
        SetBrush(Root.Resources, "FocusHaloBrush", _palette.Background);
        SetBrush(Root.Resources, "BadgeBrush", _palette.AccentSoft);
        SetBrush(Root.Resources, "BadgeLabelBrush", _palette.OnAccentSoft);
        SetBrush(LaunchButton.Resources, "ButtonBackgroundPointerOver", _highContrast ? _palette.Accent :
            LauncherPalette.Mix(_palette.Accent, _palette.AccentText, 0.06));
        SetBrush(LaunchButton.Resources, "ButtonBackgroundPressed", _highContrast ? _palette.Accent :
            LauncherPalette.Mix(_palette.Accent, _palette.AccentText, 0.12));
        SetBrush(LaunchButton.Resources, "ButtonForegroundPointerOver", _palette.AccentText);
        SetBrush(LaunchButton.Resources, "ButtonForegroundPressed", _palette.AccentText);
        Root.Background = new SolidColorBrush(translucent ? Colors.Transparent : _palette.Background);
        TitleBar.Background = new SolidColorBrush(translucent ? LauncherPalette.WithAlpha(_palette.Title, 96) : _palette.Title);
        SetCaptionColors();
        ApplyStageAppearance();
        if (_appearance.ScaleMode == AppearanceScaleMode.Adaptive)
            _appearance = _appearance with { UiScale = _appearance.EffectiveScalePercent(ContentViewport.ActualWidth, ContentViewport.ActualHeight) };
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        PreferencesPane.ApplyAppearance(_appearance, _palette, _text, _highContrast, _account is not null, accountStyle);
        ApplyConsolePalette();
        ApplyParamsFlyoutPalette();
        ApplySettingsRail();
        ApplyDashboardCardsPalette(_palette, _highContrast);
        ApplyRepositoryPickerPalette(_palette, _highContrast);
        RefreshNicknameRankBadges();
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        if (resources[key] is SolidColorBrush brush && brush.Color != color)
            brush.Color = color;
    }

    /// <summary>
    /// 运行日志二级界面跟随外壳调色板。日志正文区用比卡片更深/更浅的专用底色，
    /// 保证等宽字体在小字号下也有足够对比度。
    /// </summary>
    private void ApplyConsolePalette()
    {
        var logSurface = _highContrast ? _palette.Surface
            : _palette.IsDark ? LauncherPalette.Mix(_palette.Surface, Colors.Black, 0.28)
            : LauncherPalette.Mix(_palette.Surface, Colors.White, 0.45);
        var logText = _highContrast ? _palette.Text
            : _palette.IsDark ? LauncherPalette.Mix(_palette.Text, Colors.White, 0.18)
            : LauncherPalette.Mix(_palette.Text, Colors.Black, 0.12);
        ConsolePane.ApplyPalette(
            new SolidColorBrush(_palette.Surface), new SolidColorBrush(_palette.Line),
            new SolidColorBrush(_palette.Title), new SolidColorBrush(_palette.Text),
            new SolidColorBrush(_palette.Muted), new SolidColorBrush(_palette.AccentStrong),
            new SolidColorBrush(_palette.AccentSoft), new SolidColorBrush(logSurface),
            new SolidColorBrush(logText));
        ConsolePane.SetReduceMotion(_reduceMotion);
    }

    /// <summary>画面参数浮层跟随外壳调色板。</summary>
    private void ApplyParamsFlyoutPalette()
    {
        ParamsFlyout.ApplyPalette(
            new SolidColorBrush(_palette.Surface), new SolidColorBrush(_palette.Line),
            new SolidColorBrush(_palette.Title), new SolidColorBrush(_palette.Text),
            new SolidColorBrush(_palette.Muted), new SolidColorBrush(_palette.AccentStrong),
            new SolidColorBrush(_palette.AccentSoft));
        ParamsFlyout.SetReduceMotion(_reduceMotion);
    }

    private void ApplySystemAccentResources()
    {
        Application.Current.Resources["SystemAccentColor"] = _palette.Accent;
    }

    private void SetCaptionColors()
    {
        if (!ExtendsContentIntoTitleBar || !AppWindowTitleBar.IsCustomizationSupported())
            return;

        var caption = AppWindow.TitleBar;
        caption.ButtonBackgroundColor = Colors.Transparent;
        caption.ButtonForegroundColor = _palette.Text;
        caption.ButtonInactiveBackgroundColor = Colors.Transparent;
        caption.ButtonInactiveForegroundColor = _palette.Muted;
        caption.ButtonHoverBackgroundColor = _palette.AccentSoft;
        caption.ButtonHoverForegroundColor = _palette.OnAccentSoft;
        caption.ButtonPressedBackgroundColor = _palette.Accent;
        caption.ButtonPressedForegroundColor = _palette.AccentText;
    }

    private bool ApplyWindowStyle(bool rounded)
    {
        if (_appliedWindowStyle == _appearance.WindowStyle)
            return false;

        _appliedWindowStyle = _appearance.WindowStyle;
        var controlRadius = new CornerRadius(rounded ? 7 : 0);
        var badgeRadius = new CornerRadius(rounded ? 4 : 0);
        var overlayRadius = new CornerRadius(rounded ? 8 : 0);
        var resources = Application.Current.Resources;
        resources["ControlCornerRadius"] = new CornerRadius(rounded ? 4 : 0);
        resources["OverlayCornerRadius"] = overlayRadius;

        foreach (var control in _spatialControls)
        {
            if (!ReferenceEquals(control, GreetingAvatarButton))
                control.CornerRadius = controlRadius;
        }
        VersionBadge.CornerRadius = badgeRadius;

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int cornerPreference = rounded ? 2 : 1; // DWMWCP_ROUND / DWMWCP_DONOTROUND
            _ = DwmSetWindowAttribute(_appearanceHwnd, 33, ref cornerPreference, sizeof(int));
        }
        return true;
    }

    private void ApplyWindowMaterial(AppearanceMaterial material)
    {
        var theme = _palette.IsDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        if (_appliedMaterial == material)
        {
            if (_backdropController is MicaController existingMica)
                ConfigureMica(existingMica, material, theme);
            else if (_backdropController is DesktopAcrylicController existingAcrylic)
                ConfigureAcrylic(existingAcrylic, material, theme);
            else if (_backdropConfiguration is not null)
                _backdropConfiguration.Theme = theme;
            return;
        }
        _appliedMaterial = material;

        if ((material is AppearanceMaterial.Mica or AppearanceMaterial.MicaAlt) && _backdropController is MicaController mica)
        {
            ConfigureMica(mica, material, theme);
            return;
        }
        if ((material is AppearanceMaterial.AcrylicThin or AppearanceMaterial.AcrylicBase) && _backdropController is DesktopAcrylicController acrylic)
        {
            ConfigureAcrylic(acrylic, material, theme);
            return;
        }

        ReleaseBackdrop();
        if (material == AppearanceMaterial.Solid)
            return;

        try
        {
            DispatcherQueue.EnsureSystemDispatcherQueue();
            bool wantsMica = material is AppearanceMaterial.Mica or AppearanceMaterial.MicaAlt;
            if (wantsMica && MicaController.IsSupported())
            {
                var controller = new MicaController();
                ConfigureMica(controller, material, theme);
                if (ConnectBackdrop(controller, theme))
                    return;
            }
            if (DesktopAcrylicController.IsSupported())
            {
                var controller = new DesktopAcrylicController();
                ConfigureAcrylic(controller, material, theme);
                _ = ConnectBackdrop(controller, theme);
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException)
        {
            ReleaseBackdrop(); // Unsupported environments retain the usable solid palette.
        }
    }

    private void ConfigureMica(MicaController mica, AppearanceMaterial material, SystemBackdropTheme theme)
    {
        mica.Kind = material == AppearanceMaterial.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base;
        mica.TintColor = _palette.Background;
        mica.FallbackColor = _palette.Background;
        mica.TintOpacity = _palette.IsDark
            ? (material == AppearanceMaterial.MicaAlt ? 0.68f : 0.56f)
            : (material == AppearanceMaterial.MicaAlt ? 0.62f : 0.48f);
        mica.LuminosityOpacity = _palette.IsDark ? 0.94f : 0.96f;
        if (_backdropConfiguration is not null)
        {
            _backdropConfiguration.Theme = theme;
            _backdropConfiguration.IsInputActive = _windowActive;
        }
    }

    private void ConfigureAcrylic(DesktopAcrylicController acrylic, AppearanceMaterial material, SystemBackdropTheme theme)
    {
        bool thin = material == AppearanceMaterial.AcrylicThin;
        acrylic.Kind = thin ? DesktopAcrylicKind.Thin : DesktopAcrylicKind.Base;
        acrylic.TintColor = _palette.IsDark ? _palette.Background : _palette.Title;
        acrylic.FallbackColor = _palette.Background;
        acrylic.TintOpacity = thin
            ? (_palette.IsDark ? 0.24f : 0.26f)
            : (_palette.IsDark ? 0.52f : 0.50f);
        acrylic.LuminosityOpacity = thin
            ? (_palette.IsDark ? 0.56f : 0.78f)
            : (_palette.IsDark ? 0.82f : 0.88f);
        if (_backdropConfiguration is not null)
        {
            _backdropConfiguration.Theme = theme;
            _backdropConfiguration.IsInputActive = _windowActive;
        }
    }

    private bool ConnectBackdrop(ISystemBackdropControllerWithTargets controller, SystemBackdropTheme theme)
    {
        _backdropController = controller;
        _backdropConfiguration = new SystemBackdropConfiguration { IsInputActive = _windowActive, Theme = theme };
        controller.SetSystemBackdropConfiguration(_backdropConfiguration);
        if (controller.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>()))
            return true;

        ReleaseBackdrop();
        return false;
    }

    private void ReleaseBackdrop()
    {
        var controller = _backdropController;
        _backdropController = null;
        _backdropConfiguration = null;
        (controller as IDisposable)?.Dispose();
    }

    private void ApplyStageAppearance()
    {
        var configured = _configuration.Background.Color;
        bool hasColor = !_highContrast && !string.Equals(configured, "#FFF7FA", StringComparison.OrdinalIgnoreCase) &&
            LauncherPalette.TryParseColor(configured, out _);
        var baseColor = _palette.Background;
        if (hasColor && LauncherPalette.TryParseColor(configured, out var color))
        {
            // Keep the operator's hue while maintaining contrast with launcher text.
            baseColor = LauncherPalette.Mix(_palette.Background, color, _palette.IsDark ? 0.22 : 0.4);
        }

        Stage.Background = !hasColor ? null : new SolidColorBrush(_backdropController is null ? baseColor
            : LauncherPalette.WithAlpha(baseColor, 145));
        // 官网配置的背景图（BackdropImage）是唯一的自定义背景，不再有壁纸层或调暗遮罩。
        bool showImage = !_highContrast && BackdropImage.Source is not null;
        BackdropLayer.Visibility = showImage ? Visibility.Visible : Visibility.Collapsed;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int valueSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo { public uint Size, Flags; public nint DefaultScheme; }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint size, ref HighContrastInfo value, uint flags);

    private delegate nint WindowSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, WindowSubclassProc callback, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclassProc callback, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
}
