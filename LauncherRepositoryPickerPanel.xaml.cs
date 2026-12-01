using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

/// <summary>
/// The repository chooser overlay. It replaces the stock ComboBox drop-down with a
/// sheet that shows each project's icon, name and archive summary, and adds search
/// plus a deploy-state filter. Rows come from the vi.ramirinko.top engineering
/// archive joined with the adapter registry, so the list works offline too.
/// </summary>
public sealed partial class LauncherRepositoryPickerPanel : UserControl
{
    internal sealed record PickerItem(
        string Repo,
        string Title,
        string Summary,
        string IconPath,
        bool Installed,
        bool Deployable,
        bool Buildable,
        int Stars,
        string Version);

    private enum PickerFilter
    {
        All,
        Deployed,
        Available,
        Buildable
    }

    private static readonly PickerFilter[] Filters =
        [PickerFilter.All, PickerFilter.Deployed, PickerFilter.Available, PickerFilter.Buildable];

    private readonly List<PickerItem> _items = [];
    private LauncherText _text = null!;
    private PickerFilter _filter = PickerFilter.All;
    private bool _rebuilding;

    internal event EventHandler<string>? RepositoryChosen;
    internal event EventHandler? Dismissed;

    public LauncherRepositoryPickerPanel()
    {
        InitializeComponent();
    }

