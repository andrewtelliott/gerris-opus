using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>The mutating Git operations that the trust gate covers.</summary>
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
/// active when it exists and is executable (on Windows, when it exists). Diff, log and show never run textconv or external
/// diff drivers: <see cref="GitDiff"/> passes <c>--no-textconv --no-ext-diff</c>. Status is not gated; it may run clean
/// filters, a residual risk noted in the evidence.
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

        return await RequireNoLocalDriversAsync(git, workTree, filters, gpg, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OperationResult<Unit>> RequireNoLocalDriversAsync(
        GitCli git,
        string workTree,
        bool filters,
        bool gpg,
        CancellationToken cancellationToken)
    {
        var pattern = (filters, gpg) switch
        {
            (true, true) => "^(filter\\..+\\.(clean|smudge|process)|gpg(\\..+)?\\.program)$",
            (true, false) => "^filter\\..+\\.(clean|smudge|process)$",
            _ => "^gpg(\\..+)?\\.program$",
        };
        var config = await git.RunAsync(["config", "--local", "--name-only", "--get-regexp", pattern], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!config.IsSuccess)
        {
            return OperationResult<Unit>.Failure(config.Error);
        }

        // git config exits 1 when no key matches.
        if (config.Value.ExitCode == 1)
        {
            return OperationResult.Success();
        }

        if (config.Value.ExitCode != 0 || config.Value.OutputTruncated)
        {
            return OperationResult<Unit>.Failure(config.Value.ToError());
        }

        var keys = config.Value.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Untrusted(
            $"The repository config defines code that Git runs ({string.Join(", ", keys)}). The workspace is not trusted, so the operation was refused.",
            "config",
            string.Join(',', keys));
    }

    private static async Task<OperationResult<IReadOnlyList<string>>> ActiveHooksAsync(
        GitCli git,
        string workTree,
        IReadOnlyList<string> hookNames,
        CancellationToken cancellationToken)
    {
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
}
