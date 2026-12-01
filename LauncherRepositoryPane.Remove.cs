using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Port uninstall. LauncherDeploy.Remove existed but had no caller, so an installed
/// port could never be taken off disk from the UI. This adds a per-row uninstall
/// button (only for installed rows) with a confirm dialog offering to delete files.
/// </summary>
public sealed partial class LauncherRepositoryPane
{
    private void AddUninstallButton(RepositoryRow row, CatalogProject project)
    {
        var uninstall = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Content = new FontIcon
            {
                Glyph = "\uE74D",
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
            },
        };
        ToolTipService.SetToolTip(uninstall, Get("repositoryRemoveTooltip"));
        AutomationProperties.SetName(uninstall, $"{Get("repositoryRemoveTooltip")} · {row.NameText.Text}");
        string repo = project.Repo;
        uninstall.Click += (_, _) => _ = RemovePortAsync(repo, row.NameText.Text);
        Grid.SetColumn(uninstall, 2);
        row.Actions.Children.Add(uninstall);
        _focusStops.Add(uninstall);
    }

    private async Task RemovePortAsync(string repo, string title)
    {
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is null)
            return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Get("repositoryRemoveTitle"),
            Content = string.Format(Get("repositoryRemoveBody"), title, installed.PortDir),
            PrimaryButtonText = Get("repositoryRemoveFilesAction"),
            SecondaryButtonText = Get("repositoryRemoveKeepAction"),
            CloseButtonText = Get("cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        var answer = await dialog.ShowAsync();
        if (answer is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
            return;

        bool deleteFiles = answer == ContentDialogResult.Primary;
        try
        {
            if (LauncherDeploy.Remove(repo, deleteFiles))
            {
                ShowSavesNoticeText(string.Format(
                    Get(deleteFiles ? "repositoryRemoveDoneFiles" : "repositoryRemoveDone"), title));
                BuildRepositoryRows();
            }
            else
            {
                ShowSavesNoticeText(Get("repositoryRemoveFailed"));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException)
        {
            ShowSavesNoticeText(error.Message);
        }
    }
}
