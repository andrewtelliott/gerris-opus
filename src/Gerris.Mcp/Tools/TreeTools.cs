using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Tree and metadata tool rows (G-246): bounded listings and one-entry lookups, all paths relative to the root.</summary>
internal static class TreeTools
{
    /// <summary>Page size when a call names none.</summary>
    internal const int DefaultLimit = 100;

    /// <summary>Largest page a call may request; keeps each response far below the 64 KiB cap.</summary>
    internal const int MaxLimit = 200;

    /// <summary>Depth of <c>get_workspace_tree</c> when a call names none.</summary>
    internal const int DefaultDepth = 3;

    private const string TreeArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"path":{"type":"string"},"maxDepth":{"type":"integer","minimum":1},"limit":{"type":"integer","minimum":1,"maximum":200},"cursor":{"type":"string"}},"required":["workspaceId"],"additionalProperties":false}""";
    private const string ListArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"path":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":200},"cursor":{"type":"string"}},"required":["workspaceId"],"additionalProperties":false}""";
    private const string InfoArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"path":{"type":"string","minLength":1}},"required":["workspaceId","path"],"additionalProperties":false}""";

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_workspace_tree", TreeArguments, McpToolAdapters.Sync(GetWorkspaceTree), TreeToolsJson.Default.EntryPage),
        new("list_files", ListArguments, McpToolAdapters.Sync(ListFiles), TreeToolsJson.Default.EntryPage),
        new("get_file_info", InfoArguments, McpToolAdapters.Sync(GetFileInfo), TreeToolsJson.Default.FileEntryInfo),
    ];

    private static CallToolResult GetWorkspaceTree(McpToolCall call) =>
        call.WithWorkspace(TreeToolsJson.Default.WorkspaceTreeArgs, (args, workspace) =>
        {
            var limit = PageLimit(args.Limit);
            return limit.IsSuccess
                ? McpResults.From(Bounded(size => workspace.Files.TreePage(args.Path ?? ".", args.MaxDepth ?? DefaultDepth, size, args.Cursor), limit.Value), TreeToolsJson.Default.EntryPage)
                : McpResults.From(OperationResult<EntryPage>.Failure(limit.Error), TreeToolsJson.Default.EntryPage);
        });

    private static CallToolResult ListFiles(McpToolCall call) =>
        call.WithWorkspace(TreeToolsJson.Default.ListFilesArgs, (args, workspace) =>
        {
            var limit = PageLimit(args.Limit);
            return limit.IsSuccess
                ? McpResults.From(Bounded(size => workspace.Files.ListPage(args.Path ?? ".", size, args.Cursor), limit.Value), TreeToolsJson.Default.EntryPage)
                : McpResults.From(OperationResult<EntryPage>.Failure(limit.Error), TreeToolsJson.Default.EntryPage);
        });

    private static CallToolResult GetFileInfo(McpToolCall call) =>
        call.WithWorkspace(TreeToolsJson.Default.FileInfoArgs, (args, workspace) =>
            McpResults.From(FileEntryInfo.FromResult(workspace.Files.GetMetadata(args.Path)), TreeToolsJson.Default.FileEntryInfo));

    /// <summary>
    /// The page <paramref name="query"/> returns for <paramref name="limit"/>, cut to the entries that fit one MCP response.
    /// When entries are cut, the query runs again with the smaller size so the cursor resumes at the first entry not returned.
    /// </summary>
    private static OperationResult<EntryPage> Bounded(Func<int, OperationResult<FilePage>> query, int limit)
    {
        var page = query(limit);
        if (!page.IsSuccess)
        {
            return EntryPage.From(page);
        }

        var fitting = McpPaging.Items(page.Value.Entries.Select(FileEntryInfo.From).ToList(), "tree", null, TreeToolsJson.Default.FileEntryInfo);
        if (!fitting.IsSuccess)
        {
            return OperationResult<EntryPage>.Failure(fitting.Error);
        }

        return fitting.Value.Items.Count == page.Value.Entries.Count
            ? EntryPage.From(page)
            : EntryPage.From(query(fitting.Value.Items.Count));
    }

    private static OperationResult<int> PageLimit(int? requested)
    {
        var limit = requested ?? DefaultLimit;
        return limit is >= 1 and <= MaxLimit
            ? OperationResult.Success(limit)
            : OperationResult<int>.Failure(ErrorCodes.InvalidArgument, $"limit must be between 1 and {MaxLimit}.");
    }
}

/// <summary>Arguments of <c>get_workspace_tree</c>: a bounded, depth-limited walk below <c>path</c>.</summary>
internal sealed record WorkspaceTreeArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public string? Path { get; init; }
    public int? MaxDepth { get; init; }
    public int? Limit { get; init; }
    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>list_files</c>: one directory level below <c>path</c>.</summary>
internal sealed record ListFilesArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public string? Path { get; init; }
    public int? Limit { get; init; }
    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_file_info</c>: metadata of one entry (links described, never followed).</summary>
internal sealed record FileInfoArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public required string Path { get; init; }
}

/// <summary>One workspace entry as MCP reports it: <c>path</c> is relative to the root, <c>kind</c> is <c>file</c> or <c>directory</c>.</summary>
/// <param name="Path">Workspace-relative path using forward slashes.</param>
/// <param name="Kind">Whether the entry is a file or a directory.</param>
/// <param name="Length">Size in bytes (0 for directories and links).</param>
/// <param name="LastWriteUtc">Last write time of the entry.</param>
/// <param name="IsLink">The entry itself is a symbolic link.</param>
/// <param name="Unreadable">A directory whose listing failed; omitted from the JSON unless true.</param>
internal sealed record FileEntryInfo(string Path, string Kind, long Length, DateTimeOffset LastWriteUtc, bool IsLink, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Unreadable = false)
{
    /// <summary>Maps a service entry to its MCP shape.</summary>
    public static FileEntryInfo From(FileEntry entry) =>
        new(entry.Path.Value, entry.Kind == FileEntryKind.Directory ? "directory" : "file", entry.Length, entry.LastWriteUtc, entry.IsLink, entry.IsUnreadable);

    /// <summary>Maps a service lookup result, keeping its error.</summary>
    public static OperationResult<FileEntryInfo> FromResult(OperationResult<FileEntry> result) =>
        result.IsSuccess ? OperationResult.Success(From(result.Value)) : OperationResult<FileEntryInfo>.Failure(result.Error);
}

/// <summary>One bounded page of entries; <c>nextCursor</c> is absent on the last page and is passed back unchanged to fetch the next.</summary>
/// <param name="Entries">Up to the requested limit of entries, in listing order.</param>
/// <param name="NextCursor">Continuation cursor, or null when there is nothing after this page.</param>
internal sealed record EntryPage(IReadOnlyList<FileEntryInfo> Entries, string? NextCursor)
{
    /// <summary>Maps a service page, keeping its error.</summary>
    public static OperationResult<EntryPage> From(OperationResult<FilePage> page) =>
        page.IsSuccess
            ? OperationResult.Success(new EntryPage(page.Value.Entries.Select(FileEntryInfo.From).ToList(), page.Value.NextCursor))
            : OperationResult<EntryPage>.Failure(page.Error);
}

/// <summary>Source-generated JSON contract for the tree and metadata tools (NativeAOT-safe; same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WorkspaceTreeArgs))]
[JsonSerializable(typeof(ListFilesArgs))]
[JsonSerializable(typeof(FileInfoArgs))]
[JsonSerializable(typeof(EntryPage))]
[JsonSerializable(typeof(FileEntryInfo))]
internal sealed partial class TreeToolsJson : JsonSerializerContext;
