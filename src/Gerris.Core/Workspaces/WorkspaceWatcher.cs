using Gerris.Core.Paths;

namespace Gerris.Core.Workspaces;

/// <summary>
/// Watches a workspace tree and reports coalesced logical changes (<see cref="FileChangeCoalescer"/>) in batches:
/// a batch is flushed once events have been quiet for <c>quietPeriod</c>, or at the latest <c>maxDelay</c> after its
/// first event, so a continuous burst cannot starve consumers. Batches are delivered one at a time, in order.
/// Watcher buffer overflows become a <see cref="FileChangeKind.Rescan"/>. After <see cref="Dispose"/>, nothing is delivered.
/// </summary>
public sealed class WorkspaceWatcher : IDisposable
{
    private readonly WorkspaceRoot _root;
    private readonly FileSystemWatcher _watcher;
    private readonly ITimer _timer;
    private readonly TimeProvider _time;
    private readonly TimeSpan _quietPeriod;
    private readonly TimeSpan _maxDelay;
    private readonly FileChangeCoalescer _coalescer;
    private readonly Lock _gate = new();
    private readonly Lock _delivery = new();
    private long _firstPendingTimestamp;
    private DateTime _boundaryUtc;
    private bool _disposed;

    /// <exception cref="ArgumentException">The root directory no longer exists.</exception>
    /// <exception cref="IOException">The OS refused the watch (e.g. the inotify instance or watch limit on Linux).</exception>
    /// <exception cref="PlatformNotSupportedException">The platform has no file watching.</exception>
    public WorkspaceWatcher(WorkspaceRoot root, TimeSpan? quietPeriod = null, TimeSpan? maxDelay = null, TimeProvider? time = null)
    {
        _root = root;
        _time = time ?? TimeProvider.System;
        _quietPeriod = quietPeriod ?? TimeSpan.FromMilliseconds(100);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(1);
        _coalescer = new FileChangeCoalescer(root.Rules);

        // The OS watcher is what can fail (missing root, watch limits), so it comes first: a throw leaves no timer behind.
        _watcher = new FileSystemWatcher(root.Path.Value)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        _timer = _time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _watcher.Created += (_, e) => Raw(FileChangeKind.Created, e.FullPath, null);
        _watcher.Changed += (_, e) => Raw(FileChangeKind.Changed, e.FullPath, null);
        _watcher.Deleted += (_, e) => Raw(FileChangeKind.Deleted, e.FullPath, null);
        _watcher.Renamed += (_, e) => Raw(FileChangeKind.Renamed, e.FullPath, e.OldFullPath);
        _watcher.Error += (_, _) => Enqueue(new FileChange(FileChangeKind.Rescan, WorkspacePath.Root));

        // File timestamps come from the real clock, so the classification boundary does too (not the timer's TimeProvider).
        _boundaryUtc = DateTime.UtcNow;
        try
        {
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            _watcher.Dispose();
            _timer.Dispose();
            throw;
        }
    }

    /// <summary>Raised on a timer thread with each non-empty batch, never concurrently with itself.</summary>
    public event Action<IReadOnlyList<FileChange>>? Changed;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _timer.Dispose();
    }

    private void Raw(FileChangeKind kind, string fullPath, string? oldFullPath)
    {
        if (!TryRelative(fullPath, out var path))
        {
            return;
        }

        // Directory "changed" events only mean children changed; the children report themselves.
        if (kind == FileChangeKind.Changed && Directory.Exists(fullPath))
        {
            return;
        }

        if (kind == FileChangeKind.Renamed)
        {
            Enqueue(oldFullPath is not null && TryRelative(oldFullPath, out var oldPath)
                ? new FileChange(FileChangeKind.Renamed, path, oldPath)
                : new FileChange(FileChangeKind.Created, path));
            return;
        }

        Enqueue(new FileChange(kind, path));
    }

    private FileProbe Probe(WorkspacePath path)
    {
        var full = _root.Path.Append(path).Value;
        FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
        return info.Exists ? new FileProbe(true, info.CreationTimeUtc, info.LastWriteTimeUtc) : FileProbe.Missing;
    }

    private bool TryRelative(string fullPath, out WorkspacePath path)
    {
        path = WorkspacePath.Root;
        return AbsolutePath.TryParse(fullPath, _root.Rules.Style, out var absolute, out _)
            && absolute.TryGetRelativeTo(_root.Path, _root.Rules, out path)
            && !path.IsRoot;
    }

    private void Enqueue(FileChange change)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var now = _time.GetTimestamp();
            if (_coalescer.IsEmpty)
            {
                _firstPendingTimestamp = now;
            }

            _coalescer.Add(change);
            var remaining = _maxDelay - _time.GetElapsedTime(_firstPendingTimestamp, now);
            _timer.Change(remaining < _quietPeriod ? (remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining) : _quietPeriod, Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush()
    {
        lock (_delivery)
        {
            IReadOnlyList<FileChange> batch;
            lock (_gate)
            {
                if (_disposed || _coalescer.IsEmpty)
                {
                    return;
                }

                var drainedAt = DateTime.UtcNow;
                batch = _coalescer.Drain(Probe, _boundaryUtc);
                _boundaryUtc = drainedAt;
            }

            if (batch.Count > 0)
            {
                Changed?.Invoke(batch);
            }
        }
    }
}