    internal string SelectedRepo { get; private set; } = string.Empty;

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        SearchBox.PlaceholderText = _text.Get("repositoryPickerSearch");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        RefreshFilterLabel();
        RebuildRows();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        Resources["PanelSurfaceBrush"] = surface;
        Resources["PanelLineBrush"] = line;
        Resources["PanelTextBrush"] = text;
        Resources["PanelMutedBrush"] = muted;
        Resources["PanelAccentBrush"] = accent;
        Resources["PanelAccentSoftBrush"] = accentSoft;
        Sheet.Background = surface;
        Sheet.BorderBrush = line;
        SummaryText.Foreground = muted;
        UpdatedText.Foreground = muted;
        foreach (var row in RowsPanel.Children.OfType<LauncherRepositoryPickerRow>())
            row.ApplyPalette(surface, line, text, muted, accent, accentSoft);
    }

    /// <summary>Rebuild the item source from the catalogue, keeping the current selection.</summary>
    internal void Load(string? preferredRepo)
    {
        var catalog = LauncherRuntime.Catalog;
        var projects = catalog.Projects();
        var summary = catalog.Summary();

        _items.Clear();
        foreach (var project in projects)
        {
            _items.Add(new PickerItem(
                project.Repo,
                project.Title.Length > 0 ? project.Title : project.Repo,
                project.Summary.Length > 0 ? project.Summary : project.StatusLabel,
                project.IconPath,
                project.Installed,
                project.Deployable,
                project.Buildable,
                project.Stars,
                project.InstalledVersion));
        }

        if (preferredRepo is { Length: > 0 } &&
            _items.Any(item => Same(item.Repo, preferredRepo)))
            SelectedRepo = preferredRepo;
        else if (SelectedRepo.Length == 0 || !_items.Any(item => Same(item.Repo, SelectedRepo)))
            SelectedRepo = FirstSelectable();

        SummaryText.Text = string.Format(CultureInfo.CurrentCulture,
            _text.Get("repositoryPickerSummary"), summary.Total, summary.Deployable, summary.Installed);
        UpdatedText.Text = DescribeUpdatedAt(catalog);
        RebuildRows();
    }

    internal void Show(string? preferredRepo)
    {
        Load(preferredRepo);
        Visibility = Visibility.Visible;
        SearchBox.Text = string.Empty;
        RebuildRows();
        SearchBox.Focus(FocusState.Programmatic);
    }

    internal void Dismiss()
    {
        if (Visibility != Visibility.Visible)
            return;
        Visibility = Visibility.Collapsed;
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private string FirstSelectable()
    {
        var installed = _items.FirstOrDefault(item => item.Installed);
        if (installed is not null)
            return installed.Repo;
        var deployable = _items.Where(item => item.Deployable)
            .OrderByDescending(item => item.Stars)
            .FirstOrDefault();
        return deployable?.Repo ?? _items.FirstOrDefault()?.Repo ?? string.Empty;
    }

    private bool MatchesFilter(PickerItem item) => _filter switch
    {
        PickerFilter.Deployed => item.Installed,
        PickerFilter.Available => item.Deployable && !item.Installed,
        PickerFilter.Buildable => item.Buildable,
        _ => item.Deployable || item.Installed || item.Buildable
    };

    private static bool MatchesSearch(PickerItem item, string query) =>
        query.Length == 0 ||
        item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Repo.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Summary.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void RebuildRows()
    {
        if (_text is null)
            return;

        _rebuilding = true;
        RowsPanel.Children.Clear();

        string query = SearchBox.Text?.Trim() ?? string.Empty;
        var visible = _items
            .Where(item => MatchesFilter(item) && MatchesSearch(item, query))
            .OrderByDescending(item => item.Installed)
            .ThenByDescending(item => item.Stars)
            .ThenBy(item => item.Repo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (visible.Count == 0)
        {
            RowsPanel.Children.Add(new TextBlock
            {
                Text = _text.Get("repositoryPickerEmpty"),
                FontSize = 11,
                Foreground = (Brush)Resources["PanelMutedBrush"],
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 16, 6, 16),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }
        else
        {
            foreach (var item in visible)
            {
                var row = new LauncherRepositoryPickerRow(item.Repo, item.Title, item.Summary, item.Installed,
                    item.Deployable, item.Buildable, item.Stars)
                {
                    IsSelected = Same(item.Repo, SelectedRepo),
                };
                row.ApplyPalette((Brush)Resources["PanelSurfaceBrush"], (Brush)Resources["PanelLineBrush"],
                    (Brush)Resources["PanelTextBrush"], (Brush)Resources["PanelMutedBrush"],
                    (Brush)Resources["PanelAccentBrush"], (Brush)Resources["PanelAccentSoftBrush"]);
                row.ApplyStatusText(DescribeStatus(item));
                row.SetIcon(item.IconPath);
                row.Selected += RepositoryRow_Selected;
                RowsPanel.Children.Add(row);
            }
        }

        _rebuilding = false;
    }

    private string DescribeStatus(PickerItem item)
    {
        if (item.Installed)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), item.Version);
        if (item.Deployable)
            return item.Stars > 0
                ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowAvailable"), item.Stars)
                : _text.Get("repositoryRowAvailableNoStars");
        if (item.Buildable)
            return _text.Get("repositoryRowBuildOnly");
        return _text.Get("repositoryRowUnavailable");
    }

    private void RepositoryRow_Selected(object? sender, string repo)
    {
        if (_rebuilding || sender is not LauncherRepositoryPickerRow)
            return;
        SelectedRepo = repo;
        Dismiss();
        RepositoryChosen?.Invoke(this, repo);
    }
    private static string DescribeUpdatedAt(LauncherCatalog catalog)
    {
        try
        {
            var meta = catalog.CacheMeta();
            if (DateTime.TryParse(meta.FetchedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                    out var fetched))
                return fetched.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
        }
        catch (Exception error) when (error is IOException or FormatException or ArgumentException)
        {
        }
        return string.Empty;
    }

    internal static ImageSource? LoadIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            if (!File.Exists(path))
                return null;
            var image = new BitmapImage { DecodePixelWidth = 64 };
            image.UriSource = new Uri(Path.GetFullPath(path));
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or UriFormatException)
        {
            return null;
        }
    }

    private void Scrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        Dismiss();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_rebuilding || _text is null)
            return;
        RebuildRows();
    }

    private void FilterButton_Click(object sender, RoutedEventArgs args)
    {
        int index = Array.IndexOf(Filters, _filter);
        _filter = Filters[(index + 1) % Filters.Length];
        RefreshFilterLabel();
        RebuildRows();
    }

    private void RefreshFilterLabel()
    {
        string key = _filter switch
        {
            PickerFilter.Deployed => "repositoryPickerFilterDeployed",
            PickerFilter.Available => "repositoryPickerFilterAvailable",
            PickerFilter.Buildable => "repositoryPickerFilterBuildable",
            _ => "repositoryPickerFilterAll"
        };
        FilterButton.Content = _text.Get(key);
        AutomationProperties.SetName(FilterButton, FilterButton.Content as string ?? string.Empty);
    }

    /// <summary>Escape closes the sheet without changing the selection.</summary>
    internal void HandleKey(Windows.System.VirtualKey key)
    {
        if (key == Windows.System.VirtualKey.Escape)
            Dismiss();
    }
}
