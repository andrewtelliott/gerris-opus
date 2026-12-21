using Gerris.Core.Paths;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;

namespace Gerris.Desktop.Navigation;

/// <summary>
/// The files of one workspace, collected by a single background walk for the Quick Open picker. Files become visible in
/// chunks as the walk finds them; <see cref="Snapshot"/> may be taken from any thread and never copies the files already
/// found. A listing is never refreshed in place: the picker starts a new one and <see cref="Dispose"/> stops this walk.
/// </summary>
internal sealed class FileListing : IDisposable
{
    /// <summary>The most files one listing holds; a larger tree is cut and <see cref="IsTruncated"/> says so.</summary>
    public const int MaxFiles = 200_000;

    private const int ChunkSize = 1024;

    private readonly CancellationTokenSource _cancellation = new();
    private readonly Lock _gate = new();
    private readonly List<WorkspacePath[]> _chunks = [];
    private bool _finished;
    private bool _truncated;

    /// <summary>Starts the walk of <paramref name="workspace"/> on the thread pool, with the workspace's exclusions.</summary>
    public FileListing(Workspace workspace)
    {
        _ = Task.Run(() => Walk(workspace.Root, workspace.Exclusions, _cancellation.Token));
    }

    /// <summary>True once the walk has ended, whether it completed, was cut at <see cref="MaxFiles"/>, or was disposed.</summary>
    public bool IsFinished
    {
        get
        {
            lock (_gate)
            {
                return _finished;
            }
        }
    }

    /// <summary>True when the walk stopped at <see cref="MaxFiles"/> with files still unlisted.</summary>
    public bool IsTruncated
    {
        get
        {
            lock (_gate)
            {
                return _truncated;
            }
        }
    }

    /// <summary>True once <see cref="Dispose"/> has stopped the walk.</summary>
    public bool IsCancelled => _cancellation.IsCancellationRequested;

    /// <summary>The files found so far, as published chunks. Chunks are never modified after they are published.</summary>
    public IReadOnlyList<WorkspacePath[]> Snapshot()
    {
        lock (_gate)
        {
            return _chunks.ToArray();
        }
    }

    /// <summary>Stops the walk; what it found stays readable through <see cref="Snapshot"/>.</summary>
    public void Dispose()
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
    }

    private void Walk(WorkspaceRoot root, IgnoreRules exclusions, CancellationToken token)
    {
        var chunk = new List<WorkspacePath>(ChunkSize);
        var count = 0;
        try
        {
            foreach (var (path, _) in WorkspaceWalker.Files(root, exclusions))
            {
                token.ThrowIfCancellationRequested();
                if (count == MaxFiles)
                {
                    lock (_gate)
                    {
                        _truncated = true;
                    }

                    break;
                }

                chunk.Add(path);
                count++;
                if (chunk.Count == ChunkSize)
                {
                    Publish(chunk);
                }
            }

            Publish(chunk);
        }
        catch (OperationCanceledException)
        {
            // Disposed mid-walk: the listing is abandoned, so nothing more is published.
        }
        finally
        {
            lock (_gate)
            {
                _finished = true;
            }
        }
    }

    private void Publish(List<WorkspacePath> chunk)
    {
        if (chunk.Count == 0)
        {
            return;
        }

        var published = chunk.ToArray();
        chunk.Clear();
        lock (_gate)
        {
            _chunks.Add(published);
        }
    }
}
