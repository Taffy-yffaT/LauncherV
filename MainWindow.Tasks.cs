using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly List<(string Id, string Label)> _moreTaskIds = [];

    private void MoreFlyout_Opening(object? sender, object args)
    {
        MoreConsoleButton.Content = _text.Get("moreConsole");
        RefreshMoreTasks();
    }

    private void MoreConsoleButton_Click(object sender, RoutedEventArgs args)
    {
        MoreButton.Flyout?.Hide();
        LauncherConsoleWindow.Show();
    }

    private void MoreCancelAllButton_Click(object sender, RoutedEventArgs args)
    {
        LauncherRuntime.Jobs.CancelAll();
        RefreshMoreTasks();
    }

    /// <summary>Mirror the job manager into the More flyout: one row per running task.</summary>
    private void RefreshMoreTasks()
    {
        MoreTasksPanel.Children.Clear();
        _moreTaskIds.Clear();

        var jobs = LauncherRuntime.Jobs.Active();
        MoreTasksPanel.Visibility = jobs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        MoreCancelAllButton.Visibility = jobs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        MoreEmptyText.Visibility = jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreCancelAllButton.Content = _text.Get("moreCancelAll");

        foreach (var job in jobs.Take(6))
        {
            var progress = job.Progress;
            var card = new Border
            {
                Padding = new Thickness(9, 7, 9, 7),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["LineBrush"],
                Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                CornerRadius = new CornerRadius(5),
            };
            var stack = new StackPanel { Spacing = 4 };
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock
            {
                Text = job.Label,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var percent = new TextBlock
            {
                Text = $"{Math.Clamp((int)progress.Percent, 0, 100)}%",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["MutedBrush"],
            };
            Grid.SetColumn(percent, 1);
            header.Children.Add(percent);
            stack.Children.Add(header);
            stack.Children.Add(new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = Math.Clamp(progress.Percent, 0, 100),
                Height = 3,
            });
            string detail = progress.Detail.Length > 0 ? progress.Detail : progress.Phase;
            if (detail.Length > 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = detail,
                    FontSize = 10,
                    Foreground = (Brush)Application.Current.Resources["MutedBrush"],
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            var cancel = new Button
            {
                Content = _text.Get("moreCancelTask"),
                MinHeight = 26,
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            string id = job.Id;
            cancel.Click += (_, _) =>
            {
                LauncherRuntime.Jobs.Cancel(id);
                RefreshMoreTasks();
            };
            AutomationProperties.SetName(cancel, $"{_text.Get("moreCancelTask")} · {job.Label}");
            stack.Children.Add(cancel);
            card.Child = stack;
            MoreTasksPanel.Children.Add(card);
            _moreTaskIds.Add((job.Id, job.Label));
        }
    }

    /// <summary>Human-readable one-line description of a job, used in the flyout header.</summary>
    private static string DescribeJob(LauncherJobSnapshot job) => job.State switch
    {
        LauncherJobState.Running => string.Format(CultureInfo.CurrentCulture, "{0:0}%", job.Progress.Percent),
        LauncherJobState.Cancelled => "cancelled",
        LauncherJobState.Failed => "failed",
        _ => "done",
    };
}
