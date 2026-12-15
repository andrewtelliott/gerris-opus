using System.Globalization;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Debugging.Breakpoints;

/// <summary>
/// A source breakpoint (or logpoint) the user asked for. Immutable; the store replaces it when it changes.
/// </summary>
public sealed record StoredBreakpoint
{
    /// <summary>
    /// The normalized absolute path of the source file. Every breakpoint of one file carries the same spelling:
    /// the one the file's first breakpoint was added with.
    /// </summary>
    public required string Path { get; init; }

    /// <summary>
    /// Identity of the file under the store's <see cref="PathRules"/>: two breakpoints are in the same file
    /// exactly when their keys are equal (ordinal). Not a path.
    /// </summary>
    public required string FileKey { get; init; }

    /// <summary>The requested line, 1-based.</summary>
    public required int Line { get; init; }

    /// <summary>A disabled breakpoint stays in the store but is not given to debug adapters.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Expression that must be true for the breakpoint to stop; null when unconditional.</summary>
    public string? Condition { get; init; }

    /// <summary>Expression controlling how many hits are ignored, as the debug adapter interprets it; null for none.</summary>
    public string? HitCondition { get; init; }

    /// <summary>Makes this a logpoint: the message is logged (<c>{expression}</c> interpolated) instead of stopping.</summary>
    public string? LogMessage { get; init; }
}

public enum BreakpointStoreChangeKind
{
    Added,

    /// <summary>Enabled or disabled, or its condition, hit condition or log message changed.</summary>
    Changed,

    Removed,
}

/// <summary>One change of a <see cref="BreakpointStore"/>; <paramref name="Breakpoint"/> is the breakpoint after the change (the removed one for a removal).</summary>
public readonly record struct BreakpointStoreChange(BreakpointStoreChangeKind Kind, StoredBreakpoint Breakpoint);

/// <summary>
/// The source breakpoints of a workspace: the one store the desktop UI, MCP and every debug session share.
/// A breakpoint is identified by its file and line, so a line holds at most one. Files are compared under
/// <see cref="Rules"/> (letter case and Unicode normalization as the file system treats them), after the path is
/// normalized without touching the file system. Thread-safe.
/// <para>
/// Failures: <c>invalid_argument</c> (details <c>reason</c> = <c>invalid_path</c> or <c>invalid_line</c>),
/// <c>already_exists</c>, <c>not_found</c>, and <c>limit_exceeded</c> beyond <see cref="MaxBreakpoints"/>.
/// </para>
/// </summary>
public sealed class BreakpointStore
{
    /// <summary>Upper bound of the number of breakpoints a store holds.</summary>
    public const int MaxBreakpoints = 10_000;

    private readonly object _gate = new();
    private readonly SortedDictionary<string, SortedList<int, StoredBreakpoint>> _files = new(StringComparer.Ordinal);
    private int _count;

    /// <param name="rules">How the file system names files; the platform default when null.</param>
    public BreakpointStore(PathRules? rules = null)
    {
        Rules = rules ?? PathRules.Default;
    }

    public PathRules Rules { get; }

    /// <summary>
    /// Raised for every change, in the order the changes were made, while the store's lock is held: handlers must
    /// return quickly and must not wait for another thread that uses the store.
    /// </summary>
    public event Action<BreakpointStoreChange>? Changed;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>
    /// Adds a breakpoint. A line that already has one is rejected with <c>already_exists</c> and keeps its
    /// breakpoint unchanged. Blank conditions and messages count as absent.
    /// </summary>
    public OperationResult<StoredBreakpoint> Add(
        string path,
        int line,
        string? condition = null,
        string? hitCondition = null,
        string? logMessage = null,
        bool enabled = true)
    {
        if (Locate(path, line, out var canonical, out var fileKey) is { } invalid)
        {
            return invalid;
        }

        lock (_gate)
        {
            if (_files.TryGetValue(fileKey, out var file) && file.TryGetValue(line, out var existing))
            {
                return new OperationError(ErrorCodes.AlreadyExists, $"There is already a breakpoint at {existing.Path}:{Text(line)}.", new Dictionary<string, string>
                {
                    ["path"] = existing.Path,
                    ["line"] = Text(line),
                });
            }

            if (_count >= MaxBreakpoints)
            {
                return new OperationError(ErrorCodes.LimitExceeded, $"The breakpoint store holds at most {Text(MaxBreakpoints)} breakpoints.", new Dictionary<string, string>
                {
                    ["limit"] = Text(MaxBreakpoints),
                });
            }

            if (file is null)
            {
                file = new SortedList<int, StoredBreakpoint>();
                _files.Add(fileKey, file);
            }

            var added = new StoredBreakpoint
            {
                Path = file.Count > 0 ? file.Values[0].Path : canonical,
                FileKey = fileKey,
                Line = line,
                Enabled = enabled,
                Condition = Normalize(condition),
                HitCondition = Normalize(hitCondition),
                LogMessage = Normalize(logMessage),
            };
            file.Add(line, added);
            _count++;
            Changed?.Invoke(new BreakpointStoreChange(BreakpointStoreChangeKind.Added, added));
            return OperationResult.Success(added);
        }
    }

