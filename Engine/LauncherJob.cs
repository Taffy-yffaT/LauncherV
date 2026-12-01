using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>
/// Rolling file log. One file, capped, written under a lock so a job thread and
/// the UI thread cannot interleave half lines.
/// </summary>
internal static class LauncherLog
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();
    private static bool _unavailable;

    internal static void Write(string area, string message)
    {
        if (_unavailable)
            return;
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{area}] {message}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(LauncherPaths.LogDir);
                var info = new FileInfo(LauncherPaths.LogFile);
                if (info.Exists && info.Length > MaxBytes)
                {
                    string backup = LauncherPaths.LogFile + ".1";
                    File.Move(LauncherPaths.LogFile, backup, overwrite: true);
                }
                File.AppendAllText(LauncherPaths.LogFile, line, new UTF8Encoding(false));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Logging must never take the launcher down.
                _unavailable = true;
            }
        }
    }

    internal static void Write(string area, Exception error) => Write(area, error.ToString());

    internal static string Tail(int lines = 200)
    {
        try
        {
            if (!File.Exists(LauncherPaths.LogFile))
                return string.Empty;
            var all = File.ReadAllLines(LauncherPaths.LogFile);
            int start = Math.Max(0, all.Length - Math.Max(1, lines));
            return string.Join(Environment.NewLine, all[start..]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}

internal enum LauncherJobState
{
    Running,
    Done,
    Failed,
    Cancelled,
}

internal sealed record LauncherJobLogEntry(DateTime At, string Level, string Text);

internal sealed record LauncherJobProgress(int Percent, string Phase, string Detail);

internal sealed class LauncherJobSnapshot
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Label { get; init; }
    public string Repo { get; init; } = string.Empty;
    public LauncherJobState State { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime EndedAt { get; init; }
    public LauncherJobProgress Progress { get; init; } = new(0, string.Empty, string.Empty);
    public string? Error { get; init; }
    public IReadOnlyList<LauncherJobLogEntry> Logs { get; init; } = [];
}

/// <summary>
/// One long operation (deploy / precompile / launch / build).
/// Carries progress, a capped log ring, a cancel token, and the child processes
/// it started so cancellation can kill the whole tree.
/// </summary>
internal sealed class LauncherJob
{
    private const int MaxLogLines = 4000;
    private readonly object _gate = new();
    private readonly List<LauncherJobLogEntry> _logs = [];
    private readonly List<System.Diagnostics.Process> _children = [];
    private readonly CancellationTokenSource _cancel = new();
    private LauncherJobProgress _progress = new(0, string.Empty, string.Empty);
    private LauncherJobState _state = LauncherJobState.Running;
    private DateTime _endedAt;

    private static int _counter;

    internal LauncherJob(string kind, string label, string repo = "")
    {
        Kind = kind;
        Label = label;
        Repo = repo;
        int counter = Interlocked.Increment(ref _counter);
        Id = $"{kind}-{DateTime.UtcNow.Ticks:x}-{counter}";
        StartedAt = DateTime.UtcNow;
    }

    internal string Id { get; }
    internal string Kind { get; }
    internal string Label { get; }
    internal string Repo { get; }
    internal DateTime StartedAt { get; }
    internal CancellationToken Token => _cancel.Token;
    internal LauncherJobState State { get { lock (_gate) return _state; } }
    internal bool IsRunning => State == LauncherJobState.Running;
    internal object? Result { get; private set; }

    /// <summary>Raised on any progress or log change; always on a worker thread.</summary>
    internal event Action<LauncherJob>? Changed;

    internal void Log(string line, string level = "info")
    {
        string text = (line ?? string.Empty).Replace("\r", string.Empty);
        foreach (string part in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(part))
                continue;
            lock (_gate)
            {
                _logs.Add(new LauncherJobLogEntry(DateTime.Now, level, part));
                if (_logs.Count > MaxLogLines)
                    _logs.RemoveRange(0, _logs.Count - MaxLogLines);
            }
            LauncherLog.Write($"job/{Kind}", part);
            Changed?.Invoke(this);
        }
    }

    internal void SetProgress(double percent, string? phase = null, string detail = "")
    {
        lock (_gate)
        {
            _progress = new LauncherJobProgress(
                (int)Math.Round(Math.Clamp(percent, 0, 100)),
                string.IsNullOrWhiteSpace(phase) ? _progress.Phase : phase,
                detail ?? string.Empty);
        }
        Changed?.Invoke(this);
    }

    internal void Attach(System.Diagnostics.Process process)
    {
        lock (_gate)
        {
            _children.Add(process);
            if (_state == LauncherJobState.Cancelled)
                KillTree(process);
        }
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            lock (_gate)
                _children.Remove(process);
        };
    }

    internal void Detach(System.Diagnostics.Process process)
    {
        lock (_gate)
            _children.Remove(process);
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_state != LauncherJobState.Running)
                return;
            _state = LauncherJobState.Cancelled;
            _endedAt = DateTime.UtcNow;
        }
        Log("已请求取消…", "warn");
        try { _cancel.Cancel(); }
        catch (ObjectDisposedException) { }
        System.Diagnostics.Process[] children;
        lock (_gate)
            children = [.. _children];
        foreach (var child in children)
            KillTree(child);
        Changed?.Invoke(this);
    }

    internal void Finish(LauncherJobState state = LauncherJobState.Done, object? result = null, string? error = null)
    {
        lock (_gate)
        {
            if (_state != LauncherJobState.Running)
                return;
            _state = state;
            _endedAt = DateTime.UtcNow;
            Result = result;
            if (error is not null)
                Error = error;
            if (state == LauncherJobState.Done)
                _progress = new LauncherJobProgress(100, "完成", _progress.Detail);
        }
        if (error is not null)
            Log(error, "error");
        Changed?.Invoke(this);
    }

    internal string? Error { get; private set; }

    internal void ThrowIfCancelled() => Token.ThrowIfCancellationRequested();

    internal LauncherJobSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new LauncherJobSnapshot
            {
                Id = Id,
                Kind = Kind,
                Label = Label,
                Repo = Repo,
                State = _state,
                StartedAt = StartedAt,
                EndedAt = _endedAt,
                Progress = _progress,
                Error = Error,
                Logs = _logs.Count <= 400 ? [.. _logs] : [.. _logs.GetRange(_logs.Count - 400, 400)],
            };
        }
    }

    /// <summary>Kill a process and every descendant; the child may already be gone.</summary>
    internal static void KillTree(System.Diagnostics.Process? process)
    {
        if (process is null)
            return;
        try
        {
            if (process.HasExited)
                return;
            process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException or AggregateException)
        {
        }
    }
}

