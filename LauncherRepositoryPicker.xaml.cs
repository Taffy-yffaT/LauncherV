using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// The repository selector button on the launcher shell. It renders the selected
/// project's icon, name and status, and opens <see cref="LauncherRepositoryPickerPanel"/>
/// instead of a stock ComboBox drop-down.
/// </summary>
public sealed partial class LauncherRepositoryPicker : UserControl
{
    private LauncherRepositoryPickerPanel? _panel;

    internal event EventHandler? OpenRequested;

    public LauncherRepositoryPicker()
    {
        InitializeComponent();
        SizeChanged += (_, _) => LayoutForWidth();
    }

    internal string? SelectedRepository { get; private set; }

    internal bool IsOpen => _panel is { Visibility: Visibility.Visible };

    /// <summary>Raised when the panel closes after the user picked a different project.</summary>
    internal event EventHandler? SelectionChanged;

    internal void AttachPanel(LauncherRepositoryPickerPanel panel)
    {
        _panel = panel;
        panel.Dismissed += (_, _) => Focus(FocusState.Programmatic);
        panel.RepositoryChosen += (_, _) => NotifySelectionChanged();
    }

    internal static Microsoft.UI.Xaml.Media.ImageSource? LoadIcon(string path) =>
        LauncherRepositoryPickerPanel.LoadIcon(path);

    internal void ApplyLocalization(LauncherText text)
    {
        AutomationProperties.SetName(PickerButton, text.Get("repository"));
    }

    internal void ApplyPalette(Microsoft.UI.Xaml.Media.Brush surface, Microsoft.UI.Xaml.Media.Brush line,
        Microsoft.UI.Xaml.Media.Brush text, Microsoft.UI.Xaml.Media.Brush muted,
        Microsoft.UI.Xaml.Media.Brush accent, Microsoft.UI.Xaml.Media.Brush accentSoft)
    {
        Resources["PickerSurfaceBrush"] = surface;
        Resources["PickerLineBrush"] = line;
        Resources["PickerTextBrush"] = text;
        Resources["PickerMutedBrush"] = muted;
        Resources["PickerAccentBrush"] = accent;
        Resources["PickerAccentSoftBrush"] = accentSoft;
    }

    /// <summary>Render the chosen project, or the placeholder when nothing is selected.</summary>
    internal void ShowSelection(string? repo, string title, string detail, string iconPath, string placeholder)
    {
        SelectedRepository = repo is { Length: > 0 } ? repo : null;
        if (SelectedRepository is null)
        {
            TitleText.Text = placeholder;
            DetailText.Visibility = Visibility.Collapsed;
            IconImage.Visibility = Visibility.Collapsed;
            IconFallback.Visibility = Visibility.Visible;
            return;
        }

        TitleText.Text = title.Length > 0 ? title : repo!;
        DetailText.Text = detail;
        DetailText.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var image = LauncherRepositoryPickerPanel.LoadIcon(iconPath);
        if (image is null)
        {
            IconImage.Visibility = Visibility.Collapsed;
            IconFallback.Visibility = Visibility.Visible;
            return;
        }
        IconImage.Source = image;
        IconImage.Visibility = Visibility.Visible;
        IconFallback.Visibility = Visibility.Collapsed;
    }

    private void PickerButton_Click(object sender, RoutedEventArgs args)
    {
        if (_panel is { Visibility: Visibility.Visible })
        {
            _panel.Dismiss();
            return;
        }
        OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called after the panel commits a new project so the shell can react.</summary>
    internal void NotifySelectionChanged()
    {
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LayoutForWidth()
    {
        double width = ActualWidth;
        if (width <= 0)
            return;
        DetailText.Visibility = width < 250 || DetailText.Text is not { Length: > 0 }
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    internal Control[] FocusStops() => [PickerButton];
}
