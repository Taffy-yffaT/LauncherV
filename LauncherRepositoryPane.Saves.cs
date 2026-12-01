using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Saves management: import an archive, export the current set, restore a backup,
/// mark a slot as the default that gets loaded on launch, and delete a slot.
///
/// The engine (LauncherSaves) already implements every one of these; this partial
/// wires them to buttons so the panel matches the source launcher's saves page.
/// </summary>
public sealed partial class LauncherRepositoryPane
{
    private bool _savesBusy;

    private void InitSavesActions()
    {
        SavesImportButton.Click += (_, _) => _ = ImportSavesAsync();
        SavesExportButton.Click += (_, _) => _ = ExportSavesAsync();
        SavesRestoreButton.Click += (_, _) => _ = RestoreSavesAsync();
        SavesBackupButton.Click += SavesBackup_Click;
        SavesRefreshButton.Click += SavesRefresh_Click;
        SavesBrowseButton.Click += SavesBrowseButton_Click;
    }

    private string SavesDirNow()
    {
        var settings = LauncherRuntime.Settings;
        return LauncherSaves.ResolveSavesDirFor(settings, settings.Ui.SelectedRepo);
    }

    private static async Task<string?> PickOpenFileAsync(string[] extensions, string startFolder = "")
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
        };
        foreach (string extension in extensions)
            picker.FileTypeFilter.Add(extension);
        if (startFolder.Length > 0 && Directory.Exists(startFolder))
        {
            try
            {
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
            }
        }
        if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private async Task ImportSavesAsync()
    {
        if (_savesBusy)
            return;
        try
        {
            string? archive = await PickOpenFileAsync([".zip", ".7z"]);
            if (archive is null)
                return;

            _savesBusy = true;
            ShowSavesNotice("savesImportWorking");
            var result = await LauncherSaves.ImportArchiveAsync(LauncherRuntime.Settings, archive, SavesDirNow(), null, CancellationToken.None).ConfigureAwait(true);
            ShowSavesNoticeText(result.Ok
                ? string.Format(Get("savesImportDone"), result.Imported)
                : result.Error ?? string.Empty);
            RefreshSaves();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException or InvalidDataException)
        {
            ShowSavesNoticeText(error.Message);
        }
        finally
        {
            _savesBusy = false;
        }
    }

    private async Task ExportSavesAsync()
    {
        if (_savesBusy)
            return;
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"vi-saves-{DateTime.Now:yyyyMMdd-HHmm}",
            };
            picker.FileTypeChoices.Add("ZIP", [".zip"]);
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSaveFileAsync();
            if (file is null)
                return;

            _savesBusy = true;
            var result = LauncherSaves.Export(LauncherRuntime.Settings, SavesDirNow(), file.Path);
            ShowSavesNoticeText(result.Ok
                ? string.Format(Get("savesExportDone"), result.Imported)
                : result.Error ?? string.Empty);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            ShowSavesNoticeText(error.Message);
        }
        finally
        {
            _savesBusy = false;
        }
    }

    private async Task RestoreSavesAsync()
    {
        if (_savesBusy)
            return;
        try
        {
            var settings = LauncherRuntime.Settings;
            string? archive = await PickOpenFileAsync([".zip"], LauncherSaves.BackupDirOf(settings));
            if (archive is null)
                return;

            _savesBusy = true;
            ShowSavesNotice("savesRestoreWorking");
            var result = await LauncherSaves.RestoreBackupAsync(settings, archive, SavesDirNow(), null, CancellationToken.None).ConfigureAwait(true);
            ShowSavesNoticeText(result.Ok
                ? string.Format(Get("savesRestoreDone"), result.Imported)
                : result.Error ?? string.Empty);
            RefreshSaves();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException or InvalidDataException)
        {
            ShowSavesNoticeText(error.Message);
        }
        finally
        {
            _savesBusy = false;
        }
    }

    /// <summary>Mark a slot as the default loaded on launch.</summary>
    internal void MarkActiveSlot(string slotId)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        settings.Saves.ActiveSlot = slotId;
        if (repo.Length > 0)
            settings.Saves.ActiveSlots[repo] = slotId;
        LauncherRuntime.Save();
        ShowSavesNoticeText(string.Format(Get("savesActiveDone"), slotId));
        RefreshSaves();
    }

    private async Task DeleteSlotAsync(string slotId)
    {
        var settings = LauncherRuntime.Settings;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Get("savesDeleteTitle"),
            Content = string.Format(Get("savesDeleteBody"), slotId),
            PrimaryButtonText = Get("savesDeleteConfirm"),
            CloseButtonText = Get("cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        var answer = await dialog.ShowAsync();
        if (answer != ContentDialogResult.Primary)
            return;

        try
        {
            var result = LauncherSaves.DeleteSlot(SavesDirNow(), slotId);
            if (!result.Ok)
            {
                ShowSavesNoticeText(result.Error ?? Get("savesDeleteFailed"));
                return;
            }
            if (string.Equals(settings.Saves.ActiveSlot, slotId, StringComparison.OrdinalIgnoreCase))
            {
                settings.Saves.ActiveSlot = string.Empty;
                foreach (string key in settings.Saves.ActiveSlots
                             .Where(pair => string.Equals(pair.Value, slotId, StringComparison.OrdinalIgnoreCase))
                             .Select(pair => pair.Key).ToList())
                    settings.Saves.ActiveSlots.Remove(key);
                LauncherRuntime.Save();
            }
            ShowSavesNotice("savesDeleteDone");
            RefreshSaves();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowSavesNoticeText(error.Message);
        }
    }

    private string ActiveSlotForCurrentRepo()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo.Length > 0 && settings.Saves.ActiveSlots.TryGetValue(repo, out string? perRepo) && perRepo.Length > 0)
            return perRepo;
        return settings.Saves.ActiveSlot;
    }
}
