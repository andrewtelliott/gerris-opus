using Gerris.Core.Results;

namespace Gerris.Core.Paths;

/// <summary>A path that passed workspace confinement: canonical (all links resolved) and inside the root.</summary>
public sealed record ResolvedPath(WorkspacePath Relative, AbsolutePath Absolute, bool Exists);

/// <summary>
/// The confinement boundary of an open workspace. Every client-supplied path (relative or absolute, from UI or MCP)
/// goes through <see cref="Resolve"/>: syntax is normalized, symbolic links and junctions are followed physically
/// (chains, dangling links and loops included), and the canonical result must lie inside the canonical root.
/// </summary>
public sealed class WorkspaceRoot
{
    private const int MaxLinkHops = 40;

    private WorkspaceRoot(AbsolutePath path, PathRules rules)
    {
        Path = path;
        Rules = rules;
    }

    /// <summary>Canonical root (links in the root path itself are resolved, e.g. macOS /var → /private/var).</summary>
    public AbsolutePath Path { get; }

    public PathRules Rules { get; }

    public static OperationResult<WorkspaceRoot> Open(string directory)
    {
        if (!AbsolutePath.TryParse(System.IO.Path.GetFullPath(directory), PathRules.Default.Style, out var requested, out var error))
        {
            return OperationResult<WorkspaceRoot>.Failure(ErrorCodes.InvalidArgument, error!);
        }

        var canonical = Canonicalize(requested);
        if (!canonical.IsSuccess)
        {
            return OperationResult<WorkspaceRoot>.Failure(canonical.Error);
        }

        if (!Directory.Exists(canonical.Value.Value))
        {
            return OperationResult<WorkspaceRoot>.Failure(ErrorCodes.NotFound, $"Workspace directory '{directory}' does not exist.");
        }

        return OperationResult.Success(new WorkspaceRoot(canonical.Value, PathRules.Probe(canonical.Value.Value)));
    }

    /// <summary>Resolves a workspace-relative or absolute path; anything that ends up outside the root is rejected.</summary>
    public OperationResult<ResolvedPath> Resolve(string input)
    {
        if (!TryCandidate(input, out var candidate, out var error))
        {
            return OperationResult<ResolvedPath>.Failure(ErrorCodes.OutsideWorkspace, error!);
        }

        return ResolveCandidate(input, candidate);
    }

    /// <summary>
    /// True when <paramref name="path"/> lies inside this workspace lexically or once its links are followed. A resolution
    /// failure other than "outside" counts as inside: a path is never reported outside when that cannot be shown.
    /// </summary>
    public bool Contains(string path)
    {
        if (AbsolutePath.TryParse(path, Path.Style, out var lexical, out _) && lexical.TryGetRelativeTo(Path, Rules, out _))
        {
            return true;
        }

        var resolved = Resolve(path);
        return resolved.IsSuccess || resolved.Error.Code != ErrorCodes.OutsideWorkspace;
    }

    /// <summary>
    /// Like <see cref="Resolve"/>, but the final component is not followed: the result names the directory entry
    /// itself (a link, not its target), with <see cref="ResolvedPath.Exists"/> true for dangling links too.
    /// Rename, move, copy sources and delete use this so they act on what the user pointed at.
    /// </summary>
    public OperationResult<ResolvedPath> ResolveEntry(string input)
    {
        if (!TryCandidate(input, out var candidate, out var error))
        {
            return OperationResult<ResolvedPath>.Failure(ErrorCodes.OutsideWorkspace, error!);
        }

        var segments = candidate.Segments;
        if (segments.Count == 0 || segments[^1] is "" or "." or "..")
        {
            return ResolveCandidate(input, candidate);
        }

        var parent = Canonicalize(candidate.Parent);
        if (!parent.IsSuccess)
        {
            return OperationResult<ResolvedPath>.Failure(parent.Error);
        }

        var entry = parent.Value.AppendSegment(segments[^1]);
        if (!entry.TryGetRelativeTo(Path, Rules, out var confined))
        {
            return OperationResult<ResolvedPath>.Failure(ErrorCodes.OutsideWorkspace, $"'{input}' resolves outside the workspace root.");
        }

        return confined.IsRoot
            ? ResolveCandidate(input, candidate)
            : OperationResult.Success(new ResolvedPath(confined, entry, EntryExists(entry.Value)));
    }

    /// <summary>True for files, directories and links (dangling ones included), without following the final link.</summary>
    private static bool EntryExists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool TryCandidate(string input, out AbsolutePath candidate, out string? error)
    {
        if (AbsolutePath.TryParse(input, Rules.Style, out candidate, out _))
        {
            error = null;
            return true;
        }

        if (WorkspacePath.TryParse(input, Rules, out var relative, out error))
        {
            candidate = Path.Append(relative);
            return true;
        }

        return false;
    }

    private OperationResult<ResolvedPath> ResolveCandidate(string input, AbsolutePath candidate)
    {
        var canonical = Canonicalize(candidate);
        if (!canonical.IsSuccess)
        {
            return OperationResult<ResolvedPath>.Failure(canonical.Error);
        }

        if (!canonical.Value.TryGetRelativeTo(Path, Rules, out var confined))
        {
            return OperationResult<ResolvedPath>.Failure(ErrorCodes.OutsideWorkspace, $"'{input}' resolves outside the workspace root.");
        }

        var exists = File.Exists(canonical.Value.Value) || Directory.Exists(canonical.Value.Value);
        return OperationResult.Success(new ResolvedPath(confined, canonical.Value, exists));
    }

    /// <summary>
    /// Physically resolves every component: links are replaced by their targets (relative targets against the link's
    /// directory, which is already canonical), so ".." inside link targets climbs the real parent.
    /// Components that do not exist are appended as-is (they cannot be links).
    /// </summary>
    private static OperationResult<AbsolutePath> Canonicalize(AbsolutePath path)
    {
        var current = path.RootOnly;
        var pending = new LinkedList<string>(path.Segments);
        var hops = 0;
        while (pending.First is { } node)
        {
            pending.RemoveFirst();
            var segment = node.Value;
            if (segment is "" or ".")
            {
                continue;
            }

            if (segment == "..")
            {
                current = current.Parent;
                continue;
            }

            var next = current.AppendSegment(segment);
            string? target;
            try
            {
                target = new FileInfo(next.Value).LinkTarget;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return OperationResult<AbsolutePath>.Failure(OperationError.FromException(exception));
            }

            if (target is null)
            {
                current = next;
                continue;
            }

            if (++hops > MaxLinkHops)
            {
                return OperationResult<AbsolutePath>.Failure(ErrorCodes.InvalidArgument, $"Too many levels of symbolic links at '{next}'.");
            }

            IEnumerable<string> parts;
            if (AbsolutePath.TryParse(target, path.Style, out var absoluteTarget, out _))
            {
                current = absoluteTarget.RootOnly;
                parts = absoluteTarget.Segments;
            }
            else
            {
                parts = target.Split(path.Style == PathStyle.Windows ? ['\\', '/'] : ['/']);
            }

            foreach (var part in parts.Reverse())
            {
                pending.AddFirst(part);
            }
        }

        return OperationResult.Success(current);
    }
}
