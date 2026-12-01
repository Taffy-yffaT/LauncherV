using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Rebuilds the repository list after icons have been downloaded in the
/// background, so avatars appear without the user reopening the page.
/// </summary>
public sealed partial class SettingsPane
{
    internal void RefreshRepositoryIcons()
    {
        try
        {
            // Icons are resolved per call, so clearing the memo is all it takes for
            // the rebuilt rows to pick up the freshly downloaded files.
            LauncherIcons.ClearCache();
            RepositorySettingsControl.ReloadRepositoryRows();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
                                          or InvalidOperationException or ArgumentException)
        {
            LauncherLog.Write("icons", $"图标刷新失败：{error.Message}");
        }
    }
}
