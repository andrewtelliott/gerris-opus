using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Search tool rows (G-254): literal, regex and file-name search through the services the desktop search uses
/// (<see cref="TextSearch"/>, <see cref="WorkspaceSearch"/>), so the same query returns the same matches.
/// </summary>
internal static class SearchTools
{
    /// <summary>Largest match count one search returns; bounds the response size.</summary>
    internal const int MaxMatches = 1000;

    /// <summary>Most files one <c>search_workspace</c> page returns; bounds the response size.</summary>
    internal const int MaxFilesPerPage = 50;

    /// <summary>Most file names one <c>find_files</c> call returns; bounds the response size.</summary>
    internal const int MaxFileResults = 200;

    private const int DefaultMatches = 200;
    private const int DefaultFilesPerPage = 20;
    private const int DefaultFileResults = 50;

    private const string SearchDocumentSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Path of the document, relative to the workspace root."},
          "pattern":{"type":"string","description":"Text to find, or a regular expression when isRegex is true."},
          "matchCase":{"type":"boolean","description":"Case-sensitive match. Default false."},
          "isRegex":{"type":"boolean","description":"Treat pattern as a regular expression. Default false."},
          "maxMatches":{"type":"integer","minimum":1,"maximum":1000,"description":"Matches to return. Default 200."}
        },"required":["workspaceId","path","pattern"],"additionalProperties":false}
        """;

    private const string SearchWorkspaceSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "pattern":{"type":"string","description":"Text to find, or a regular expression when isRegex is true."},
          "matchCase":{"type":"boolean","description":"Case-sensitive match. Default false."},
          "isRegex":{"type":"boolean","description":"Treat pattern as a regular expression. Default false."},
          "maxFiles":{"type":"integer","minimum":1,"maximum":50,"description":"Files per page. Default 20."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
        },"required":["workspaceId","pattern"],"additionalProperties":false}
        """;

    private const string FindFilesSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "text":{"type":"string","description":"Text the file name (or workspace path, when it contains '/') must contain."},
          "matchCase":{"type":"boolean","description":"Case-sensitive match. Default false."},
          "maxResults":{"type":"integer","minimum":1,"maximum":200,"description":"Files to return. Default 50."}
        },"required":["workspaceId","text"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("search_document", SearchDocumentSchema, McpToolAdapters.Sync(SearchDocument)),
        new("search_workspace", SearchWorkspaceSchema, McpToolAdapters.Sync(SearchWorkspace)),
        new("find_files", FindFilesSchema, McpToolAdapters.Sync(FindFiles)),
    ];

    /// <summary>The query every search and replace tool builds from its arguments.</summary>
    internal static SearchQuery ToQuery(string pattern, bool? matchCase, bool? isRegex) =>
        new(pattern, matchCase ?? false, isRegex ?? false);

    /// <summary>An <c>invalid_argument</c> tool error: the model can read it and retry.</summary>
    internal static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));

    private static CallToolResult SearchDocument(McpToolCall call) =>
        call.WithWorkspace(SearchJsonContext.Default.SearchDocumentArgs, SearchDocumentIn);

    private static CallToolResult SearchDocumentIn(SearchDocumentArgs args, Workspace workspace)
    {
        var maxMatches = args.MaxMatches ?? DefaultMatches;
        if (maxMatches is < 1 or > MaxMatches)
        {
            return Invalid($"maxMatches must be between 1 and {MaxMatches}.");
        }

        var opened = workspace.Documents.Open(args.Path);
        if (!opened.IsSuccess)
        {
            return McpResults.Failure(opened.Error);
        }

        using var snapshot = opened.Value.Document.CaptureSnapshot();
        var found = TextSearch.FindAll(snapshot.Text, ToQuery(args.Pattern, args.MatchCase, args.IsRegex), maxMatches);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        var matches = found.Value.Matches.Select(m => new DocumentMatch(m.Range.Start, m.Range.End, m.Line)).ToList();
        return McpResults.Success(
            new DocumentSearchResult(opened.Value.Id.Path.Value, snapshot.Version.Value, matches, found.Value.Truncated),
            SearchJsonContext.Default.DocumentSearchResult);
    }

    private static CallToolResult SearchWorkspace(McpToolCall call) =>
        call.WithWorkspace(SearchJsonContext.Default.SearchWorkspaceArgs, SearchWorkspaceIn);

    private static CallToolResult SearchWorkspaceIn(SearchWorkspaceArgs args, Workspace workspace)
    {
        var maxFiles = args.MaxFiles ?? DefaultFilesPerPage;
        if (maxFiles is < 1 or > MaxFilesPerPage)
        {
            return Invalid($"maxFiles must be between 1 and {MaxFilesPerPage}.");
        }

        var page = workspace.Search.SearchPage(ToQuery(args.Pattern, args.MatchCase, args.IsRegex), maxFiles, args.Cursor);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        var files = page.Value.Files
            .Select(f => new FileMatches(
                f.Path.Value,
                f.Matches.Select(m => new LineMatch(m.Line, m.Column, m.Range.Start, m.Range.End, m.LineText)).ToList(),
                f.Truncated))
            .ToList();
        var skipped = page.Value.Skipped;
        return McpResults.Success(
            new WorkspaceSearchResult(
                files,
                page.Value.NextCursor,
                page.Value.FilesScanned,
                new SearchSkipCounts(skipped.Binary, skipped.TooLarge, skipped.Unreadable)),
            SearchJsonContext.Default.WorkspaceSearchResult);
    }

    private static CallToolResult FindFiles(McpToolCall call) =>
        call.WithWorkspace(SearchJsonContext.Default.FindFilesArgs, FindFilesIn);

    private static CallToolResult FindFilesIn(FindFilesArgs args, Workspace workspace)
    {
        var maxResults = args.MaxResults ?? DefaultFileResults;
        if (maxResults is < 1 or > MaxFileResults)
        {
            return Invalid($"maxResults must be between 1 and {MaxFileResults}.");
        }

        var found = workspace.Search.FindFiles(new FileNameQuery(args.Text, args.MatchCase ?? false), maxResults);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        var files = found.Value.Matches
            .Select(m => new FoundFile(m.Path.Value, m.Kind.ToString().ToLowerInvariant()))
            .ToList();
        return McpResults.Success(
            new FindFilesResult(files, found.Value.Truncated, found.Value.FilesScanned),
            SearchJsonContext.Default.FindFilesResult);
    }
}

