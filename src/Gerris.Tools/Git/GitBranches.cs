using System.Globalization;
using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>
/// A branch Git lists: a local branch (<c>refs/heads/</c>) or a remote-tracking branch (<c>refs/remotes/</c>).
/// </summary>
/// <param name="Name">The name without its prefix, e.g. <c>main</c> or <c>origin/main</c>.</param>
/// <param name="IsRemote">True for remote-tracking branches; their <see cref="Upstream"/> is always null.</param>
/// <param name="IsCurrent">True for the local branch HEAD names.</param>
/// <param name="Oid">The commit the branch points to.</param>
/// <param name="Upstream">The configured upstream's name, e.g. <c>origin/main</c>; null when none is configured.</param>
/// <param name="Ahead">Commits the branch has and its upstream lacks; null without an upstream or when it is gone.</param>
/// <param name="Behind">Commits the upstream has and the branch lacks; null without an upstream or when it is gone.</param>
public sealed record GitBranch(string Name, bool IsRemote, bool IsCurrent, string Oid, string? Upstream, int? Ahead, int? Behind);

/// <summary>What HEAD names. <see cref="Branch"/> is null on a detached HEAD; <see cref="Oid"/> is null before the first commit.</summary>
public sealed record GitHead(string? Branch, string? Oid);

/// <summary>The <c>reason</c> detail of the branch operation errors in <see cref="GitBranches"/>.</summary>
public static class GitBranchReasons
{
    /// <summary>The name is empty, starts with '-', contains a control character or is not a valid branch name.</summary>
    public const string InvalidName = "invalid_branch_name";

    /// <summary>A local branch with that name already exists.</summary>
    public const string Duplicate = "duplicate_branch";

    /// <summary>No local branch has that name.</summary>
    public const string Missing = "branch_not_found";

    /// <summary>The switch would overwrite local changes. It is refused; nothing is forced.</summary>
    public const string DirtyConflict = "dirty_conflict";
}

/// <summary>
/// Branch listing, current-branch lookup, creation and switching for the repository at a working directory, through
/// <see cref="GitCli"/>. Switching never forces: a switch that would overwrite local changes fails with
/// <see cref="GitBranchReasons.DirtyConflict"/> and leaves HEAD, the index and the working tree as they were.
/// </summary>
public static class GitBranches
{
    private const string LocalPrefix = "refs/heads/";
    private const string RemotePrefix = "refs/remotes/";

    // Fields are separated by NUL (%00) and records by newline; ref names contain neither.
    private const string ListFormat =
        "--format=%(HEAD)%00%(refname)%00%(objectname)%00%(symref)%00%(upstream:short)%00%(upstream:track,nobracket)";

    // Git's wording when a checkout or switch would overwrite local or untracked files.
    private const string OverwriteMessage = "would be overwritten";
    private const string CommitOrStashMessage = "Please commit your changes or stash them";

    /// <summary>
    /// Lists the local and remote-tracking branches. Symbolic refs such as <c>origin/HEAD</c> are not branches and are
    /// skipped. A branch on an unborn HEAD has no ref yet, so it is not listed; <see cref="CurrentAsync"/> reports it.
    /// </summary>
    public static Task<OperationResult<IReadOnlyList<GitBranch>>> ListAsync(GitCli git, string workingDirectory, CancellationToken cancellationToken = default) =>
        ListAsync(git, workingDirectory, GitCli.DefaultMaxOutputChars, cancellationToken);

