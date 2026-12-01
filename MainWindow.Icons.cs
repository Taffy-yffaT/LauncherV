using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Icon warm-up. The catalogue has 65 repositories; resolving every icon at once
/// would open 65 sockets and stall the list, so the source launcher walks them in
/// a small parallel window and repaints as each one lands. This mirrors that.
/// </summary>
public sealed partial class MainWindow
{
    private const int IconPrefetchConcurrency = 6;
    private CancellationTokenSource? _iconPrefetchAction;
    private int _iconPrefetchGeneration;

    private void StartIconPrefetch()
    {
        _iconPrefetchAction?.Cancel();
        _iconPrefetchAction?.Dispose();
        _iconPrefetchAction = new CancellationTokenSource();
        var token = _iconPrefetchAction.Token;
        int generation = ++_iconPrefetchGeneration;

        var repos = LauncherRuntime.Catalog.Projects()
            .Where(project => !string.IsNullOrWhiteSpace(project.Repo))
            .Select(project => (project.Repo, project.Logo))
            .DistinctBy(pair => pair.Repo, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (repos.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(IconPrefetchConcurrency, IconPrefetchConcurrency);
            var tasks = repos.Select(async pair =>
            {
                if (token.IsCancellationRequested)
                    return;
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await LauncherIcons.EnsureAsync(pair.Repo, pair.Logo, token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or InvalidOperationException or HttpRequestException
                                                  or OperationCanceledException or TaskCanceledException
                                                  or System.Text.Json.JsonException or UriFormatException)
                {
                    // A missing icon falls back to initials; never fail the warm-up.
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (token.IsCancellationRequested || _closed || generation != _iconPrefetchGeneration)
                return;

            _appearanceDispatcher?.TryEnqueue(() =>
            {
                if (_closed || generation != _iconPrefetchGeneration)
                    return;
                PreferencesPane.RefreshRepositoryIcons();
            });
        }, CancellationToken.None);
    }

    private void DisposeIconPrefetch()
    {
        _iconPrefetchAction?.Cancel();
        _iconPrefetchAction?.Dispose();
        _iconPrefetchAction = null;
        _iconPrefetchGeneration++;
    }
}
