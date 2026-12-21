using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>The Git operations that the trust gate covers.</summary>
public enum GitTrustedOperation
{
    /// <summary>Records a commit: runs commit hooks, the filters of staged paths, and the gpg program when signing.</summary>
    Commit,

    /// <summary>Switches the work tree to another branch: runs checkout hooks and filters (smudge) on the files it writes.</summary>
    Switch,

    /// <summary>Creates a branch: runs the reference-transaction hook.</summary>
    CreateBranch,

    /// <summary>Stages paths: runs the index hook and the clean filters of the staged paths.</summary>
    Stage,

    /// <summary>Unstages paths: runs the index hook.</summary>
    Unstage,

    /// <summary>Compares the work tree with the index (status and unstaged diff): runs the clean filters of the work tree.</summary>
    WorkingTree,
}

/// <summary>
/// Trust gate for Git operations that run code from the repository: hooks (git-hooks(5)) and the filter drivers and gpg
/// program that the repository's own <c>.git/config</c> can define. An untrusted workspace is refused such an operation
/// with <see cref="ErrorCodes.PermissionDenied"/> and detail <c>reason</c> <see cref="UntrustedReason"/>. Hooks are never
/// skipped silently. Callers pass the engine's trust decision (<c>GerrisEngine.IsTrusted</c>); every caller that runs
/// one of these operations MUST run <see cref="RequireTrustAsync"/> first.
/// </summary>
/// <remarks>
/// Hook detection uses <c>git rev-parse --git-path hooks</c>, so <c>core.hooksPath</c> is respected. A hook counts as
/// active when it exists and is executable (on Windows, when it exists). Driver keys are read from the local and
/// worktree configuration with their origins, so keys reached through <c>include</c> are seen too. The scan is cached per
/// work tree and reused while every config file it read keeps its last-write time and length; a changed or new file
/// triggers a rescan. Diff, log and show never run textconv or external diff drivers: <see cref="GitDiff"/> passes
/// <c>--no-textconv --no-ext-diff</c>. Object-only reads (log, show, branch list) run no driver and are not gated.
/// </remarks>
public static class GitHooks
{
    /// <summary>Detail <c>reason</c> of a refusal because the workspace is not trusted.</summary>
    public const string UntrustedReason = "untrusted_repository_code";

    private static readonly string[] CommitHookNames =
        ["pre-commit", "prepare-commit-msg", "commit-msg", "post-commit", "post-index-change", "reference-transaction"];

    private static readonly string[] SwitchHookNames = ["post-checkout", "post-index-change", "reference-transaction"];

    private static readonly string[] CreateBranchHookNames = ["reference-transaction"];

    private static readonly string[] IndexHookNames = ["post-index-change"];

    private static readonly Regex FilterDriverKey = new("^filter\\..+\\.(clean|smudge|process)$", RegexOptions.CultureInvariant);

    private static readonly Regex GpgProgramKey = new("^gpg(\\..+)?\\.program$", RegexOptions.CultureInvariant);

    /// <summary>Bound on remembered config scans; when reached the cache is dropped and the next call rescans.</summary>
    public const int MaxCachedScans = 64;

    private static readonly ConcurrentDictionary<string, DriverScan> Scans = new(StringComparer.Ordinal);

    /// <summary>
    /// Refuses when <paramref name="trusted"/> is false and <paramref name="operation"/> would run an active hook or a
    /// repository-defined driver. The failure detail lists what was found. Succeeds without touching the repository when
    /// trusted.
    /// </summary>
    public static async Task<OperationResult<Unit>> RequireTrustAsync(
        GitCli git,
        string workTree,
        bool trusted,
        GitTrustedOperation operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workTree);
        if (trusted)
        {
            return OperationResult.Success();
        }

        var (hooks, filters, gpg) = operation switch
        {
            GitTrustedOperation.Commit => (CommitHookNames, true, true),
            GitTrustedOperation.Switch => (SwitchHookNames, true, false),
            GitTrustedOperation.CreateBranch => (CreateBranchHookNames, false, false),
            GitTrustedOperation.Stage => (IndexHookNames, true, false),
            GitTrustedOperation.Unstage => (IndexHookNames, false, false),
            GitTrustedOperation.WorkingTree => (Array.Empty<string>(), true, false),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        var active = await ActiveHooksAsync(git, workTree, hooks, cancellationToken).ConfigureAwait(false);
        if (!active.IsSuccess)
        {
            return OperationResult<Unit>.Failure(active.Error);
        }

        if (active.Value.Count > 0)
        {
            return Untrusted(
                $"The repository has active hooks ({string.Join(", ", active.Value)}) that run code. The workspace is not trusted, so the operation was refused.",
                "hooks",
                string.Join(',', active.Value));
        }

        if (!filters && !gpg)
        {
            return OperationResult.Success();
        }

        var keys = await LocalDriverKeysAsync(git, workTree, cancellationToken).ConfigureAwait(false);
        if (!keys.IsSuccess)
        {
            return OperationResult<Unit>.Failure(keys.Error);
        }

        var found = keys.Value.Where(key => (filters && FilterDriverKey.IsMatch(key)) || (gpg && GpgProgramKey.IsMatch(key))).ToArray();
        if (found.Length == 0)
        {
            return OperationResult.Success();
        }

        return Untrusted(
            $"The repository config defines code that Git runs ({string.Join(", ", found)}). The workspace is not trusted, so the operation was refused.",
            "config",
            string.Join(',', found));
    }

