using System.Text.Json.Serialization;

namespace Gerris.Mcp;

/// <summary>Arguments of the Git tools that take only a workspace.</summary>
internal sealed class GitWorkspaceArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
}

/// <summary>Arguments of <c>get_git_status</c> and <c>list_branches</c>: one page, continued with <see cref="Cursor"/>.</summary>
internal sealed class GitPagedArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_git_diff</c> and <c>get_changed_files</c>: the index (<see cref="Staged"/>) or the working tree.</summary>
internal sealed class GitScopeArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public bool? Staged { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_file_diff</c>.</summary>
internal sealed class GitFileDiffArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public bool? Staged { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_commit</c> and <c>get_commit_diff</c>: one revision that names one commit.</summary>
internal sealed class GitRevisionArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Revision { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_commit_history</c>: the history of one revision (HEAD when absent), one page at a time.</summary>
internal sealed class GitHistoryArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? Revision { get; init; }

    public int? Skip { get; init; }

    public int? Limit { get; init; }
}

/// <summary>Arguments of <c>create_branch</c> and <c>switch_branch</c>.</summary>
internal sealed class GitBranchArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Name { get; init; }
}

/// <summary>Arguments of <c>stage_files</c> and <c>unstage_files</c>: workspace-relative paths.</summary>
internal sealed class GitPathsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string[] Paths { get; init; }
}

/// <summary>Arguments of <c>commit_changes</c>.</summary>
internal sealed class GitCommitArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Message { get; init; }
}

/// <summary>One status entry; <see cref="Index"/> and <see cref="Worktree"/> are the porcelain states by name.</summary>
internal sealed record GitEntryResult(string Kind, string Index, string Worktree, string Path, string? OriginalPath);

/// <summary>Result of <c>get_git_status</c>: one page of entries; <see cref="NextCursor"/> continues it.</summary>
internal sealed record GitStatusResult(
    string? Head,
    string? Oid,
    string? Upstream,
    int? Ahead,
    int? Behind,
    IReadOnlyList<GitEntryResult> Entries,
    string? NextCursor);

/// <summary>Result of <c>get_git_diff</c>, <c>get_file_diff</c> and <c>get_commit_diff</c>: one page of patch text.</summary>
internal sealed record GitPatchResult(string Text, string? NextCursor);

/// <summary>One changed file; <see cref="State"/> is the change kind by name.</summary>
internal sealed record GitChangedFileResult(string State, string Path, string? OriginalPath, int? Similarity);

/// <summary>Result of <c>get_changed_files</c>: one page of files.</summary>
internal sealed record GitChangedFilesResult(IReadOnlyList<GitChangedFileResult> Files, string? NextCursor);

/// <summary>Result of <c>get_current_branch</c>: <see cref="Branch"/> is null on a detached HEAD, <see cref="Oid"/> null before the first commit.</summary>
internal sealed record GitHeadResult(string? Branch, string? Oid);

/// <summary>One local branch.</summary>
internal sealed record GitBranchResult(string Name, string Oid, bool IsCurrent, string? Upstream, int? Ahead, int? Behind);

/// <summary>Result of <c>list_branches</c>: one page of local branches.</summary>
internal sealed record GitBranchesResult(IReadOnlyList<GitBranchResult> Branches, string? NextCursor);

/// <summary>Result of <c>get_commit</c>; <see cref="Message"/> is one page of the message and <see cref="NextCursor"/> continues it.</summary>
internal sealed record GitCommitResult(
    string Hash,
    string[] Parents,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthorDate,
    string CommitterName,
    string CommitterEmail,
    DateTimeOffset CommitterDate,
    string Subject,
    string Message,
    string? NextCursor);

/// <summary>One commit of a history page.</summary>
internal sealed record GitCommitSummary(string Hash, string[] Parents, string AuthorName, DateTimeOffset AuthorDate, string Subject);

/// <summary>Result of <c>get_commit_history</c>: one page; <see cref="HasMore"/> means the next page starts at skip + count.</summary>
internal sealed record GitHistoryResult(GitCommitSummary[] Commits, bool HasMore);

/// <summary>Result of <c>commit_changes</c>: the full hash of the new commit.</summary>
internal sealed record GitHashResult(string Hash);

/// <summary>The one source-generated JSON contract for the Git tools (NativeAOT-safe); options match <see cref="McpJsonContext"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(GitWorkspaceArgs))]
[JsonSerializable(typeof(GitPagedArgs))]
[JsonSerializable(typeof(GitScopeArgs))]
[JsonSerializable(typeof(GitFileDiffArgs))]
[JsonSerializable(typeof(GitRevisionArgs))]
[JsonSerializable(typeof(GitHistoryArgs))]
[JsonSerializable(typeof(GitBranchArgs))]
[JsonSerializable(typeof(GitPathsArgs))]
[JsonSerializable(typeof(GitCommitArgs))]
[JsonSerializable(typeof(GitEntryResult))]
[JsonSerializable(typeof(GitStatusResult))]
[JsonSerializable(typeof(GitPatchResult))]
[JsonSerializable(typeof(GitChangedFileResult))]
[JsonSerializable(typeof(GitChangedFilesResult))]
[JsonSerializable(typeof(GitHeadResult))]
[JsonSerializable(typeof(GitBranchResult))]
[JsonSerializable(typeof(GitBranchesResult))]
[JsonSerializable(typeof(GitCommitResult))]
[JsonSerializable(typeof(GitHistoryResult))]
[JsonSerializable(typeof(GitHashResult))]
internal sealed partial class GitJsonContext : JsonSerializerContext;