    /// <summary>
    /// <see cref="ListAsync(GitCli, string, CancellationToken)"/> with output capped at <paramref name="maxOutputChars"/>
    /// (tests use a small cap). Output beyond the cap would end mid-record, so it fails with
    /// <see cref="ErrorCodes.LimitExceeded"/> instead of returning a short list.
    /// </summary>
    internal static async Task<OperationResult<IReadOnlyList<GitBranch>>> ListAsync(GitCli git, string workingDirectory, int maxOutputChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(git);
        var run = await git.RunAsync(
            ["for-each-ref", ListFormat, LocalPrefix.TrimEnd('/'), RemotePrefix.TrimEnd('/')],
            workingDirectory,
            maxOutputChars,
            cancellationToken).ConfigureAwait(false);
        if (!run.IsSuccess)
        {
            return OperationResult<IReadOnlyList<GitBranch>>.Failure(run.Error);
        }

        if (run.Value.ExitCode != 0)
        {
            return OperationResult<IReadOnlyList<GitBranch>>.Failure(run.Value.ToError());
        }

        if (run.Value.OutputTruncated)
        {
            return OperationResult<IReadOnlyList<GitBranch>>.Failure(
                ErrorCodes.LimitExceeded,
                $"The branch list is longer than {maxOutputChars} characters.",
                new Dictionary<string, string> { ["limit"] = maxOutputChars.ToString(CultureInfo.InvariantCulture) });
        }

        var branches = new List<GitBranch>();
        foreach (var record in run.Value.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Split('\0');
            if (fields[3].Length > 0)
            {
                continue;
            }

            var isRemote = fields[1].StartsWith(RemotePrefix, StringComparison.Ordinal);
            var name = fields[1][(isRemote ? RemotePrefix.Length : LocalPrefix.Length)..];
            var upstream = fields[4].Length > 0 ? fields[4] : null;
            (int? ahead, int? behind) = upstream is null ? (null, null) : ParseTrack(fields[5]);
            branches.Add(new GitBranch(name, isRemote, fields[0] == "*", fields[2], upstream, ahead, behind));
        }

        return OperationResult.Success<IReadOnlyList<GitBranch>>(branches);
    }

    /// <summary>
    /// What HEAD names: the branch (null when detached) and its commit (null before the first commit).
    /// </summary>
    public static async Task<OperationResult<GitHead>> CurrentAsync(GitCli git, string workingDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        // symbolic-ref --quiet exits 1 (no output) when HEAD is detached.
        var symbolic = await git.RunAsync(["symbolic-ref", "--quiet", "HEAD"], workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!symbolic.IsSuccess)
        {
            return OperationResult<GitHead>.Failure(symbolic.Error);
        }

        if (symbolic.Value.ExitCode is not (0 or 1))
        {
            return OperationResult<GitHead>.Failure(symbolic.Value.ToError());
        }

        string? branch = null;
        if (symbolic.Value.ExitCode == 0)
        {
            var full = symbolic.Value.StandardOutput.Trim();
            branch = full.StartsWith(LocalPrefix, StringComparison.Ordinal) ? full[LocalPrefix.Length..] : full;
        }

        // rev-parse --verify --quiet exits 1 (no output) when HEAD names no commit yet.
        var verify = await git.RunAsync(["rev-parse", "--verify", "--quiet", "HEAD"], workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!verify.IsSuccess)
        {
            return OperationResult<GitHead>.Failure(verify.Error);
        }

        if (verify.Value.ExitCode is not (0 or 1))
        {
            return OperationResult<GitHead>.Failure(verify.Value.ToError());
        }

        var oid = verify.Value.ExitCode == 0 ? verify.Value.StandardOutput.Trim() : null;
        return OperationResult.Success(new GitHead(branch, oid));
    }

    /// <summary>
    /// Creates local branch <paramref name="name"/> at HEAD without switching to it. Fails with
    /// <see cref="GitBranchReasons.InvalidName"/> or <see cref="GitBranchReasons.Duplicate"/> before git changes anything.
    /// </summary>
    public static async Task<OperationResult<Unit>> CreateAsync(GitCli git, string workingDirectory, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        var valid = await ValidateNameAsync(git, workingDirectory, name, cancellationToken).ConfigureAwait(false);
        if (!valid.IsSuccess)
        {
            return OperationResult<Unit>.Failure(valid.Error);
        }

        var exists = await LocalExistsAsync(git, workingDirectory, name, cancellationToken).ConfigureAwait(false);
        if (!exists.IsSuccess)
        {
            return OperationResult<Unit>.Failure(exists.Error);
        }

        if (exists.Value)
        {
            return OperationResult<Unit>.Failure(
                ErrorCodes.AlreadyExists,
                $"A branch named '{name}' already exists.",
                new Dictionary<string, string> { ["reason"] = GitBranchReasons.Duplicate, ["branch"] = name });
        }

        var created = await git.RunAsync(["branch", name], workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!created.IsSuccess)
        {
            return OperationResult<Unit>.Failure(created.Error);
        }

        return created.Value.ExitCode == 0 ? OperationResult.Success() : OperationResult<Unit>.Failure(created.Value.ToError());
    }