    private static async Task<OperationResult<IReadOnlyList<string>>> LocalDriverKeysAsync(GitCli git, string workTree, CancellationToken cancellationToken)
    {
        var cacheKey = Path.GetFullPath(workTree);
        if (Scans.TryGetValue(cacheKey, out var cached) && cached.Sources.All(source => source.Matches()))
        {
            return OperationResult.Success(cached.Keys);
        }

        var scan = await ScanConfigAsync(git, workTree, cancellationToken).ConfigureAwait(false);
        if (!scan.IsSuccess)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(scan.Error);
        }

        if (Scans.Count >= MaxCachedScans)
        {
            Scans.Clear();
        }

        Scans[cacheKey] = scan.Value;
        return OperationResult.Success(scan.Value.Keys);
    }

    private static async Task<OperationResult<DriverScan>> ScanConfigAsync(GitCli git, string workTree, CancellationToken cancellationToken)
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in new[] { "--local", "--worktree" })
        {
            var listing = await git.RunAsync(["config", scope, "--show-origin", "--name-only", "--list"], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!listing.IsSuccess)
            {
                return OperationResult<DriverScan>.Failure(listing.Error);
            }

            if (listing.Value.ExitCode != 0 || listing.Value.OutputTruncated)
            {
                return OperationResult<DriverScan>.Failure(listing.Value.ToError());
            }

            foreach (var line in listing.Value.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // "<origin>\t<key>": the key never holds a tab, the origin path might.
                var tab = line.LastIndexOf('\t');
                if (tab < 0)
                {
                    continue;
                }

                var origin = line[..tab];
                var key = line[(tab + 1)..];
                if (origin.StartsWith("file:", StringComparison.Ordinal))
                {
                    var file = origin[5..];
                    sources.Add(file);
                }

                if (FilterDriverKey.IsMatch(key) || GpgProgramKey.IsMatch(key))
                {
                    keys.Add(key);
                }
            }
        }

        foreach (var name in new[] { "config", "config.worktree" })
        {
            var path = await git.RunAsync(["rev-parse", "--git-path", name], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!path.IsSuccess)
            {
                return OperationResult<DriverScan>.Failure(path.Error);
            }

            if (path.Value.ExitCode != 0 || path.Value.OutputTruncated)
            {
                return OperationResult<DriverScan>.Failure(path.Value.ToError());
            }

            var file = path.Value.StandardOutput.Trim();
            sources.Add(Path.IsPathRooted(file) ? file : Path.Combine(workTree, file));
        }

        var stamped = sources.Select(SourceStamp.Of).ToArray();
        return OperationResult.Success(new DriverScan(stamped, keys.ToArray()));
    }

    private static async Task<OperationResult<IReadOnlyList<string>>> ActiveHooksAsync(
        GitCli git,
        string workTree,
        IReadOnlyList<string> hookNames,
        CancellationToken cancellationToken)
    {
        if (hookNames.Count == 0)
        {
            return OperationResult.Success<IReadOnlyList<string>>([]);
        }

        var dir = await git.RunAsync(["rev-parse", "--git-path", "hooks"], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!dir.IsSuccess)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(dir.Error);
        }

        if (dir.Value.ExitCode != 0 || dir.Value.OutputTruncated)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(dir.Value.ToError());
        }

        // A relative hooks path is relative to the directory git ran in, the work tree.
        var hooksDir = dir.Value.StandardOutput.Trim();
        if (!Path.IsPathRooted(hooksDir))
        {
            hooksDir = Path.Combine(workTree, hooksDir);
        }

        var active = new List<string>();
        foreach (var name in hookNames)
        {
            var file = Path.Combine(hooksDir, name);
            if (File.Exists(file) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0))
            {
                active.Add(name);
            }
        }

        return OperationResult.Success<IReadOnlyList<string>>(active);
    }

    private static OperationResult<Unit> Untrusted(string message, string detailKey, string detailValue) =>
        OperationResult<Unit>.Failure(
            ErrorCodes.PermissionDenied,
            message,
            new Dictionary<string, string> { ["reason"] = UntrustedReason, [detailKey] = detailValue });

    /// <summary>The config keys that run code, and the config files they were read from, as of the scan.</summary>
    private sealed record DriverScan(IReadOnlyList<SourceStamp> Sources, IReadOnlyList<string> Keys);

    /// <summary>A config file at scan time: its path, whether it existed, and its last-write time and length.</summary>
    private readonly record struct SourceStamp(string Path, bool Exists, long Ticks, long Length)
    {
        public static SourceStamp Of(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new SourceStamp(path, true, info.LastWriteTimeUtc.Ticks, info.Length) : new SourceStamp(path, false, 0, 0);
        }

        public bool Matches() => Of(Path) == this;
    }
}