    /// <summary>Removes the breakpoint at a line and returns it.</summary>
    public OperationResult<StoredBreakpoint> Remove(string path, int line)
    {
        if (Locate(path, line, out var canonical, out var fileKey) is { } invalid)
        {
            return invalid;
        }

        lock (_gate)
        {
            if (!_files.TryGetValue(fileKey, out var file) || !file.Remove(line, out var removed))
            {
                return NotFound(canonical, line);
            }

            if (file.Count == 0)
            {
                _files.Remove(fileKey);
            }

            _count--;
            Changed?.Invoke(new BreakpointStoreChange(BreakpointStoreChangeKind.Removed, removed));
            return OperationResult.Success(removed);
        }
    }

    /// <summary>Enables or disables the breakpoint at a line; setting the value it already has changes nothing.</summary>
    public OperationResult<StoredBreakpoint> SetEnabled(string path, int line, bool enabled) =>
        Update(path, line, current => current with { Enabled = enabled });

    /// <summary>
    /// Replaces the condition, hit condition and log message of the breakpoint at a line (null or blank removes
    /// one); setting the values it already has changes nothing.
    /// </summary>
    public OperationResult<StoredBreakpoint> SetConditions(string path, int line, string? condition, string? hitCondition, string? logMessage) =>
        Update(path, line, current => current with
        {
            Condition = Normalize(condition),
            HitCondition = Normalize(hitCondition),
            LogMessage = Normalize(logMessage),
        });

    /// <summary>The breakpoint at a line, or null when there is none (or the location is not valid).</summary>
    public StoredBreakpoint? Find(string path, int line)
    {
        if (Locate(path, line, out _, out var fileKey) is not null)
        {
            return null;
        }

        lock (_gate)
        {
            return _files.TryGetValue(fileKey, out var file) && file.TryGetValue(line, out var found) ? found : null;
        }
    }

    /// <summary>The breakpoints of one file in line order; empty when it has none.</summary>
    public IReadOnlyList<StoredBreakpoint> InFile(string path) =>
        Locate(path, 1, out _, out var fileKey) is null ? WithFileKey(fileKey) : [];

    /// <summary>Every breakpoint, by file (ordinal <see cref="StoredBreakpoint.FileKey"/> order) and line.</summary>
    public IReadOnlyList<StoredBreakpoint> List()
    {
        lock (_gate)
        {
            var all = new StoredBreakpoint[_count];
            var index = 0;
            foreach (var file in _files.Values)
            {
                file.Values.CopyTo(all, index);
                index += file.Count;
            }

            return all;
        }
    }

    /// <summary>The breakpoints of the file with this <see cref="StoredBreakpoint.FileKey"/>, in line order.</summary>
    internal IReadOnlyList<StoredBreakpoint> WithFileKey(string fileKey)
    {
        lock (_gate)
        {
            return _files.TryGetValue(fileKey, out var file) ? [.. file.Values] : [];
        }
    }

    /// <summary>The keys of the files that have breakpoints, in ordinal order.</summary>
    internal string[] FileKeys()
    {
        lock (_gate)
        {
            return [.. _files.Keys];
        }
    }

    private OperationResult<StoredBreakpoint> Update(string path, int line, Func<StoredBreakpoint, StoredBreakpoint> change)
    {
        if (Locate(path, line, out var canonical, out var fileKey) is { } invalid)
        {
            return invalid;
        }

        lock (_gate)
        {
            if (!_files.TryGetValue(fileKey, out var file) || !file.TryGetValue(line, out var current))
            {
                return NotFound(canonical, line);
            }

            var updated = change(current);
            if (updated != current)
            {
                file[line] = updated;
                Changed?.Invoke(new BreakpointStoreChange(BreakpointStoreChangeKind.Changed, updated));
            }

            return OperationResult.Success(updated);
        }
    }

    /// <summary>Validates a location and yields the normalized path and the file's comparison key.</summary>
    private OperationError? Locate(string? path, int line, out string canonical, out string fileKey)
    {
        canonical = string.Empty;
        fileKey = string.Empty;
        if (!AbsolutePath.TryParse(path, Rules.Style, out var absolute, out var problem) || absolute.Segments.Count == 0)
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"A breakpoint needs the absolute path of a source file. {problem}".TrimEnd(), new Dictionary<string, string>
            {
                ["reason"] = "invalid_path",
            });
        }

        if (line < 1)
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"Breakpoint lines start at 1; {Text(line)} is not a line.", new Dictionary<string, string>
            {
                ["reason"] = "invalid_line",
            });
        }

        canonical = absolute.Value;
        fileKey = Rules.Key(absolute);
        return null;
    }

    private static OperationError NotFound(string path, int line) =>
        new(ErrorCodes.NotFound, $"There is no breakpoint at {path}:{Text(line)}.", new Dictionary<string, string>
        {
            ["path"] = path,
            ["line"] = Text(line),
        });

    private static string? Normalize(string? expression) => string.IsNullOrWhiteSpace(expression) ? null : expression;

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);
}
