using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Tools.Git;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Git tool rows (G-273 read-only queries, G-274 mutations). Every tool runs git in the workspace root: paths are
/// workspace-relative, and results and mutations never reach outside the workspace (see <see cref="GitWorkspaceView"/>).
/// </summary>
internal static class GitTools
{
    /// <summary>Most branches one <c>list_branches</c> result carries.</summary>
    internal const int MaxBranches = 200;

    /// <summary>Largest commit message, in UTF-16 code units, one <c>get_commit</c> result carries.</summary>
    internal const int MaxCommitMessageChars = 8 * 1024;

    /// <summary>Largest subject one history entry carries.</summary>
    internal const int MaxSubjectChars = 200;

    /// <summary>Page size of <c>get_commit_history</c> when a call names no <c>limit</c>.</summary>
    internal const int DefaultHistoryLimit = 50;

    /// <summary>Largest page <c>get_commit_history</c> returns.</summary>
    internal const int MaxHistoryLimit = 100;

    /// <summary>Most paths one <c>stage_files</c> or <c>unstage_files</c> call names.</summary>
    internal const int MaxPathsPerCall = 300;

    private static readonly GitCli Git = new();

    private const string WorkspaceSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string ScopeSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "staged":{"type":"boolean","description":"true for the index; false (default) for the working tree."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string FileDiffSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "staged":{"type":"boolean","description":"true for the index; false (default) for the working tree."},
          "path":{"type":"string","description":"Path of the file, relative to the workspace root."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string RevisionSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "revision":{"type":"string","description":"Revision that names one commit."}
        },"required":["workspaceId","revision"],"additionalProperties":false}
        """;

    private const string HistorySchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "revision":{"type":"string","description":"Revision to start from. Default HEAD."},
          "skip":{"type":"integer","minimum":0},
          "limit":{"type":"integer","minimum":1,"maximum":100,"description":"Default 50."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string BranchSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "name":{"type":"string","description":"Branch name."}
        },"required":["workspaceId","name"],"additionalProperties":false}
        """;