/// <summary>Runs and tracks jobs; the UI subscribes to <see cref="Changed"/>.</summary>
internal sealed class LauncherJobManager
{
    private readonly ConcurrentDictionary<string, LauncherJob> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LauncherJob> _byRepo = new(StringComparer.OrdinalIgnoreCase);

    internal event Action<LauncherJob>? Changed;

    internal LauncherJob Start(string kind, string label, string repo = "")
    {
        var job = new LauncherJob(kind, label, repo);
        job.Changed += snapshot => Changed?.Invoke(snapshot);
        _jobs[job.Id] = job;
        if (!string.IsNullOrWhiteSpace(repo))
            _byRepo[repo] = job;
        job.Changed += _ =>
        {
            if (!job.IsRunning)
                _byRepo.TryRemove(new KeyValuePair<string, LauncherJob>(repo, job));
        };
        Changed?.Invoke(job);
        return job;
    }

    internal LauncherJob? Get(string id) => _jobs.TryGetValue(id, out var job) ? job : null;

    internal LauncherJob? ForRepo(string repo) =>
        _byRepo.TryGetValue(repo, out var job) && job.IsRunning ? job : null;

    internal bool Cancel(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_jobs.TryGetValue(id, out var job))
            return false;
        job.Cancel();
        return true;
    }

    internal void CancelAll()
    {
        foreach (var job in _jobs.Values)
            job.Cancel();
    }

    internal IReadOnlyList<LauncherJobSnapshot> Active() =>
        _jobs.Values.Where(job => job.IsRunning).Select(job => job.Snapshot()).ToList();

    /// <summary>
    /// The most recent job of any state. A launch usually finishes before the user opens
    /// the console, so falling back to "no job" there would hide exactly the run they
    /// want to read.
    /// </summary>
    internal LauncherJob? Latest() =>
        _jobs.Values.OrderByDescending(job => job.StartedAt).FirstOrDefault();

    internal void Prune(int keep = 40)
    {
        var finished = _jobs.Values.Where(job => !job.IsRunning)
            .OrderByDescending(job => job.StartedAt).Skip(keep).ToList();
        foreach (var job in finished)
            _jobs.TryRemove(job.Id, out _);
    }
}