    /// <summary>
    /// Switches HEAD to existing local branch <paramref name="name"/>. Remote-tracking names are not switched to (no
    /// implicit tracking branch is created). Fails with <see cref="GitBranchReasons.Missing"/> when no local branch has
    /// that name, or <see cref="GitBranchReasons.DirtyConflict"/> when local changes would be overwritten. A refused
    /// switch changes nothing.
    /// </summary>
    public static async Task<OperationResult<Unit>> SwitchAsync(GitCli git, string workingDirectory, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        var valid = await ValidateNameAsync(git, workingDirectory, name, cancellationToken).ConfigureAwait(false);
        if (!valid.IsSuccess)
        {
            return OperationResult<Unit>.Failure(valid.Error);
        }

        var exists = await LocalExistsAsync(git, workingDirectory, name, cancellationToken).ConfigureAwait(false);
        if (!exists.IsSuccess)
        {
            return OperationResult<Unit>.Failure(exists.Error);
        }

        if (!exists.Value)
        {
            return OperationResult<Unit>.Failure(
                ErrorCodes.NotFound,
                $"No local branch named '{name}'.",
                new Dictionary<string, string> { ["reason"] = GitBranchReasons.Missing, ["branch"] = name });
        }

        // --no-guess: never create a tracking branch from a remote-tracking name, even if the existence check raced.
        var switched = await git.RunAsync(["switch", "--no-guess", name], workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!switched.IsSuccess)
        {
            return OperationResult<Unit>.Failure(switched.Error);
        }

        if (switched.Value.ExitCode == 0)
        {
            return OperationResult.Success();
        }

        var stderr = switched.Value.StandardError;
        return stderr.Contains(OverwriteMessage, StringComparison.Ordinal) || stderr.Contains(CommitOrStashMessage, StringComparison.Ordinal)
            ? OperationResult<Unit>.Failure(
                ErrorCodes.Conflict,
                $"Switching to '{name}' would overwrite local changes. Commit or stash them first.",
                new Dictionary<string, string> { ["reason"] = GitBranchReasons.DirtyConflict, ["branch"] = name })
            : OperationResult<Unit>.Failure(switched.Value.ToError());
    }

    // Rejects names git would read as options and names git would rewrite (e.g. "@{-1}" becomes the previous branch).
    private static async Task<OperationResult<Unit>> ValidateNameAsync(GitCli git, string workingDirectory, string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(name) || name[0] == '-' || name.Any(char.IsControl))
        {
            return InvalidName(name);
        }

        var checkedName = await git.RunAsync(["check-ref-format", "--branch", name], workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!checkedName.IsSuccess)
        {
            return OperationResult<Unit>.Failure(checkedName.Error);
        }

        return checkedName.Value.ExitCode == 0 && checkedName.Value.StandardOutput.Trim() == name
            ? OperationResult.Success()
            : InvalidName(name);
    }

    // show-ref --verify exits 0 when the local branch exists and 1 when it does not; both are answers, not failures.
    private static async Task<OperationResult<bool>> LocalExistsAsync(GitCli git, string workingDirectory, string name, CancellationToken cancellationToken)
    {
        var shown = await git.RunAsync(["show-ref", "--verify", "--quiet", LocalPrefix + name], workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!shown.IsSuccess)
        {
            return OperationResult<bool>.Failure(shown.Error);
        }

        return shown.Value.ExitCode switch
        {
            0 => OperationResult.Success(true),
            1 => OperationResult.Success(false),
            _ => OperationResult<bool>.Failure(shown.Value.ToError()),
        };
    }

    private static OperationResult<Unit> InvalidName(string name) =>
        OperationResult<Unit>.Failure(
            ErrorCodes.InvalidArgument,
            $"'{name}' is not a valid branch name.",
            new Dictionary<string, string> { ["reason"] = GitBranchReasons.InvalidName, ["branch"] = name });

    // "ahead 1, behind 2", "ahead 1", "behind 2", "" (in sync) or "gone" (the upstream was deleted).
    private static (int? Ahead, int? Behind) ParseTrack(string track)
    {
        if (track == "gone")
        {
            return (null, null);
        }

        var ahead = 0;
        var behind = 0;
        foreach (var part in track.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            var count = int.Parse(part.AsSpan(part.IndexOf(' ') + 1), NumberStyles.None, CultureInfo.InvariantCulture);
            if (part.StartsWith("ahead ", StringComparison.Ordinal))
            {
                ahead = count;
            }
            else
            {
                behind = count;
            }
        }

        return (ahead, behind);
    }
}
