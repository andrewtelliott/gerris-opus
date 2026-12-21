using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Tools.Git;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Git tool rows (G-273 read-only queries, G-274 mutations). Every tool runs git in the workspace root: paths are
/// workspace-relative, and results and mutations never reach outside the workspace (see <see cref="GitWorkspaceView"/>).
/// Listings, patches and the commit message are paged with <see cref="McpPaging"/>; a page's <c>nextCursor</c> continues it.
/// </summary>
internal static class GitTools
{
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

    private const string PagedWorkspaceSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string ScopeSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "staged":{"type":"boolean","description":"true for the index; false (default) for the working tree."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string FileDiffSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "staged":{"type":"boolean","description":"true for the index; false (default) for the working tree."},
          "path":{"type":"string","description":"Path of the file, relative to the workspace root."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string RevisionSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "revision":{"type":"string","description":"Revision that names one commit."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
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
        new("get_git_status", PagedWorkspaceSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitPagedArgs, (args, ws, c) => GetGitStatus(args, ws, Trusted(call, ws), c), ct), GitJsonContext.Default.GitStatusResult),
        new("get_git_diff", ScopeSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitScopeArgs, (args, ws, c) => GetGitDiff(args, ws, Trusted(call, ws), c), ct), GitJsonContext.Default.GitPatchResult),
        new("get_file_diff", FileDiffSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitFileDiffArgs, (args, ws, c) => GetFileDiff(args, ws, Trusted(call, ws), c), ct), GitJsonContext.Default.GitPatchResult),
        new("get_changed_files", ScopeSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitScopeArgs, (args, ws, c) => GetChangedFiles(args, ws, Trusted(call, ws), c), ct), GitJsonContext.Default.GitChangedFilesResult),
        new("get_current_branch", WorkspaceSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitWorkspaceArgs, GetCurrentBranch, ct), GitJsonContext.Default.GitHeadResult),
        new("list_branches", PagedWorkspaceSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitPagedArgs, ListBranches, ct), GitJsonContext.Default.GitBranchesResult),
        new("get_commit", RevisionSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitRevisionArgs, GetCommit, ct), GitJsonContext.Default.GitCommitResult),
        new("get_commit_history", HistorySchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitHistoryArgs, GetCommitHistory, ct), GitJsonContext.Default.GitHistoryResult),
        new("get_commit_diff", RevisionSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitRevisionArgs, (args, ws, c) => GetCommitDiff(args, ws, Trusted(call, ws), c), ct), GitJsonContext.Default.GitPatchResult),
        new("create_branch", BranchSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitBranchArgs, (args, ws, c) => CreateBranch(args, ws, Trusted(call, ws), c), ct), McpJsonContext.Default.Unit),
        new("switch_branch", BranchSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitBranchArgs, (args, ws, c) => SwitchBranch(args, ws, Trusted(call, ws), c), ct), McpJsonContext.Default.Unit),
        new("stage_files", PathsSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitPathsArgs, (args, ws, c) => StageFiles(args, ws, Trusted(call, ws), c), ct), McpJsonContext.Default.Unit),
        new("unstage_files", PathsSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitPathsArgs, (args, ws, c) => UnstageFiles(args, ws, Trusted(call, ws), c), ct), McpJsonContext.Default.Unit),
        new("commit_changes", CommitSchema, (call, ct) => call.WithWorkspaceAsync(GitJsonContext.Default.GitCommitArgs, (args, ws, c) => CommitChanges(args, ws, Trusted(call, ws), c), ct), GitJsonContext.Default.GitHashResult),
    ];

    private static async ValueTask<CallToolResult> GetGitStatus(GitPagedArgs args, Workspace workspace, bool trusted, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var status = await GitWorkspaceView.StatusAsync(Git, Root(workspace), repository.Value.WorkspacePrefix, trusted, ct).ConfigureAwait(false);
        if (!status.IsSuccess)
        {
            return McpResults.Failure(status.Error);
        }

        var branch = status.Value.Branch;
        var entries = status.Value.Entries
            .Select(e => new GitEntryResult(e.Kind.ToString(), e.Index.ToString(), e.Worktree.ToString(), e.Path, e.OriginalPath))
            .ToArray();
        return Paged(
            entries,
            args.Cursor,
            GitJsonContext.Default.GitEntryResult,
            (page, next) => new GitStatusResult(branch.Head, branch.Oid, branch.Upstream, branch.Ahead, branch.Behind, page, next),
            GitJsonContext.Default.GitStatusResult);
    }

    private static async ValueTask<CallToolResult> GetGitDiff(GitScopeArgs args, Workspace workspace, bool trusted, CancellationToken ct) =>
        await PatchAsync(workspace, args.Staged == true ? GitDiffScope.Staged : GitDiffScope.Unstaged, null, null, args.Cursor, trusted, ct).ConfigureAwait(false);

    private static async ValueTask<CallToolResult> GetFileDiff(GitFileDiffArgs args, Workspace workspace, bool trusted, CancellationToken ct)
    {
        var path = WorkspacePath(workspace, args.Path);
        if (!path.IsSuccess)
        {
            return McpResults.Failure(path.Error);
        }

        return await PatchAsync(workspace, args.Staged == true ? GitDiffScope.Staged : GitDiffScope.Unstaged, null, [path.Value], args.Cursor, trusted, ct).ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> GetChangedFiles(GitScopeArgs args, Workspace workspace, bool trusted, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var scope = args.Staged == true ? GitDiffScope.Staged : GitDiffScope.Unstaged;
        var files = await GitWorkspaceView.ChangedFilesAsync(Git, Root(workspace), repository.Value.WorkspacePrefix, scope, null, trusted, ct).ConfigureAwait(false);
        if (!files.IsSuccess)
        {
            return McpResults.Failure(files.Error);
        }

        var items = files.Value.Files
            .Select(f => new GitChangedFileResult(f.State.ToString(), f.Path, f.OriginalPath, f.Similarity))
            .ToArray();
        return Paged(
            items,
            args.Cursor,
            GitJsonContext.Default.GitChangedFileResult,
            (page, next) => new GitChangedFilesResult(page, next),
            GitJsonContext.Default.GitChangedFilesResult);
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

    private static async ValueTask<CallToolResult> ListBranches(GitPagedArgs args, Workspace workspace, CancellationToken ct)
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

        var local = branches.Value
            .Where(b => !b.IsRemote)
            .Select(b => new GitBranchResult(b.Name, b.Oid, b.IsCurrent, b.Upstream, b.Ahead, b.Behind))
            .ToArray();
        return Paged(
            local,
            args.Cursor,
            GitJsonContext.Default.GitBranchResult,
            (page, next) => new GitBranchesResult(page, next),
            GitJsonContext.Default.GitBranchesResult);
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

        var message = McpPaging.Text(commit.Message, TextVersion(commit.Message), args.Cursor);
        if (!message.IsSuccess)
        {
            return McpResults.Failure(message.Error);
        }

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
            message.Value.Text,
            message.Value.NextCursor);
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

    private static async ValueTask<CallToolResult> GetCommitDiff(GitRevisionArgs args, Workspace workspace, bool trusted, CancellationToken ct) =>
        await PatchAsync(workspace, GitDiffScope.Commit, args.Revision, null, args.Cursor, trusted, ct).ConfigureAwait(false);

    /// <summary>Whether the engine trusts the workspace root; the trust gate of <see cref="GitHooks"/> reads it.</summary>
    private static bool Trusted(McpToolCall call, Workspace workspace) => call.Session.Engine.IsTrusted(workspace.Root);

    private static async ValueTask<CallToolResult> CreateBranch(GitBranchArgs args, Workspace workspace, bool trusted, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var gate = await GitHooks.RequireTrustAsync(Git, Root(workspace), trusted, GitTrustedOperation.CreateBranch, ct).ConfigureAwait(false);
        return gate.IsSuccess
            ? McpResults.From(await GitBranches.CreateAsync(Git, Root(workspace), args.Name, ct).ConfigureAwait(false))
            : McpResults.Failure(gate.Error);
    }

    private static async ValueTask<CallToolResult> SwitchBranch(GitBranchArgs args, Workspace workspace, bool trusted, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var gate = await GitHooks.RequireTrustAsync(Git, Root(workspace), trusted, GitTrustedOperation.Switch, ct).ConfigureAwait(false);
        return gate.IsSuccess
            ? McpResults.From(await GitBranches.SwitchAsync(Git, Root(workspace), args.Name, ct).ConfigureAwait(false))
            : McpResults.Failure(gate.Error);
    }

    private static async ValueTask<CallToolResult> StageFiles(GitPathsArgs args, Workspace workspace, bool trusted, CancellationToken ct) =>
        await ChangeIndexAsync(args, workspace, trusted, GitTrustedOperation.Stage, (paths, root) => GitIndex.StageAsync(Git, root, paths, ct), ct).ConfigureAwait(false);

    private static async ValueTask<CallToolResult> UnstageFiles(GitPathsArgs args, Workspace workspace, bool trusted, CancellationToken ct) =>
        await ChangeIndexAsync(args, workspace, trusted, GitTrustedOperation.Unstage, (paths, root) => GitIndex.UnstageAsync(Git, root, paths, ct), ct).ConfigureAwait(false);

    private static async ValueTask<CallToolResult> CommitChanges(GitCommitArgs args, Workspace workspace, bool trusted, CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var commit = await GitWorkspaceView.CommitAsync(Git, Root(workspace), repository.Value.WorkspacePrefix, args.Message, trusted, ct).ConfigureAwait(false);
        return Respond(commit, hash => new GitHashResult(hash), GitJsonContext.Default.GitHashResult);
    }

    /// <summary>Runs an index change over the validated workspace paths (after the repository and trust checks).</summary>
    private static async ValueTask<CallToolResult> ChangeIndexAsync(
        GitPathsArgs args,
        Workspace workspace,
        bool trusted,
        GitTrustedOperation operation,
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

        var gate = await GitHooks.RequireTrustAsync(Git, Root(workspace), trusted, operation, ct).ConfigureAwait(false);
        if (!gate.IsSuccess)
        {
            return McpResults.Failure(gate.Error);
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

    /// <summary>One page of a patch; the cursor is versioned by the patch text, so a changed patch makes it stale.</summary>
    private static async ValueTask<CallToolResult> PatchAsync(
        Workspace workspace,
        GitDiffScope scope,
        string? revision,
        IReadOnlyList<string>? paths,
        string? cursor,
        bool trusted,
        CancellationToken ct)
    {
        var repository = await RepositoryAsync(workspace, ct).ConfigureAwait(false);
        if (!repository.IsSuccess)
        {
            return McpResults.Failure(repository.Error);
        }

        var patch = await GitWorkspaceView.PatchAsync(Git, Root(workspace), scope, revision, paths, trusted, ct).ConfigureAwait(false);
        if (!patch.IsSuccess)
        {
            return McpResults.Failure(patch.Error);
        }

        var page = McpPaging.Text(patch.Value.Text, TextVersion(patch.Value.Text), cursor);
        return page.IsSuccess
            ? McpResults.Success(new GitPatchResult(page.Value.Text, page.Value.NextCursor), GitJsonContext.Default.GitPatchResult)
            : McpResults.Failure(page.Error);
    }

    private static async ValueTask<OperationResult<GitRepository>> RepositoryAsync(Workspace workspace, CancellationToken ct)
    {
        var repository = await GitRepository.DetectAsync(Git, Root(workspace), ct).ConfigureAwait(false);
        return repository.State == GitRepositoryState.Repository
            ? OperationResult.Success(repository)
            : OperationResult<GitRepository>.Failure(repository.Error!);
    }

    /// <summary>
    /// Maps a workspace-relative input to a git pathspec relative to the workspace root (git runs there). The path names the
    /// directory entry itself, so a link is staged as a link and never as its target. Empty paths and pathspec magic (a
    /// leading ':') are refused: magic could name paths outside the workspace.
    /// </summary>
    private static OperationResult<string> WorkspacePath(Workspace workspace, string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "A path must be a non-empty string.");
        }

        if (path.StartsWith(':'))
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "Pathspec magic is not accepted; name a plain workspace-relative path.");
        }

        var resolved = workspace.Root.ResolveEntry(path);
        if (!resolved.IsSuccess)
        {
            return OperationResult<string>.Failure(resolved.Error);
        }

        var relative = resolved.Value.Relative.Value;
        return OperationResult.Success(relative.Length == 0 ? "." : relative);
    }

    private static string Root(Workspace workspace) => workspace.Root.Path.Value;

    /// <summary>
    /// Pages a listing: the version is the hash of the serialized items, so a cursor from before a change is stale.
    /// </summary>
    private static CallToolResult Paged<TItem, TResult>(
        IReadOnlyList<TItem> items,
        string? cursor,
        JsonTypeInfo<TItem> itemType,
        Func<IReadOnlyList<TItem>, string?, TResult> build,
        JsonTypeInfo<TResult> resultType)
    {
        var page = McpPaging.Items(items, ItemsVersion(items, itemType), cursor, itemType);
        return page.IsSuccess
            ? McpResults.Success(build(page.Value.Items, page.Value.NextCursor), resultType)
            : McpResults.Failure(page.Error);
    }

    private static string ItemsVersion<T>(IReadOnlyList<T> items, JsonTypeInfo<T> itemType)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var item in items)
        {
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(item, itemType));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string TextVersion(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static CallToolResult Respond<TIn, TOut>(OperationResult<TIn> result, Func<TIn, TOut> map, JsonTypeInfo<TOut> type) =>
        result.IsSuccess ? McpResults.Success(map(result.Value), type) : McpResults.Failure(result.Error);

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
