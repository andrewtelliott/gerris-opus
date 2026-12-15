using Gerris.Core.Results;

namespace Gerris.Tools.Git;

public enum GitRepositoryState
{
    /// <summary>The workspace root is inside a Git repository (work tree, git directory or bare repository).</summary>
    Repository,

    /// <summary>Git works, and neither the workspace root nor any of its parents is a repository.</summary>
    NotARepository,

    /// <summary>No git executable was found.</summary>
    GitMissing,

    /// <summary>Git was found but could not answer: it did not start, failed for another reason, or was cancelled.</summary>
    Failed,
}

/// <summary>
/// What Git says about a workspace root. <see cref="Error"/> is null exactly when <see cref="State"/> is
/// <see cref="GitRepositoryState.Repository"/>; otherwise it is the error Git operations on this workspace report:
/// <see cref="ErrorCodes.NotFound"/> (reason <see cref="NotARepositoryReason"/>),
/// <see cref="ErrorCodes.ProviderUnavailable"/> (reason <see cref="GitCli.GitMissingReason"/>), or the failure itself.
/// </summary>
/// <param name="GitVersion">E.g. <c>2.44.0</c> or <c>2.39.3 (Apple Git-146)</c>; null when git did not report one.</param>
/// <param name="TopLevel">Work tree root as an OS path with links resolved; null outside a work tree (bare repository, inside the git directory).</param>
/// <param name="GitDirectory">The repository's git directory as an OS path with links resolved.</param>
/// <param name="WorkspacePrefix">
/// The workspace root relative to <see cref="TopLevel"/> in Git's form: '/'-separated with a trailing '/', empty
/// when the workspace root is the top level. Git reports paths relative to the top level, not to the workspace.
/// </param>
public sealed record GitRepository(
    GitRepositoryState State,
    string? GitVersion,
    string? TopLevel,
    string? GitDirectory,
    string? WorkspacePrefix,
    bool IsBare,
    OperationError? Error)
{
    public const string NotARepositoryReason = "not_a_repository";

    private const string VersionPrefix = "git version ";

    // Git's wording when repository discovery finds nothing. Other "not a git repository" failures (a .git file
    // naming a missing directory, a bad GIT_DIR) are broken repositories and stay failures.
    private const string DiscoveryFailedMessage = "not a git repository (or any";

    /// <summary>Asks git for its version and for the repository containing <paramref name="workspaceRoot"/>. Never throws for git or process failures.</summary>
    public static async Task<GitRepository> DetectAsync(GitCli git, string workspaceRoot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workspaceRoot);

        var version = await git.RunAsync(["--version"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!version.IsSuccess)
        {
            var missing = version.Error.Details?.GetValueOrDefault("reason") == GitCli.GitMissingReason;
            return NoRepository(missing ? GitRepositoryState.GitMissing : GitRepositoryState.Failed, null, version.Error);
        }

        if (version.Value.ExitCode != 0)
        {
            return NoRepository(GitRepositoryState.Failed, null, version.Value.ToError());
        }

        var gitVersion = version.Value.StandardOutput.Trim();
        if (gitVersion.StartsWith(VersionPrefix, StringComparison.Ordinal))
        {
            gitVersion = gitVersion[VersionPrefix.Length..];
        }

        // rev-parse prints one line per option in order and stops at the first that fails; --show-toplevel is last
        // because it fails outside a work tree, after the lines every repository has.
        var probed = await git.RunAsync(
            ["rev-parse", "--is-bare-repository", "--is-inside-work-tree", "--absolute-git-dir", "--show-prefix", "--show-toplevel"],
            workspaceRoot,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!probed.IsSuccess)
        {
            return NoRepository(GitRepositoryState.Failed, gitVersion, probed.Error);
        }

        var output = probed.Value;
        var lines = output.StandardOutput.Split('\n');
        if (lines.Length > 3 && lines[1] == "false")
        {
            return new GitRepository(GitRepositoryState.Repository, gitVersion, null, Path.GetFullPath(lines[2]), null, lines[0] == "true", null);
        }

        if (output.ExitCode == 0 && lines.Length > 5)
        {
            return new GitRepository(GitRepositoryState.Repository, gitVersion, Path.GetFullPath(lines[4]), Path.GetFullPath(lines[2]), lines[3], false, null);
        }

        return output.StandardError.Contains(DiscoveryFailedMessage, StringComparison.OrdinalIgnoreCase)
            ? NoRepository(
                GitRepositoryState.NotARepository,
                gitVersion,
                new OperationError(
                    ErrorCodes.NotFound,
                    $"'{workspaceRoot}' is not inside a Git repository.",
                    new Dictionary<string, string> { ["reason"] = NotARepositoryReason }))
            : NoRepository(GitRepositoryState.Failed, gitVersion, output.ToError());
    }

    private static GitRepository NoRepository(GitRepositoryState state, string? gitVersion, OperationError error) =>
        new(state, gitVersion, null, null, null, false, error);
}
