using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Input;

namespace LauncherVI;

public sealed partial class LauncherDashboardCard : UserControl
{
    private readonly TranslateTransform _translation = new();
    private Storyboard? _activeStoryboard;
    private string? _title;
    private string? _primary;
    private string? _detail;
    private string? _badge;
    private string? _glyph;
    private bool _compactPrimary;
    private int _archiveItemCount;
    private string? _openUrl;

    internal event EventHandler? PreviousRequested;
    internal event EventHandler? NextRequested;
    internal event Action<int>? ArchiveWheelRequested;
    internal event EventHandler? OpenRequested;

    public LauncherDashboardCard()
    {
        InitializeComponent();
        RenderTransform = _translation;
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        CardSurface.Background = surface;
        CardSurface.BorderBrush = line;
        CardPrimary.Foreground = text;
        CardTitle.Foreground = muted;
        CardDetail.Foreground = muted;
        CardIcon.Foreground = accent;
        CardProgress.Foreground = accent;
        CardProgress.Background = accentSoft;
        StaleBadge.Background = accentSoft;
        StaleBadgeText.Foreground = accent;
    }

    internal bool SetContent(string title, string primary, string detail, string glyph, string? staleBadge,
        bool compactPrimary, decimal? progress = null, string? pageIndicator = null,
        string? previousName = null, string? nextName = null, int archiveItemCount = 0, string? openUrl = null)
    {
        if (_title == title && _primary == primary && _detail == detail && _glyph == glyph &&
            _badge == staleBadge && _compactPrimary == compactPrimary && CardProgress.Visibility ==
            (progress is null ? Visibility.Collapsed : Visibility.Visible) &&
            (progress is null || CardProgress.Value == (double)progress.Value) && CardPageIndicator.Text == pageIndicator &&
            PreviousButton.IsEnabled == (previousName is not null) && NextButton.IsEnabled == (nextName is not null) &&
            AutomationProperties.GetName(PreviousButton) == previousName && AutomationProperties.GetName(NextButton) == nextName &&
            _archiveItemCount == archiveItemCount && _openUrl == openUrl)
            return false;

        StopAnimation();
        _title = title;
        _primary = primary;
        _detail = detail;
        _glyph = glyph;
        _badge = staleBadge;
        _compactPrimary = compactPrimary;
        CardTitle.Text = title;
        CardPrimary.Text = primary;
        CardPrimary.Visibility = string.IsNullOrWhiteSpace(primary) ? Visibility.Collapsed : Visibility.Visible;
        CardPrimary.FontSize = compactPrimary ? 14 : 20;
        CardDetail.Text = detail;
        CardDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        CardIcon.Glyph = glyph;
        CardProgress.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        if (progress is decimal progressValue)
            CardProgress.Value = (double)Math.Clamp(progressValue, 0, 100);
        bool showNavigation = pageIndicator is not null;
        CardNavigation.Visibility = showNavigation ? Visibility.Visible : Visibility.Collapsed;
        CardPageIndicator.Text = pageIndicator ?? string.Empty;
        PreviousButton.IsEnabled = previousName is not null;
        NextButton.IsEnabled = nextName is not null;
        AutomationProperties.SetName(PreviousButton, previousName ?? string.Empty);
        AutomationProperties.SetName(NextButton, nextName ?? string.Empty);
        _archiveItemCount = Math.Max(0, archiveItemCount);
        _openUrl = string.IsNullOrWhiteSpace(openUrl) ? null : openUrl;
        // A card that knows where it points becomes a button.
        CardSurface.Tag = _openUrl;
        bool clickable = _openUrl is not null;
        if (clickable && !_clickWired)
        {
            CardSurface.Tapped += CardSurface_Tapped;
            CardSurface.PointerEntered += CardSurface_PointerEntered;
            CardSurface.PointerExited += CardSurface_PointerExited;
            _clickWired = true;
        }
        if (clickable)
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
        StaleBadgeText.Text = staleBadge ?? string.Empty;
        StaleBadge.Visibility = string.IsNullOrWhiteSpace(staleBadge) ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, string.Join(". ", new[] { title, primary, detail }
            .Where(value => !string.IsNullOrWhiteSpace(value))));
        return true;
    }

    internal void AnimateIn(bool reduceMotion, int delayMilliseconds)
    {
        if (reduceMotion)
        {
            Opacity = 1;
            _translation.Y = 0;
            return;
        }
        StartAnimation(0, 1, 8, 0, TimeSpan.FromMilliseconds(330), TimeSpan.FromMilliseconds(390),
            TimeSpan.FromMilliseconds(delayMilliseconds));
    }

    internal void AnimateChange(bool reduceMotion)
    {
        if (reduceMotion)
        {
            Opacity = 1;
            _translation.Y = 0;
            return;
        }
        StartAnimation(0.76, 1, 3, 0, TimeSpan.FromMilliseconds(190), TimeSpan.FromMilliseconds(240), TimeSpan.Zero);
    }

    internal void AnimateOut(bool reduceMotion, Action completed)
    {
        StopAnimation();
        if (reduceMotion)
        {
            Opacity = 0;
            completed();
            return;
        }

        var storyboard = BuildAnimation(Opacity, 0, _translation.Y, -5,
            TimeSpan.FromMilliseconds(160), TimeSpan.FromMilliseconds(190), TimeSpan.Zero);
        storyboard.Completed += (_, _) => completed();
        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    private void StartAnimation(double fromOpacity, double toOpacity, double fromY, double toY,
        TimeSpan fadeDuration, TimeSpan moveDuration, TimeSpan delay)
    {
        StopAnimation();
        Opacity = fromOpacity;
        _translation.Y = fromY;
        _activeStoryboard = BuildAnimation(fromOpacity, toOpacity, fromY, toY, fadeDuration, moveDuration, delay);
        _activeStoryboard.Begin();
    }

    private Storyboard BuildAnimation(double fromOpacity, double toOpacity, double fromY, double toY,
        TimeSpan fadeDuration, TimeSpan moveDuration, TimeSpan delay)
    {
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = fromOpacity,
            To = toOpacity,
            BeginTime = delay,
            Duration = fadeDuration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, this);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var movement = new DoubleAnimation
        {
            From = fromY,
            To = toY,
            BeginTime = delay,
            Duration = moveDuration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(movement, _translation);
        Storyboard.SetTargetProperty(movement, "Y");
        storyboard.Children.Add(movement);
        return storyboard;
    }

    private bool _clickWired;

    private void CardSurface_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (_openUrl is null)
            return;
        args.Handled = true;
        OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    private void CardSurface_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (_openUrl is null)
            return;
        _hoverOpacity = CardSurface.Opacity;
        CardSurface.Opacity = Math.Min(1, _hoverOpacity + 0.12);
    }

    private void CardSurface_PointerExited(object sender, PointerRoutedEventArgs args) => CardSurface.Opacity = 1;

    private double _hoverOpacity = 1;

    private void PreviousButton_Click(object sender, RoutedEventArgs args) => PreviousRequested?.Invoke(this, EventArgs.Empty);

    private void NextButton_Click(object sender, RoutedEventArgs args) => NextRequested?.Invoke(this, EventArgs.Empty);

    private void Card_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (_archiveItemCount < 2)
            return;
        int delta = args.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0)
            return;
        ArchiveWheelRequested?.Invoke(Math.Sign(delta));
        args.Handled = true;
    }

    private void StopAnimation()
    {
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
    }
}
