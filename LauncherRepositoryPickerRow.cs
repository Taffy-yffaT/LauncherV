using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>One selectable repository row inside <see cref="LauncherRepositoryPicker"/>.</summary>
public sealed partial class LauncherRepositoryPickerRow : UserControl
{
    private readonly Border _card;
    private readonly Border _iconFrame;
    private readonly Image _icon;
    private readonly FontIcon _iconFallback;
    private readonly TextBlock _title;
    private readonly TextBlock _summary;
    private readonly TextBlock _status;
    private readonly Border _selectedBar;
    private Brush? _surfaceBrush;
    private Brush? _lineBrush;
    private Brush? _textBrush;
    private Brush? _mutedBrush;
    private Brush? _accentBrush;
    private Brush? _accentSoftBrush;
    private bool _isSelected;
    private bool _pointerOver;

    internal event EventHandler<string>? Selected;

    internal LauncherRepositoryPickerRow(string repo, string title, string summary, bool installed,
        bool deployable, bool buildable, int stars)
    {
        Repo = repo;
        Title = title;
        Summary = summary;
        Installed = installed;
        Deployable = deployable;
        Buildable = buildable;
        Stars = stars;

        _selectedBar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 5, 0, 5),
            Opacity = 0,
            IsHitTestVisible = false,
        };

        _icon = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAccessibilityView(_icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        _iconFallback = new FontIcon
        {
            Glyph = "\uE8B7",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12,
        };

        _iconFrame = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var iconHost = new Grid();
        iconHost.Children.Add(_icon);
        iconHost.Children.Add(_iconFallback);
        _iconFrame.Child = iconHost;

        _title = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };

        _summary = new TextBlock
        {
            Text = summary,
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Visibility = string.IsNullOrWhiteSpace(summary) ? Visibility.Collapsed : Visibility.Visible,
        };

        _status = new TextBlock
        {
            Text = string.Empty,
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };

        var textStack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 0,
        };
        textStack.Children.Add(_title);
        textStack.Children.Add(_summary);

        var content = new Grid { ColumnSpacing = 9 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(_iconFrame);
        Grid.SetColumn(textStack, 1);
        content.Children.Add(textStack);
        Grid.SetColumn(_status, 2);
        content.Children.Add(_status);

        var body = new Grid();
        body.Children.Add(_selectedBar);
        var padded = new Border
        {
            Padding = new Thickness(11, 6, 9, 6),
            Child = content,
        };
        body.Children.Add(padded);

        _card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = body,
        };

        Content = _card;
        IsTabStop = false;
        AutomationProperties.SetName(this, $"{title} · {repo}");

        _card.PointerEntered += (_, _) => { _pointerOver = true; ApplyVisual(); };
        _card.PointerExited += (_, _) => { _pointerOver = false; ApplyVisual(); };
        _card.PointerPressed += (_, _) => Select();
    }

    internal string Repo { get; }
    internal string Title { get; }
    internal string Summary { get; }
    internal bool Installed { get; }
    internal bool Deployable { get; }
    internal bool Buildable { get; }
    internal int Stars { get; }

    internal bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            ApplyVisual();
        }
    }

    internal void ApplyStatusText(string status)
    {
        _status.Text = status;
        AutomationProperties.SetName(this, $"{Title} · {Repo} · {status}");
    }

    internal void SetIcon(string path)
    {
        var image = LauncherRepositoryPicker.LoadIcon(path);
        if (image is null)
        {
            _icon.Visibility = Visibility.Collapsed;
            _iconFallback.Visibility = Visibility.Visible;
            return;
        }
        _icon.Source = image;
        _icon.Visibility = Visibility.Visible;
        _iconFallback.Visibility = Visibility.Collapsed;
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _surfaceBrush = surface;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;

        _title.Foreground = text;
        _summary.Foreground = muted;
        _status.Foreground = muted;
        _iconFallback.Foreground = accent;
        _iconFrame.Background = accentSoft;
        _selectedBar.Background = accent;
        ApplyVisual();
    }

    private void ApplyVisual()
    {
        if (_surfaceBrush is null || _lineBrush is null || _accentSoftBrush is null)
            return;

        _card.Background = _isSelected ? _accentSoftBrush : _surfaceBrush;
        _card.BorderBrush = _isSelected && _accentBrush is not null ? _accentBrush : _lineBrush;
        _card.Opacity = !_isSelected && !_pointerOver ? 0.94 : 1;
        _selectedBar.Opacity = _isSelected ? 1 : 0;
    }

    private void Select() => Selected?.Invoke(this, Repo);

    /// <summary>Keyboard activation for assistive tech that focuses the row container.</summary>
    protected override void OnKeyDown(KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
        {
            Select();
            args.Handled = true;
            return;
        }
        base.OnKeyDown(args);
    }
}
