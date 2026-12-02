using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPane : UserControl
{
    private readonly List<RepositoryRow> _rows = [];
    private readonly List<Control> _focusStops = [];
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromMilliseconds(2600) };
    private Func<string, string> _text = FallbackText;
    private Storyboard? _sectionStoryboard;
    private Storyboard? _noticeStoryboard;
    private bool _showSaves;
    private bool _hasSelectedSection;
    private bool _reduceMotion;
    private LauncherJob? _job;
    private CancellationTokenSource? _cancellation;
    private string? _actionNoticeKey;
    private Brush _cardBrush = null!;
    private Brush _lineBrush = null!;
    private Brush _titleBrush = null!;
    private Brush _textBrush = null!;
    private Brush _mutedBrush = null!;
    private Brush _accentBrush = null!;
    private Brush _accentSoftBrush = null!;
    private Brush _onAccentSoftBrush = null!;

    public LauncherRepositoryPane()
    {
        InitializeComponent();
        _cardBrush = (Brush)Resources["RepositoryCardBrush"];
        _lineBrush = (Brush)Resources["RepositoryLineBrush"];
        _titleBrush = (Brush)Resources["RepositoryTitleBrush"];
        _textBrush = (Brush)Resources["RepositoryTextBrush"];
        _mutedBrush = (Brush)Resources["RepositoryMutedBrush"];
        _accentBrush = (Brush)Resources["RepositoryAccentBrush"];
        _accentSoftBrush = (Brush)Resources["RepositoryAccentSoftBrush"];
        _onAccentSoftBrush = (Brush)Resources["RepositoryOnAccentSoftBrush"];
        _focusStops.Add(DemoCancelButton);
        ApplyLocalization(FallbackText);
        _noticeTimer.Tick += NoticeTimer_Tick;
        InitSavesActions();
        ApplyPalette(_cardBrush, _lineBrush, _titleBrush, _textBrush, _mutedBrush,
            _accentBrush, _accentSoftBrush, _onAccentSoftBrush);
    }

    /// <summary>
    /// 仓库页没有弹出菜单（原来那个“本地操作预览”菜单已移除），所以始终为 false。
    /// SettingsPane 用它判断键盘导航是否要让位给打开中的菜单。
    /// </summary>
    internal bool IsMenuOpen => false;

    internal Control? FindHorizontalStop(Control focused, int direction)
    {
        foreach (var row in _rows)
        {
            if (row.UpdateButton is null)
                continue;
            if (ReferenceEquals(focused, row.UpdateButton) && direction > 0)
                return row.InstallButton;
            if (ReferenceEquals(focused, row.InstallButton) && direction < 0)
                return row.UpdateButton;
        }
        return null;
    }

    internal void ShowSection(bool showSaves, bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        if (_hasSelectedSection && _showSaves == showSaves)
            return;

        _sectionStoryboard?.Stop();
        _sectionStoryboard = null;
        var first = !_hasSelectedSection;
        var previousSaves = _showSaves;
        if (!first)
        {
            var selected = previousSaves ? SavesSection : RepositoriesSection;
            var hidden = previousSaves ? RepositoriesSection : SavesSection;
            selected.Visibility = Visibility.Visible;
            selected.Opacity = 1;
            hidden.Visibility = Visibility.Collapsed;
            hidden.Opacity = 1;
            (previousSaves ? SavesHeaderMotion : RepositoryHeaderMotion).Y = 0;
            (previousSaves ? RepositoryHeaderMotion : SavesHeaderMotion).Y = 0;
        }
        var incoming = showSaves ? SavesSection : RepositoriesSection;
        var incomingMotion = showSaves ? SavesHeaderMotion : RepositoryHeaderMotion;
        var outgoing = first ? null : previousSaves ? SavesSection : RepositoriesSection;
        var outgoingMotion = previousSaves ? SavesHeaderMotion : RepositoryHeaderMotion;
        _showSaves = showSaves;
        _hasSelectedSection = true;
        PaneScroller.ChangeView(null, 0, null, true);
        incoming.IsHitTestVisible = true;
        if (outgoing is not null)
            outgoing.IsHitTestVisible = false;

        if (reduceMotion)
        {
            if (outgoing is not null)
            {
                outgoing.Visibility = Visibility.Collapsed;
                outgoing.Opacity = 1;
                outgoingMotion.Y = 0;
            }
            incoming.Visibility = Visibility.Visible;
            incoming.Opacity = 1;
            incomingMotion.Y = 0;
            return;
        }

        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0;
        incomingMotion.Y = 8;
        var storyboard = new Storyboard();
        if (outgoing is not null)
        {
            AddAnimation(storyboard, outgoing, "Opacity", 1, 0, 0, 150, 0);
            AddAnimation(storyboard, outgoingMotion, "Y", 0, -5, 0, 180, 0);
        }
        AddAnimation(storyboard, incoming, "Opacity", 0, 1, first ? 0 : 65, 240, 0);
        AddAnimation(storyboard, incomingMotion, "Y", 8, 0, first ? 0 : 65, 290, 0);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_sectionStoryboard, storyboard))
                return;
            if (outgoing is not null)
            {
                outgoing.Visibility = Visibility.Collapsed;
                outgoing.Opacity = 1;
                outgoingMotion.Y = 0;
            }
            incoming.Opacity = 1;
            incomingMotion.Y = 0;
            storyboard.Stop();
            _sectionStoryboard = null;
        };
        _sectionStoryboard = storyboard;
        storyboard.Begin();
    }

    internal void ApplyLocalization(Func<string, string> text)
    {
        _text = text ?? FallbackText;
        RepositoryHeading.Text = Get("repositoryHeading");
        RepositoryDescription.Text = Get("repositoryDescription");
        DemoBannerTitle.Text = Get("repositoryDemoBannerTitle");
        DemoBannerBody.Text = Get("repositoryDemoBannerBody");
        // 空状态文案：标题 + 正文拼一行，复用原有两条 key，不再有“可用仓库”卡片。
        RepositoryEmptyText.Text = $"{Get("repositoryLocalEmptyTitle")}：{Get("repositoryLocalEmptyBody")}";
        CandidatesHeading.Text = Get("repositoryCandidatesHeading");
        CandidatesDescription.Text = Get("repositoryCandidatesDescription");
        DemoProgressTitle.Text = Get("repositoryDemoProgressTitle");
        DemoCancelText.Text = Get("repositoryDemoCancel");
        AutomationProperties.SetName(DemoCancelButton, DemoCancelText.Text);
        SavesHeading.Text = Get("savesHeading");
        SavesDescription.Text = Get("savesDescription");
        SavesUnavailableTitle.Text = Get("savesUnavailableTitle");
        SavesUnavailableBody.Text = Get("savesUnavailableBody");
        SavesEmptyTitle.Text = Get("savesEmptyTitle");
        SavesEmptyBody.Text = Get("savesEmptyBody");
        SavesBrowseButton.Content = Get("savesBrowsePreviewAction");
        SavesBackupButton.Content = Get("savesBackupAction");
        SavesRefreshButton.Content = Get("savesRefreshAction");
        SavesImportButton.Content = Get("savesImportAction");
        SavesExportButton.Content = Get("savesExportAction");
        SavesRestoreButton.Content = Get("savesRestoreAction");
        SavesActionNoticeText.Text = string.Empty;

        foreach (var row in _rows)
        {
            ToolTipService.SetToolTip(row.InstallButton, Get("repositoryInstallTooltip"));
            AutomationProperties.SetName(row.InstallButton,
                $"{Get("repositoryInstallTooltip")} · {row.Name}");
            if (row.UpdateButton is not null)
            {
                row.UpdateButton.Content = Get("repositoryUpdatePreviewAction");
                ToolTipService.SetToolTip(row.UpdateButton, Get("repositoryUpdatePreviewTooltip"));
                AutomationProperties.SetName(row.UpdateButton,
                    $"{Get("repositoryUpdatePreviewAction")} · {Get("repositoryUpdatePreviewTooltip")}");
            }
        }
        if (_actionNoticeKey is not null)
            ActionNoticeText.Text = Get(_actionNoticeKey);
    }

    internal void ApplyPalette(Brush card, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush onAccentSoft)
    {
        _cardBrush = card;
        _lineBrush = line;
        _titleBrush = title;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;
        _onAccentSoftBrush = onAccentSoft;

        RepositoryHeading.Foreground = title;
        RepositoryDescription.Foreground = muted;
        DemoBanner.Background = accentSoft;
        DemoBanner.BorderBrush = line;
        DemoBannerTitle.Foreground = onAccentSoft;
        DemoBannerBody.Foreground = onAccentSoft;
        DemoBannerIcon.Foreground = onAccentSoft;
        foreach (var button in new[]
                 {
                     SavesBrowseButton, SavesBackupButton, SavesRefreshButton,
                     SavesImportButton, SavesExportButton, SavesRestoreButton,
                 })
        {
            button.Background = accentSoft;
            button.Foreground = onAccentSoft;
            SetFocusBrushes(button, accent, accentSoft);
        }
        SavesActionNoticeText.Foreground = accent;
        CandidatesHeading.Foreground = title;
        CandidatesDescription.Foreground = muted;
        RepositoryEmptyText.Foreground = muted;
        DemoProgressCard.Background = card;
        DemoProgressCard.BorderBrush = line;
        DemoProgressTitle.Foreground = text;
        DemoProgressStep.Foreground = muted;
        DemoProgressPercent.Foreground = accent;
        DemoProgressBar.Foreground = accent;
        DemoCancelButton.BorderBrush = line;
        DemoCancelButton.Foreground = muted;
        ActionNotice.Background = accentSoft;
        ActionNotice.BorderBrush = line;
        ActionNoticeText.Foreground = onAccentSoft;
        SavesHeading.Foreground = title;
        SavesDescription.Foreground = muted;
        SavesStatusCard.Background = card;
        SavesStatusCard.BorderBrush = line;
        SavesUnavailableTitle.Foreground = text;
        SavesUnavailableBody.Foreground = muted;
        SavesIcon.Foreground = accent;
        SavesEmptyCard.Background = card;
        SavesEmptyCard.BorderBrush = line;
        SavesEmptyTitle.Foreground = muted;
        SavesEmptyBody.Foreground = muted;

        foreach (var row in _rows)
        {
            row.Card.Background = card;
            row.Card.BorderBrush = line;
            row.NameText.Foreground = text;
            row.Status.Foreground = muted;
            row.ApplyIconPalette(accentSoft, accent);
            row.ApplyChipPalette(accentSoft, accent);
            row.InstallButton.Background = accentSoft;
            row.InstallIcon.Foreground = onAccentSoft;
            if (row.UpdateButton is not null)
            {
                row.UpdateButton.Background = accentSoft;
                row.UpdateButton.Foreground = onAccentSoft;
                SetFocusBrushes(row.UpdateButton, accent, accentSoft);
            }
            row.DemoStatus.Foreground = accent;
            row.DemoBar.Foreground = accent;
            SetFocusBrushes(row.InstallButton, accent, accentSoft);
        }
        SetFocusBrushes(DemoCancelButton, accent, accentSoft);
    }

    internal Control[] FocusStops() => _showSaves ? [SavesBrowseButton, SavesBackupButton, SavesRefreshButton]
        : _focusStops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible && control.IsTabStop).ToArray();

    /// <summary>Re-resolve icons and rebuild the list without reopening the page.</summary>
    internal void ReloadRepositoryRows()
    {
        if (!IsLoaded)
            return;
        BuildRepositoryRows();
    }

    private void BuildRepositoryRows()
    {
        RepositoryListPanel.Children.Clear();
        _rows.Clear();
        _focusStops.RemoveAll(control => control is Button button && button != DemoCancelButton);

        var catalog = LauncherRuntime.Catalog;
        // 只列可部署的仓库（适配清单声明了可直接部署的构建产物），不再混入仅编译或未适配的档案条目。
        var projects = catalog.DeployableProjects().Take(24).ToList();
        // “可用仓库”卡片已删除：没有可部署项目时只在列表位置留一行轻提示。
        RepositoryEmptyText.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var project in projects)
        {
            var row = new RepositoryRow(project.Repo, false, project.Brands, project.IconPath);
            row.NameText.Text = project.Title.Length > 0 ? project.Title : project.Repo;
            row.Status.Text = DescribeProject(project);
            row.ApplyIconPalette(_accentSoftBrush, _accentBrush);
            row.ApplyChipPalette(_accentSoftBrush, _accentBrush);
            if (project.Installed)
            {
                row.DemoStatus.Visibility = Visibility.Visible;
                row.DemoStatus.Text = string.Format(Get("repositoryInstalledFormat"), project.InstalledVersion);
            }
            ToolTipService.SetToolTip(row.InstallButton, Get("repositoryInstallTooltip"));
            AutomationProperties.SetName(row.InstallButton, $"{Get("repositoryInstallTooltip")} · {row.NameText.Text}");
            var captured = project;
            row.InstallButton.Click += (_, _) => StartInstall(captured, row);
            if (project.Installed)
                AddUninstallButton(row, captured);
            row.RootGrid.SizeChanged += (_, args) => ConfigureResponsiveRow(row, args.NewSize.Width);
            RepositoryListPanel.Children.Add(row.Card);
            _rows.Add(row);
            _focusStops.Add(row.InstallButton);
        }
    }

    private string DescribeProject(CatalogProject project)
    {
        if (project.Installed)
            return string.Format(Get("repositoryRowInstalled"), project.InstalledVersion);
        var adapter = LauncherRuntime.AdapterFor(project.Repo);
        if (adapter is null)
            return Get("repositoryStatusUnknown");
        if (!adapter.Deployable)
            return adapter.SkipReason.Length > 0 ? adapter.SkipReason : Get("repositoryRowUnavailable");
        return project.Stars > 0
            ? string.Format(Get("repositoryRowAvailable"), project.Stars)
            : Get("repositoryRowAvailableNoStars");
    }

    private static void ConfigureResponsiveRow(RepositoryRow row, double width)
    {
        var narrow = width < 315;
        Grid.SetRow(row.Actions, narrow ? 1 : 0);
        Grid.SetColumn(row.Actions, narrow ? 1 : 2);
        Grid.SetColumnSpan(row.Actions, narrow ? 2 : 1);
        row.Actions.HorizontalAlignment = narrow ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        Grid.SetColumnSpan(row.Main, narrow ? 2 : 1);
    }

    /// <summary>Deploy a repository for real: fetch the release, extract, switch, record.</summary>
    private async void StartInstall(CatalogProject project, RepositoryRow row)
    {
        if (_job is not null)
            return;

        var adapter = LauncherRuntime.AdapterFor(project.Repo);
        if (adapter is null)
        {
            ShowActionNotice("repositoryActionUnavailable");
            return;
        }

        var settings = LauncherRuntime.Settings;
        settings.Ui.SelectedRepo = project.Repo;
        LauncherRuntime.Save();

        _cancellation = new CancellationTokenSource();
        _job = LauncherRuntime.Jobs.Start("deploy", project.Repo, project.Repo);
        DemoProgressCard.Visibility = Visibility.Visible;
        DemoProgressCard.Opacity = 1;
        DemoProgressMotion.Y = 0;
        DemoProgressBar.Value = 0;
        DemoProgressPercent.Text = "0%";
        DemoProgressStep.Text = Get("repositoryDemoStepPreparing");
        DemoCancelButton.Visibility = Visibility.Visible;
        DemoCancelButton.IsEnabled = true;
        row.DemoStatus.Visibility = Visibility.Visible;
        row.DemoBar.Visibility = Visibility.Visible;
        row.DemoBar.Value = 0;
        row.DemoStatus.Text = Get("repositoryDemoStepPreparing");
        row.InstallButton.IsEnabled = false;

        var job = _job;
        var currentRow = row;
        job.Changed += changed => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_job, changed))
                return;
            var progress = changed.Snapshot().Progress;
            double percent = Math.Clamp(progress.Percent, 0, 100);
            string step = progress.Detail.Length > 0 ? progress.Detail : progress.Phase;
            DemoProgressBar.Value = percent;
            DemoProgressPercent.Text = $"{(int)percent}%";
            DemoProgressStep.Text = step.Length > 0 ? step : Get("repositoryDemoStepPreparing");
            AutomationProperties.SetName(DemoProgressBar, string.Format(Get("repositoryDemoProgressAutomationFormat"), (int)percent));
            currentRow.DemoBar.Value = percent;
            currentRow.DemoStatus.Text = step.Length > 0 ? $"{percent:0}% · {step}" : Get("repositoryDemoStepPreparing");
        });

        try
        {
            var outcome = await LauncherDeploy.DeployAsync(job, adapter, LauncherRuntime.Catalog, true, _cancellation.Token)
                .ConfigureAwait(true);
            if (!ReferenceEquals(_job, job))
                return;

            if (outcome.Ok && outcome.Port is { } port)
            {
                job.SetProgress(100, "完成", port.PortDir);
                DemoProgressStep.Text = string.Format(Get("repositoryDeployDone"), port.Version);
                currentRow.DemoStatus.Text = string.Format(Get("repositoryInstalledFormat"), port.Version);
                currentRow.InstallIcon.Glyph = "\uE73E";
            }
            else
            {
                DemoProgressStep.Text = outcome.Skipped
                    ? string.Format(Get("repositoryDeploySkipped"), outcome.Error ?? string.Empty)
                    : string.Format(Get("repositoryDeployFailed"), outcome.Error ?? string.Empty);
                currentRow.DemoStatus.Text = DemoProgressStep.Text;
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_job, job))
            {
                DemoProgressStep.Text = Get("repositoryDemoStepStopped");
                currentRow.DemoStatus.Text = Get("repositoryDemoStepStopped");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or HttpRequestException or InvalidDataException)
        {
            if (ReferenceEquals(_job, job))
            {
                DemoProgressStep.Text = string.Format(Get("repositoryDeployFailed"), error.Message);
                currentRow.DemoStatus.Text = DemoProgressStep.Text;
            }
        }
        finally
        {
            if (ReferenceEquals(_job, job))
            {
                job.Finish();
                _job = null;
                _cancellation?.Dispose();
                _cancellation = null;
                DemoCancelButton.Visibility = Visibility.Collapsed;
                currentRow.InstallButton.IsEnabled = true;
                BuildRepositoryRows();
                ShowActionNotice("repositoryDeployRecorded");
            }
        }
    }

    private void DemoCancelButton_Click(object sender, RoutedEventArgs args)
    {
        if (_job is null)
            return;
        _job.Cancel();
        _cancellation?.Cancel();
        DemoProgressStep.Text = Get("repositoryDemoStepStopped");
    }

    private void SavesBrowseButton_Click(object sender, RoutedEventArgs args)
    {
        _ = PickSavesFolderAsync();
    }

    private async Task PickSavesFolderAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
                return;
            LauncherRuntime.Settings.Saves.Dir = folder.Path;
            LauncherRuntime.Save();
            RefreshSaves();
            ShowSavesNotice("savesBrowseDone");
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            ShowSavesNoticeText(error.Message);
        }
    }

    private void SavesBackup_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        try
        {
            var result = LauncherSaves.Backup(settings);
            if (result.Ok)
            {
                LauncherSaves.PruneBackups(LauncherSaves.BackupDirOf(settings), settings.Saves.KeepBackups);
                RefreshSaves();
                ShowSavesNotice("savesBackupDone");
            }
            else
            {
                ShowSavesNoticeText(result.Error ?? string.Empty);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowSavesNoticeText(error.Message);
        }
    }

    private void SavesRefresh_Click(object sender, RoutedEventArgs args) => RefreshSaves();

    /// <summary>Rebuild the saves section from the real save roots and slots.</summary>
    internal void RefreshSaves()
    {
        SavesSlotsPanel.Children.Clear();
        var settings = LauncherRuntime.Settings;
        var roots = LauncherSaves.DiscoverRoots();
        var slots = new List<(SaveRoot Root, SaveSlot Slot)>();
        foreach (var root in roots)
        {
            try
            {
                foreach (var slot in LauncherSaves.ListSlots(root.SavesDir))
                    slots.Add((root, slot));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
        }

        SavesEmptyCard.Visibility = slots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavesEmptyTitle.Text = roots.Count == 0 ? Get("savesUnavailableTitle") : Get("savesEmptyTitle");
        SavesEmptyBody.Text = roots.Count == 0 ? Get("savesUnavailableBody") : Get("savesEmptyBody");

        foreach (var (root, slot) in slots.Take(30))
        {
            var card = new Border
            {
                Padding = new Thickness(13, 11, 13, 11),
                BorderThickness = new Thickness(1),
                BorderBrush = _lineBrush,
                Background = _cardBrush,
                CornerRadius = new CornerRadius(7),
            };
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var stack = new StackPanel { Spacing = 3 };
            stack.Children.Add(new TextBlock
            {
                Text = slot.Title.Length > 0 ? slot.Title : slot.Id,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = _textBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            stack.Children.Add(new TextBlock
            {
                Text = $"{root.Label} · {slot.ModifiedLabel} · {slot.SizeLabel}",
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            grid.Children.Add(stack);

            var open = new Button
            {
                Content = Get("savesRevealAction"),
                MinHeight = 30,
                Padding = new Thickness(10, 3, 10, 3),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = _accentSoftBrush,
                Foreground = _onAccentSoftBrush,
            };
            string dir = slot.Dir;
            open.Click += (_, _) => LauncherPaths.RevealInExplorer(dir);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            bool isActive = string.Equals(ActiveSlotForCurrentRepo(), slot.Id, StringComparison.OrdinalIgnoreCase);
            var mark = new Button
            {
                Content = Get(isActive ? "savesActiveAction" : "savesSetActiveAction"),
                MinHeight = 30,
                Padding = new Thickness(10, 3, 10, 3),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = _accentSoftBrush,
                Foreground = _onAccentSoftBrush,
                IsEnabled = !isActive,
            };
            string slotId = slot.Id;
            mark.Click += (_, _) => MarkActiveSlot(slotId);
            AutomationProperties.SetName(mark, $"{Get("savesSetActiveAction")} · {slot.Title}");

            var remove = new Button
            {
                Content = Get("savesDeleteAction"),
                MinHeight = 30,
                Padding = new Thickness(10, 3, 10, 3),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = _lineBrush,
                Foreground = _mutedBrush,
            };
            remove.Click += (_, _) => _ = DeleteSlotAsync(slotId);
            AutomationProperties.SetName(remove, $"{Get("savesDeleteAction")} · {slot.Title}");

            actions.Children.Add(open);
            actions.Children.Add(mark);
            actions.Children.Add(remove);
            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);
            card.Child = grid;
            SavesSlotsPanel.Children.Add(card);
        }
    }

    private void ShowSavesNotice(string key) => ShowSavesNoticeText(Get(key));

    private void ShowSavesNoticeText(string message)
    {
        SavesActionNoticeText.Text = message;
        SavesActionNoticeText.Visibility = Visibility.Visible;
        if (_reduceMotion)
        {
            SavesActionNoticeText.Opacity = 1;
            return;
        }
        AnimatePair(SavesActionNoticeText, SavesActionNoticeMotion, 0, 1, 5, 0, 0, 190);
    }

    private void ShowActionNotice(string key)
    {
        _actionNoticeKey = key;
        ActionNoticeText.Text = Get(key);
        _noticeTimer.Stop();
        _noticeStoryboard?.Stop();
        ActionNotice.Visibility = Visibility.Visible;
        if (_reduceMotion)
        {
            ActionNotice.Opacity = 1;
            ActionNoticeMotion.Y = 0;
        }
        else
        {
            ActionNotice.Opacity = 0;
            ActionNoticeMotion.Y = 5;
            AnimatePair(ActionNotice, ActionNoticeMotion, 0, 1, 5, 0, 0, 190);
        }
        _noticeTimer.Start();
    }

    private void NoticeTimer_Tick(object? sender, object args)
    {
        _noticeTimer.Stop();
        if (_reduceMotion)
        {
            ActionNotice.Visibility = Visibility.Collapsed;
            _actionNoticeKey = null;
            return;
        }

        _noticeStoryboard?.Stop();
        var storyboard = new Storyboard();
        AddAnimation(storyboard, ActionNotice, "Opacity", 1, 0, 0, 150, 0);
        AddAnimation(storyboard, ActionNoticeMotion, "Y", 0, -4, 0, 170, 0);
        storyboard.Completed += (_, _) =>
        {
            ActionNotice.Visibility = Visibility.Collapsed;
            ActionNotice.Opacity = 1;
            ActionNoticeMotion.Y = 0;
            _actionNoticeKey = null;
        };
        _noticeStoryboard = storyboard;
        storyboard.Begin();
    }

    private void Pane_Loaded(object sender, RoutedEventArgs args)
    {
        if (!_hasSelectedSection)
            ShowSection(false, _reduceMotion);
        BuildRepositoryRows();
        if (_showSaves)
            RefreshSaves();
    }

    private void Pane_Unloaded(object sender, RoutedEventArgs args)
    {
        _noticeTimer.Stop();
    }

    private static void SetFocusBrushes(Control control, Brush primary, Brush secondary)
    {
        control.FocusVisualPrimaryBrush = primary;
        control.FocusVisualSecondaryBrush = secondary;
    }

    private void AnimatePair(FrameworkElement element, TranslateTransform translation,
        double fromOpacity, double toOpacity, double fromY, double toY, int delay, int duration)
    {
        var storyboard = new Storyboard();
        AddAnimation(storyboard, element, "Opacity", fromOpacity, toOpacity, 0, duration, delay);
        AddAnimation(storyboard, translation, "Y", fromY, toY, 0, duration + 35, delay);
        if (ReferenceEquals(element, ActionNotice))
            _noticeStoryboard = storyboard;
        storyboard.Begin();
    }

    private static void AddAnimation(Storyboard storyboard, DependencyObject target, string property,
        double from, double to, int delayMilliseconds, int durationMilliseconds, int beginMilliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            BeginTime = TimeSpan.FromMilliseconds(beginMilliseconds),
            Duration = TimeSpan.FromMilliseconds(durationMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private string Get(string key)
    {
        var localized = _text(key);
        return string.IsNullOrWhiteSpace(localized) || localized == key ? FallbackText(key) : localized;
    }

    private static string FallbackText(string key) => key switch
    {
        "repositoryHeading" => "游戏仓库",
        "repositoryDescription" => "从云档案与内置清单读取仓库，按需部署到本地端口目录。",
        "repositoryDemoBannerTitle" => "部署来源",
        "repositoryDemoBannerBody" => "仓库列表来自云档案与内置适配清单；部署只下载元数据声明的发布包，写入端口目录。",
        // “可用仓库”卡片已删除；空状态复用原来的标题/正文两条 key。
        "repositoryLocalEmptyTitle" => "没有可用的仓库",
        "repositoryLocalEmptyBody" => "云档案为空且内置清单没有可部署的仓库；请在“云服务”里刷新档案。",
        "repositoryCandidatesHeading" => "支持仓库",
        "repositoryCandidatesDescription" => "候选仓库来自适配清单；更新按钮表示可检查上游发布。",
        "repositoryStatusUnknown" => "状态未知",
        "repositoryRowInstalled" => "已部署 · {0}",
        "repositoryRowAvailable" => "可部署 · {0} 星",
        "repositoryRowAvailableNoStars" => "可部署",
        "repositoryRowBuildOnly" => "仅源码编译",
        "repositoryRowUnavailable" => "暂不可部署",
        "repositoryInstalledFormat" => "已部署 · {0}",
        "repositoryInstallTooltip" => "下载并部署该仓库",
        "repositoryUpdatePreviewAction" => "更新",
        "repositoryUpdatePreviewTooltip" => "检查并安装上游更新",
        "repositoryActionUnavailable" => "该仓库没有可用的适配定义。",
        "repositoryDeployRecorded" => "部署完成，已登记为本地端口。",
        "repositoryDeployDone" => "部署完成：{0}",
        "repositoryDeployFailed" => "部署失败：{0}",
        "repositoryDeploySkipped" => "已跳过：{0}",
        "repositoryDemoProgressTitle" => "部署进度",
        "repositoryDemoCancel" => "取消部署",
        "repositoryDemoProgressAutomationFormat" => "总进度 {0}%",
        "repositoryDemoStepPreparing" => "准备中…",
        "repositoryDemoStepStopped" => "已取消。",
        "savesHeading" => "存档管理",
        "savesDescription" => "备份、导入与还原游戏存档。",
        "savesUnavailableTitle" => "未找到存档目录",
        "savesUnavailableBody" => "没有发现游戏存档目录；请手动选择存档所在文件夹。",
        "savesEmptyTitle" => "存档目录为空",
        "savesEmptyBody" => "目录存在但还没有存档槽位。",
        "savesBrowsePreviewAction" => "选择目录",
        "savesBackupAction" => "立即备份",
        "savesRefreshAction" => "刷新",
        "savesRevealAction" => "打开",
        "savesBrowseDone" => "已更新存档目录。",
        "savesBackupDone" => "备份完成。",
        _ => key
    };

    private sealed class RepositoryRow
    {
        private readonly List<(Border Frame, TextBlock Label)> _chips = [];
        private readonly Border _iconFrame;
        private readonly Image _icon;
        private readonly FontIcon _iconFallback;

        public RepositoryRow(string name, bool showUpdatePreview, IReadOnlyList<string> brands, string iconPath)
        {
            Name = name;
            Card = new Border
            {
                Padding = new Thickness(11, 9, 9, 9),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6)
            };
            RootGrid = new Grid { ColumnSpacing = 10, RowSpacing = 4 };
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(23) });
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Card.Child = RootGrid;

            // 项目图标：Image 铺满 22x22 的圆角框；档案里没有图标（或解码失败）时退回仓库字形。
            // 圆角裁剪靠外层 Border：只有 Border 会把子元素裁到 CornerRadius。
            _icon = new Image
            {
                Stretch = Stretch.UniformToFill,
                Visibility = Visibility.Collapsed,
            };
            AutomationProperties.SetAccessibilityView(_icon,
                Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            _iconFallback = new FontIcon
            {
                Glyph = RepositoryGlyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 12,
            };
            _iconFrame = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            };
            var iconHost = new Grid();
            iconHost.Children.Add(_icon);
            iconHost.Children.Add(_iconFallback);
            _iconFrame.Child = iconHost;
            // 位图解码是异步的：文件损坏时不会在 SetIcon 里抛异常，只能靠这个回调退回字形。
            _icon.ImageFailed += (_, _) => ShowFallback();
            Grid.SetRowSpan(_iconFrame, 2);
            RootGrid.Children.Add(_iconFrame);
            SetIcon(iconPath);

            Main = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(Main, 1);
            RootGrid.Children.Add(Main);
            NameText = new TextBlock
            {
                Text = name,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            Main.Children.Add(NameText);
            Status = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
            Main.Children.Add(Status);

            // 显卡品牌标签照官网的 NVIDIA / AMD / Intel 写法，标签判据来自档案 tags。
            BrandChips = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Margin = new Thickness(0, 2, 0, 0),
            };
            foreach (string brand in brands)
            {
                string label = LauncherRepositoryBrands.LabelOf(brand);
                if (label.Length == 0)
                    continue;
                var chipText = new TextBlock { Text = label, FontSize = 9 };
                var frame = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0, 4, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = chipText,
                };
                AutomationProperties.SetAccessibilityView(frame,
                    Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                _chips.Add((frame, chipText));
                BrandChips.Children.Add(frame);
            }
            BrandChips.Visibility = _chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Main.Children.Add(BrandChips);
            DemoStatus = new TextBlock { FontSize = 10, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            Main.Children.Add(DemoStatus);
            DemoBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 4, Visibility = Visibility.Collapsed };
            Main.Children.Add(DemoBar);

            Actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(Actions, 2);
            RootGrid.Children.Add(Actions);

            if (showUpdatePreview)
            {
                UpdateButton = new Button
                {
                    MinWidth = 52,
                    Height = 32,
                    Padding = new Thickness(7, 3, 7, 3),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(5)
                };
                Actions.Children.Add(UpdateButton);
            }

            InstallButton = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5)
            };
            InstallIcon = new FontIcon
            {
                Glyph = "\uE896",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14
            };
            InstallButton.Content = InstallIcon;
            Actions.Children.Add(InstallButton);


        }

        /// <summary>没有项目图标时用的仓库字形（Segoe Fluent Icons 的“库”）。</summary>
        private const string RepositoryGlyph = "\uE8B7";

        public string Name { get; }
        public Border Card { get; }
        public Grid RootGrid { get; }
        public StackPanel Main { get; }
        public StackPanel BrandChips { get; }
        public StackPanel Actions { get; }
        public TextBlock NameText { get; }
        public TextBlock Status { get; }
        public TextBlock DemoStatus { get; }
        public ProgressBar DemoBar { get; }
        public Button? UpdateButton { get; }
        public Button InstallButton { get; }
        public FontIcon InstallIcon { get; }

        internal void ApplyChipPalette(Brush background, Brush foreground)
        {
            foreach (var (frame, label) in _chips)
            {
                frame.Background = background;
                label.Foreground = foreground;
            }
        }

        /// <summary>图标框与回退字形跟随调色板：底色用柔和强调色，字形用强调色。</summary>
        internal void ApplyIconPalette(Brush background, Brush foreground)
        {
            _iconFrame.Background = background;
            _iconFallback.Foreground = foreground;
        }

        /// <summary>
        /// 载入本地图标文件；路径为空、文件不存在时直接保留回退字形。
        /// 位图解码是异步的，损坏文件由构造函数里挂的 ImageFailed 回调退回字形。
        /// </summary>
        internal void SetIcon(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                ShowFallback();
                return;
            }
            try
            {
                if (!File.Exists(path))
                {
                    ShowFallback();
                    return;
                }
                // 与仓库选择器同一个解码尺寸，列表里不需要原始分辨率的位图。
                var image = new BitmapImage { DecodePixelWidth = 48 };
                image.UriSource = new Uri(Path.GetFullPath(path));
                _icon.Source = image;
                _icon.Visibility = Visibility.Visible;
                _iconFallback.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException or UriFormatException)
            {
                ShowFallback();
            }
        }

        private void ShowFallback()
        {
            _icon.Visibility = Visibility.Collapsed;
            _iconFallback.Visibility = Visibility.Visible;
        }
    }
}