    private const string PathsSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "paths":{"type":"array","minItems":1,"maxItems":300,"items":{"type":"string"},"description":"Paths relative to the workspace root."}
        },"required":["workspaceId","paths"],"additionalProperties":false}
        """;

    private const string CommitSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "message":{"type":"string","description":"Commit message."}
        },"required":["workspaceId","message"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_git_status", WorkspaceSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitWorkspaceArgs, GetGitStatus, ct)),
        new("get_git_diff", ScopeSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitScopeArgs, GetGitDiff, ct)),
        new("get_file_diff", FileDiffSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitFileDiffArgs, GetFileDiff, ct)),
        new("get_changed_files", ScopeSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitScopeArgs, GetChangedFiles, ct)),
        new("get_current_branch", WorkspaceSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitWorkspaceArgs, GetCurrentBranch, ct)),
        new("list_branches", WorkspaceSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitWorkspaceArgs, ListBranches, ct)),
        new("get_commit", RevisionSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitRevisionArgs, GetCommit, ct)),
        new("get_commit_history", HistorySchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitHistoryArgs, GetCommitHistory, ct)),
        new("get_commit_diff", RevisionSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitRevisionArgs, GetCommitDiff, ct)),
        new("create_branch", BranchSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitBranchArgs, CreateBranch, ct)),
        new("switch_branch", BranchSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitBranchArgs, SwitchBranch, ct)),
        new("stage_files", PathsSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitPathsArgs, StageFiles, ct)),
        new("unstage_files", PathsSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitPathsArgs, UnstageFiles, ct)),
        new("commit_changes", CommitSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitCommitArgs, CommitChanges, ct)),
    ];

    private static async ValueTask<CallToolResult> GetGitStatus(GitWorkspaceArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var status = await GitWorkspaceView.StatusAsync(Git, Root(workspace), repository.Value.WorkspacePrefix, ct).ConfigureAwait(false);
        return Respond(status, Status, GitJsonContext.Default.GitStatusResult);
    }

    private static async ValueTask<CallToolResult> GetGitDiff(GitScopeArgs args, Workspace workspace, CancellationToken ct) =>
        await PatchAsync(workspace, args.Staged == true ? GitDiffScope.Staged : GitDiffScope.Unstaged, null, null, ct).ConfigureAwait(false);

    private static async ValueTask<CallToolResult> GetFileDiff(GitFileDiffArgs args, Workspace workspace, CancellationToken ct)
    {
        var path = WorkspacePath(workspace, args.Path);
        if (!path.IsSuccess)
        {
            return McpResults.Failure(path.Error);
        }

        return await PatchAsync(workspace, args.Staged == true ? GitDiffScope.Staged : GitDiffScope.Unstaged, null, [path.Value], ct).ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> GetChangedFiles(GitScopeArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var scope = args.Staged == true ? GitDiffScope.Staged : GitDiffScope.Unstaged;
        var files = await GitWorkspaceView.ChangedFilesAsync(Git, Root(workspace), repository.Value.WorkspacePrefix, scope, null, ct).ConfigureAwait(false);
        return Respond(files, ChangedFiles, GitJsonContext.Default.GitChangedFilesResult);
    }

    private static async ValueTask<CallToolResult> GetCurrentBranch(GitWorkspaceArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var head = await GitBranches.CurrentAsync(Git, Root(workspace), ct).ConfigureAwait(false);
        return Respond(head, h => new GitHeadResult(h.Branch, h.Oid), GitJsonContext.Default.GitHeadResult);
    }

    private static async ValueTask<CallToolResult> ListBranches(GitWorkspaceArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var branches = await GitBranches.ListAsync(Git, Root(workspace), ct).ConfigureAwait(false);
        if (!branches.IsSuccess)
        {
            return McpResults.Failure(branches.Error);
        }

        var local = branches.Value.Where(b => !b.IsRemote).ToArray();
        var shown = local.Take(MaxBranches)
            .Select(b => new GitBranchResult(b.Name, b.Oid, b.IsCurrent, b.Upstream, b.Ahead, b.Behind))
            .ToArray();
        return McpResults.Success(new GitBranchesResult(shown, local.Length > MaxBranches), GitJsonContext.Default.GitBranchesResult);
    }

    private static async ValueTask<CallToolResult> GetCommit(GitRevisionArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var page = await GitHistory.ReadAsync(Git, Root(workspace), args.Revision, 0, 1, cancellationToken: ct).ConfigureAwait(false);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        var commit = page.Value.Commits.FirstOrDefault();
        if (commit is null)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.NotFound, "No commit matches the revision."));
        }

        var messageTruncated = commit.Message.Length > MaxCommitMessageChars;
        var result = new GitCommitResult(
            commit.Hash,
            commit.Parents.ToArray(),
            commit.Author.Name,
            commit.Author.Email,
            commit.Author.Date,
            commit.Committer.Name,
            commit.Committer.Email,
            commit.Committer.Date,
            commit.Subject,
            messageTruncated ? commit.Message[..MaxCommitMessageChars] : commit.Message,
            messageTruncated);
        return McpResults.Success(result, GitJsonContext.Default.GitCommitResult);
    }

    private static async ValueTask<CallToolResult> GetCommitHistory(GitHistoryArgs args, Workspace workspace, CancellationToken ct)
    {
        var skip = args.Skip ?? 0;
        var limit = args.Limit ?? DefaultHistoryLimit;
        if (skip < 0)
        {
            return Invalid("skip must be 0 or greater.");
        }

        if (limit is < 1 or > MaxHistoryLimit)
        {
            return Invalid($"limit must be between 1 and {MaxHistoryLimit}.");
        }

        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var page = await GitHistory.ReadAsync(Git, Root(workspace), args.Revision, skip, limit, cancellationToken: ct).ConfigureAwait(false);
        return Respond(page, History, GitJsonContext.Default.GitHistoryResult);
    }

    private static async ValueTask<CallToolResult> GetCommitDiff(GitRevisionArgs args, Workspace workspace, CancellationToken ct) =>
        await PatchAsync(workspace, GitDiffScope.Commit, args.Revision, null, ct).ConfigureAwait(false);

    private static async ValueTask<CallToolResult> CreateBranch(GitBranchArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        return repository.IsSuccess
            ? McpResults.From(await GitBranches.CreateAsync(Git, Root(workspace), args.Name, ct).ConfigureAwait(false))
            : McpResults.Failure(repository.Error);
    }

    private static async ValueTask<CallToolResult> SwitchBranch(GitBranchArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        return repository.IsSuccess
            ? McpResults.From(await GitBranches.SwitchAsync(Git, Root(workspace), args.Name, ct).ConfigureAwait(false))
            : McpResults.Failure(repository.Error);
    }

    private static async ValueTask<CallToolResult> StageFiles(GitPathsArgs args, Workspace workspace, CancellationToken ct) =>
        await ChangeIndexAsync(args, workspace, (paths, root) => GitIndex.StageAsync(Git, root, paths, ct), ct).ConfigureAwait(false);

    private static async ValueTask<CallToolResult> UnstageFiles(GitPathsArgs args, Workspace workspace, CancellationToken ct) =>
        await ChangeIndexAsync(args, workspace, (paths, root) => GitIndex.UnstageAsync(Git, root, paths, ct), ct).ConfigureAwait(false);

    private static async ValueTask<CallToolResult> CommitChanges(GitCommitArgs args, Workspace workspace, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var commit = await GitWorkspaceView.CommitAsync(Git, Root(workspace), repository.Value.WorkspacePrefix, args.Message, ct).ConfigureAwait(false);
        return Respond(commit, hash => new GitHashResult(hash), GitJsonContext.Default.GitHashResult);
    }

    /// <summary>Runs an index change over the validated workspace paths (after the repository check).</summary>
    private static async ValueTask<CallToolResult> ChangeIndexAsync(
        GitPathsArgs args,
        Workspace workspace,
        Func<IReadOnlyList<string>, string, Task<OperationResult<Unit>>> change,
        CancellationToken ct)
    {
        if (args.Paths.Length is < 1 or > MaxPathsPerCall)
        {
            return Invalid($"paths must name between 1 and {MaxPathsPerCall} entries.");
        }

        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var paths = new string[args.Paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var path = WorkspacePath(workspace, args.Paths[i]);
            if (!path.IsSuccess)
            {
                return McpResults.Failure(path.Error);
            }

            paths[i] = path.Value;
        }

        return McpResults.From(await change(paths, Root(workspace)).ConfigureAwait(false));
    }

    private static async ValueTask<CallToolResult> PatchAsync(
        Workspace workspace,
        GitDiffScope scope,
        string? revision,
        IReadOnlyList<string>? paths,
        CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var patch = await GitWorkspaceView.PatchAsync(Git, Root(workspace), scope, revision, paths, ct).ConfigureAwait(false);
        return Respond(patch, p => new GitPatchResult(p.Text, p.Truncated), GitJsonContext.Default.GitPatchResult);
    }

    private static async ValueTask<OperationResult<GitRepository>> RepositoryAsync(Workspace workspace, CancellationToken ct)
    {
        var repository = await GitRepository.DetectAsync(Git, Root(workspace), ct).ConfigureAwait(false);
        return repository.State == GitRepositoryState.Repository
            ? OperationResult.Success(repository)
            : OperationResult<GitRepository>.Failure(repository.Error!);
    }

    /// <summary>
    /// Maps a workspace-relative input to a git pathspec relative to the workspace root (git runs there). Pathspec magic
    /// (a leading ':') is refused, because it could name paths outside the workspace.
    /// </summary>
    private static OperationResult<string> WorkspacePath(Workspace workspace, string path)
    {
        if (path.StartsWith(':'))
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "Pathspec magic is not accepted; name a plain workspace-relative path.");
        }

        var resolved = workspace.Root.Resolve(path);
        if (!resolved.IsSuccess)
        {
            return OperationResult<string>.Failure(resolved.Error);
        }

        var relative = resolved.Value.Relative.Value;
        return OperationResult.Success(relative.Length == 0 ? "." : relative);
    }

    private static string Root(Workspace workspace) => workspace.Root.Path.Value;

    private static CallToolResult Respond<TIn, TOut>(OperationResult<TIn> result, Func<TIn, TOut> map, JsonTypeInfo<TOut> type) =>
        result.IsSuccess ? McpResults.Success(map(result.Value), type) : McpResults.Failure(result.Error);

    private static GitStatusResult Status(GitWorkspaceStatus status) =>
        new(
            status.Branch.Head,
            status.Branch.Oid,
            status.Branch.Upstream,
            status.Branch.Ahead,
            status.Branch.Behind,
            status.Entries.Select(e => new GitEntryResult(e.Kind.ToString(), e.Index.ToString(), e.Worktree.ToString(), e.Path, e.OriginalPath)).ToArray(),
            status.Truncated);

    private static GitChangedFilesResult ChangedFiles(GitWorkspaceChangedFiles files) =>
        new(
            files.Files.Select(f => new GitChangedFileResult(f.State.ToString(), f.Path, f.OriginalPath, f.Similarity)).ToArray(),
            files.Truncated);

    private static GitHistoryResult History(GitHistoryPage page) =>
        new(
            page.Commits.Select(c => new GitCommitSummary(
                c.Hash,
                c.Parents.ToArray(),
                c.Author.Name,
                c.Author.Date,
                c.Subject.Length > MaxSubjectChars ? c.Subject[..MaxSubjectChars] : c.Subject)).ToArray(),
            page.HasMore);

    private static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));
}
