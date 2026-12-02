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
            // 只清内存 memo：图标已经下载到磁盘，这里绝不能调 ClearCache（那会删掉刚下载的文件）。
            // 清掉 memo 后 ReloadRepositoryRows 重建行时 Resolve 会重新扫缓存目录读到新图标。
            LauncherIcons.ResetMemo();
            RepositorySettingsControl.ReloadRepositoryRows();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
                                          or InvalidOperationException or ArgumentException)
        {
            LauncherLog.Write("icons", $"图标刷新失败：{error.Message}");
        }
    }
}
