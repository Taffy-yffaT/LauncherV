using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Source build → toolchain repair. When a build component is missing the source
/// launcher offers a one-click <c>winget</c> install; this rebuilds that list from
/// <c>LauncherBuild.InstallCommand</c> and runs it, then re-detects.
/// </summary>
public sealed partial class SourceBuildPane
{
    private static readonly (string Id, string LabelKey)[] ToolchainParts =
    [
        ("rust", "sourceBuildRust"),
        ("msvc", "sourceBuildMsvc"),
        ("sdk", "sourceBuildSdk"),
        ("git", "sourceBuildGit"),
    ];

    private void RebuildToolchainInstallers()
    {
        ToolchainInstallPanel.Children.Clear();
        if (_toolchain is not { Ready: false } report || report.Missing.Count == 0)
        {
            ToolchainInstallPanel.Visibility = Visibility.Collapsed;
            return;
        }

        bool any = false;
        foreach (var (id, labelKey) in ToolchainParts)
        {
            if (!report.Missing.Any(missing => string.Equals(missing, id, StringComparison.OrdinalIgnoreCase)))
                continue;
            var command = LauncherBuild.InstallCommand(id);
            if (command is null)
                continue;

            var (label, args, url, text) = command.Value;
            if (args.Count == 0)
                continue;
            any = true;

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = label.Length > 0 ? label : _loc(labelKey),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            stack.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 10,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(stack, 0);
            row.Children.Add(stack);

            var install = new Button
            {
                Content = _loc("sourceBuildInstall"),
                MinHeight = 30,
                Padding = new Thickness(12, 4, 12, 4),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(install, $"{_loc("sourceBuildInstall")} · {label}");
            string fileName = args[0];
            var arguments = args.Skip(1).ToList();
            install.Click += (_, _) => _ = RunInstallerAsync(fileName, arguments, label);
            Grid.SetColumn(install, 1);
            row.Children.Add(install);

            ToolchainInstallPanel.Children.Add(row);
        }
        ToolchainInstallPanel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RunInstallerAsync(string fileName, List<string> arguments, string label)
    {
        if (_job is not null)
            return;

        try
        {
            BuildStatus.Text = string.Format(_loc("sourceBuildInstalling"), label);
            var result = await LauncherProcess.RunAsync(fileName, arguments, TimeSpan.FromMinutes(30))
                .ConfigureAwait(true);
            BuildStatus.Text = result.ExitCode == 0
                ? string.Format(_loc("sourceBuildInstallDone"), label)
                : string.Format(_loc("sourceBuildInstallFailed"), label, result.ExitCode);
            // Re-probe so the missing list updates without the user pressing anything.
            _toolchain = await LauncherBuild.DetectToolchainAsync(CancellationToken.None).ConfigureAwait(true);
            UpdateToolchainText();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException
                                          or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            BuildStatus.Text = string.Format(_loc("sourceBuildInstallFailed"), label, error.Message);
        }
    }
}
