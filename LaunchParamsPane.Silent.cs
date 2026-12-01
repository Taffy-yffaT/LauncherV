using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Launch params → silent launch. Some ports ship a GUI launcher that only wraps
/// the real engine (ScarlettPort.exe spawns runtime/ScarlettPort-Runtime.exe).
/// This card detects the real entry point so the game starts without the wrapper
/// window, and lets the user re-detect, pick an executable by hand, or reset.
/// </summary>
public sealed partial class LaunchParamsPane
{
    private SilentPlan? _silentPlan;
    private bool _silentBusy;
    private CancellationTokenSource _silentLifetime = new();

    /// <summary>Localisation for the silent-launch card.</summary>
    private void ApplySilentLocalization()
    {
        SilentTitle.Text = _loc("silentTitle");
        SilentHint.Text = _loc("silentHint");
        SilentDetectButton.Content = _loc("silentDetect");
        SilentPickButton.Content = _loc("silentPick");
        SilentResetButton.Content = _loc("silentReset");
        AutomationProperties.SetName(SilentToggle, _loc("silentTitle"));
        AutomationProperties.SetName(SilentDetectButton, _loc("silentDetect"));
        AutomationProperties.SetName(SilentPickButton, _loc("silentPick"));
        AutomationProperties.SetName(SilentResetButton, _loc("silentReset"));
    }

    private void RefreshSilent()
    {
        var settings = LauncherRuntime.Settings;
        SilentToggle.IsOn = settings.Launch.Silent;

        string repo = settings.Ui.SelectedRepo;
        var installed = LauncherRuntime.InstalledFor(repo);
        bool hasPort = repo.Length > 0 && installed is not null;

        SilentDetectButton.IsEnabled = hasPort && !_silentBusy;
        SilentPickButton.IsEnabled = hasPort && !_silentBusy;
        SilentResetButton.IsEnabled = hasPort && !_silentBusy &&
                                      settings.Launch.SilentOverrides.ContainsKey(repo);

        if (!hasPort)
        {
            SilentPlanText.Text = _loc("silentNoPort");
            SilentReasonText.Visibility = Visibility.Collapsed;
            return;
        }

        if (settings.Launch.SilentOverrides.TryGetValue(repo, out var manual) && manual.Exe.Length > 0)
        {
            string args = string.Join(' ', manual.ArgsTemplate);
            SilentPlanText.Text = string.Format(_loc("silentManualFormat"), manual.Exe, args);
            SilentReasonText.Visibility = Visibility.Collapsed;
            return;
        }

        if (_silentPlan is { } plan)
        {
            SilentPlanText.Text = plan.Ok
                ? string.Format(_loc("silentPlanFormat"), plan.Exe, string.Join(' ', plan.Args), plan.Strategy)
                : string.Format(_loc("silentFailedFormat"), plan.Reason);
            SilentReasonText.Text = plan.Note;
            SilentReasonText.Visibility = plan.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        SilentPlanText.Text = _loc("silentNotDetected");
        SilentReasonText.Visibility = Visibility.Collapsed;
    }

    private async void SilentDetect_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (_silentBusy || repo.Length == 0 || LauncherRuntime.InstalledFor(repo) is not { } installed)
            return;

        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is null)
            return;

        _silentBusy = true;
        SilentPlanText.Text = _loc("silentDetecting");
        SilentReasonText.Visibility = Visibility.Collapsed;
        RefreshSilent();
        try
        {
            string exe = LauncherLaunch.ResolvePortExe(adapter, installed);
            if (exe.Length == 0 || !File.Exists(exe))
            {
                _silentPlan = new SilentPlan { Reason = _loc("silentNoExe") };
                return;
            }

            _silentPlan = await LauncherHeadless.DetectAsync(installed.PortDir, exe, adapter, _silentLifetime.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException
                                          or System.ComponentModel.Win32Exception)
        {
            _silentPlan = new SilentPlan { Reason = error.Message };
        }
        finally
        {
            _silentBusy = false;
            RefreshSilent();
        }
    }

    private async void SilentPick_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (_silentBusy || repo.Length == 0 || LauncherRuntime.InstalledFor(repo) is not { } installed)
            return;

        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
            };
            picker.FileTypeFilter.Add(".exe");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSingleFileAsync();
            if (file is null)
                return;

            string relative = Path.GetRelativePath(installed.PortDir, file.Path);
            settings.Launch.SilentOverrides[repo] = new SilentOverride { Exe = relative, ArgsTemplate = [] };
            LauncherRuntime.Save();
            _silentPlan = null;
            RefreshSilent();
            UpdatePreview();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            SilentPlanText.Text = string.Format(_loc("silentFailedFormat"), error.Message);
        }
    }

    private void SilentReset_Click(object sender, RoutedEventArgs args)
    {
        string repo = LauncherRuntime.Settings.Ui.SelectedRepo;
        if (repo.Length == 0)
            return;
        LauncherRuntime.Settings.Launch.SilentOverrides.Remove(repo);
        LauncherRuntime.Save();
        _silentPlan = null;
        RefreshSilent();
        UpdatePreview();
    }

    private void Silent_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Launch.Silent = SilentToggle.IsOn;
        LauncherRuntime.Save();
        UpdatePreview();
    }
}