internal sealed class SearchDocumentArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required string Pattern { get; init; }

    public bool? MatchCase { get; init; }

    public bool? IsRegex { get; init; }

    public int? MaxMatches { get; init; }
}

internal sealed class SearchWorkspaceArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Pattern { get; init; }

    public bool? MatchCase { get; init; }

    public bool? IsRegex { get; init; }

    public int? MaxFiles { get; init; }

    public string? Cursor { get; init; }
}

internal sealed class FindFilesArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Text { get; init; }

    public bool? MatchCase { get; init; }

    public int? MaxResults { get; init; }
}

/// <summary>One match in a document; <see cref="Start"/> and <see cref="End"/> are UTF-16 offsets.</summary>
internal sealed record DocumentMatch(int Start, int End, int Line);

/// <summary>Result of <c>search_document</c>: matches in the document's current text (unsaved changes included).</summary>
internal sealed record DocumentSearchResult(string Path, long Version, IReadOnlyList<DocumentMatch> Matches, bool Truncated);

/// <summary>One match in a workspace file, with its line text.</summary>
internal sealed record LineMatch(int Line, int Column, int Start, int End, string LineText);

/// <summary>The matches of one file in a <c>search_workspace</c> page.</summary>
internal sealed record FileMatches(string Path, IReadOnlyList<LineMatch> Matches, bool Truncated);

/// <summary>Files the search left out, by reason.</summary>
internal sealed record SearchSkipCounts(int Binary, int TooLarge, int Unreadable);

/// <summary>
/// Result of <c>search_workspace</c>: one page. Pass <see cref="NextCursor"/> back to continue; null means the search
/// is complete.
/// </summary>
internal sealed record WorkspaceSearchResult(IReadOnlyList<FileMatches> Files, string? NextCursor, int FilesScanned, SearchSkipCounts Skipped);

/// <summary>A file whose name matched; <see cref="Kind"/> is <c>exact</c>, <c>prefix</c> or <c>substring</c>.</summary>
internal sealed record FoundFile(string Path, string Kind);

/// <summary>Result of <c>find_files</c>: exact matches first, then prefixes, then substrings.</summary>
internal sealed record FindFilesResult(IReadOnlyList<FoundFile> Files, bool Truncated, int FilesScanned);

/// <summary>The search tools' JSON contract (NativeAOT-safe, same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SearchDocumentArgs))]
[JsonSerializable(typeof(SearchWorkspaceArgs))]
[JsonSerializable(typeof(FindFilesArgs))]
[JsonSerializable(typeof(DocumentSearchResult))]
[JsonSerializable(typeof(WorkspaceSearchResult))]
[JsonSerializable(typeof(FindFilesResult))]
internal sealed partial class SearchJsonContext : JsonSerializerContext;
