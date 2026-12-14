using Gerris.Core.Paths;

namespace Gerris.Core.Workspaces;

public enum FileChangeKind
{
    Created,
    Changed,
    Deleted,
    Renamed,

    /// <summary>Events were lost (watcher overflow): consumers must re-list what they care about.</summary>
    Rescan,
}

/// <param name="OldPath">Previous path for <see cref="FileChangeKind.Renamed"/>.</param>
public sealed record FileChange(FileChangeKind Kind, WorkspacePath Path, WorkspacePath? OldPath = null);

/// <summary>What the file system says about a path when a batch is drained.</summary>
public readonly record struct FileProbe(bool Exists, DateTime BirthUtc, DateTime ModifiedUtc)
{
    public static FileProbe Missing => default;
}

/// <summary>
/// Turns raw watcher events into the logical net effect per path. Raw event <em>kinds</em> are not trusted for
/// creation versus modification (macOS FSEvents reports a new file as changed-then-created and repeats a stale
/// "created" flag on later writes and renames), so each path is classified when the batch is drained by probing the
/// file system against the previous drain time (<c>boundary</c>): created = a raw creation was seen and the file was
/// born after the boundary; changed = it was written after the boundary (or deleted and recreated); deleted = it is
/// gone. Renames are taken from the raw stream: chains collapse, renamed-then-deleted deletes the original path,
/// a rename whose result was born in this batch (write-temp-then-rename) is a creation, and a rename also reports
/// a change when the content was written or an existing file was replaced. An overflow becomes a single rescan.
/// Not thread-safe.
/// </summary>
public sealed class FileChangeCoalescer(PathRules rules)
{
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private long _sequence;
    private bool _rescan;

    public bool IsEmpty => _states.Count == 0 && !_rescan;

    public void Add(FileChange change)
    {
        switch (change.Kind)
        {
            case FileChangeKind.Rescan:
                _rescan = true;
                return;
            case FileChangeKind.Renamed:
                Rename(change.OldPath ?? throw new ArgumentException("A rename needs its old path.", nameof(change)), change.Path);
                return;
        }

        var key = rules.Key(change.Path);
        var state = _states.TryGetValue(key, out var existing)
            ? existing
            : new State(change.Path, change.Kind, SawCreated: false, SawWrite: false, RenamedFrom: null, ReplacedExisting: false, ++_sequence);
        _states[key] = change.Kind switch
        {
            FileChangeKind.Created => state with { SawCreated = true, SawWrite = true },
            FileChangeKind.Changed => state with { SawWrite = true },
            _ => state,
        };
    }

    /// <summary>Logical changes in first-seen order, classified against <paramref name="probe"/>; resets the coalescer.</summary>
    /// <param name="boundaryUtc">When the previous batch was drained (or watching began).</param>
    public IReadOnlyList<FileChange> Drain(Func<WorkspacePath, FileProbe> probe, DateTime boundaryUtc)
    {
        var states = _states.Values.OrderBy(s => s.Sequence).ToList();
        _states.Clear();
        if (_rescan)
        {
            _rescan = false;
            return [new FileChange(FileChangeKind.Rescan, WorkspacePath.Root)];
        }

        var result = new List<FileChange>(states.Count);
        foreach (var state in states)
        {
            var now = probe(state.Path);
            var bornInBatch = now.Exists && state.SawCreated && now.BirthUtc > boundaryUtc;
            var writtenInBatch = now.Exists && state.SawWrite && now.ModifiedUtc > boundaryUtc;
            if (state.RenamedFrom is { } origin)
            {
                if (!now.Exists)
                {
                    result.Add(new FileChange(FileChangeKind.Deleted, origin));
                }
                else if (bornInBatch)
                {
                    result.Add(new FileChange(FileChangeKind.Created, state.Path));
                }
                else
                {
                    result.Add(new FileChange(FileChangeKind.Renamed, state.Path, origin));
                    if (writtenInBatch || state.ReplacedExisting)
                    {
                        result.Add(new FileChange(FileChangeKind.Changed, state.Path));
                    }
                }

                continue;
            }

            FileChangeKind? kind = now.Exists switch
            {
                true when state.First == FileChangeKind.Deleted => FileChangeKind.Changed, // deleted and recreated: replaced
                true when bornInBatch => FileChangeKind.Created,
                true when writtenInBatch => FileChangeKind.Changed,
                true => null, // stale or metadata-only event: content unchanged
                false when state.First == FileChangeKind.Created => null, // appeared and vanished within the batch
                false => FileChangeKind.Deleted,
            };
            if (kind is { } logical)
            {
                result.Add(new FileChange(logical, state.Path));
            }
        }

        return result;
    }

    private void Rename(WorkspacePath oldPath, WorkspacePath newPath)
    {
        var oldKey = rules.Key(oldPath);
        var newKey = rules.Key(newPath);
        var source = _states.Remove(oldKey, out var known)
            ? known
            : new State(oldPath, FileChangeKind.Changed, SawCreated: false, SawWrite: false, RenamedFrom: null, ReplacedExisting: false, ++_sequence);
        var origin = source.RenamedFrom ?? (source.First == FileChangeKind.Created ? (WorkspacePath?)null : oldPath);

        // A rename onto a path this batch knows to exist replaces that file: its watchers see a content change.
        var replaced = _states.TryGetValue(newKey, out var displaced) && displaced.First != FileChangeKind.Deleted;

        if (origin is { } from && from.Value == newPath.Value)
        {
            // Renamed back to where it started: only a content change can remain.
            _states[newKey] = source with { Path = newPath, First = FileChangeKind.Changed, RenamedFrom = null };
            return;
        }

        _states[newKey] = origin is null
            ? source with { Path = newPath } // created in this batch, then renamed: it simply appeared at the new path
            : source with { Path = newPath, RenamedFrom = origin, ReplacedExisting = source.ReplacedExisting || replaced };
    }

    /// <param name="First">Kind of the first raw event for this path in the batch.</param>
    private sealed record State(WorkspacePath Path, FileChangeKind First, bool SawCreated, bool SawWrite, WorkspacePath? RenamedFrom, bool ReplacedExisting, long Sequence);
}
