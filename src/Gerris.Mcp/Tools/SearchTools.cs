using System.Globalization;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Search tool rows (G-254): literal, regex and file-name search through the services the desktop search uses
/// (<see cref="TextSearch"/>, <see cref="WorkspaceSearch"/>), so the same query returns the same matches.
/// Searches run on the thread pool and stop when the request is cancelled.
/// </summary>
internal static class SearchTools
{
    /// <summary>Largest match count one search returns; bounds the response size.</summary>
    internal const int MaxMatches = 1000;

    /// <summary>Most files one <c>search_workspace</c> page returns; bounds the response size.</summary>
    internal const int MaxFilesPerPage = 50;

    /// <summary>Most file names one <c>find_files</c> call returns; bounds the response size.</summary>
    internal const int MaxFileResults = 200;

    /// <summary>Longest line text returned for one match; a longer line is cut and marked with an ellipsis.</summary>
    internal const int MaxLineText = 300;

    /// <summary>Bytes one file's matches may take in a <c>search_workspace</c> page; a file over it keeps its first matches.</summary>
    internal const int FileMatchBytes = 16 * 1024;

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
          "maxMatches":{"type":"integer","minimum":1,"maximum":1000,"description":"Matches per page. Default 200."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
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
        new("search_document", SearchDocumentSchema, SearchDocument, SearchJsonContext.Default.DocumentSearchResult),
        new("search_workspace", SearchWorkspaceSchema, SearchWorkspace, SearchJsonContext.Default.WorkspaceSearchResult),
        new("find_files", FindFilesSchema, FindFiles, SearchJsonContext.Default.FindFilesResult),
    ];

    /// <summary>The query every search and replace tool builds from its arguments.</summary>
    internal static SearchQuery ToQuery(string pattern, bool? matchCase, bool? isRegex) =>
        new(pattern, matchCase ?? false, isRegex ?? false);

    /// <summary>An <c>invalid_argument</c> tool error: the model can read it and retry.</summary>
    internal static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));

    private static ValueTask<CallToolResult> SearchDocument(McpToolCall call, CancellationToken cancellationToken) =>
        call.WithWorkspaceAsync(
            SearchJsonContext.Default.SearchDocumentArgs,
            (args, workspace, token) => OnPool(() => SearchDocumentIn(args, workspace, token), token),
            cancellationToken);

    private static CallToolResult SearchDocumentIn(SearchDocumentArgs args, Workspace workspace, CancellationToken cancellationToken)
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
        var found = TextSearch.FindAll(snapshot.Text, ToQuery(args.Pattern, args.MatchCase, args.IsRegex), maxMatches, cancellationToken);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        var version = snapshot.Version.Value;
        var matches = found.Value.Matches.Select(m => new DocumentMatch(m.Range.Start, m.Range.End, m.Line)).ToList();
        var page = McpPaging.Items(
            matches,
            version.ToString(CultureInfo.InvariantCulture),
            args.Cursor,
            SearchJsonContext.Default.DocumentMatch);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new DocumentSearchResult(opened.Value.Id.Path.Value, version, page.Value.Items, page.Value.NextCursor, found.Value.Truncated),
            SearchJsonContext.Default.DocumentSearchResult);
    }

    private static ValueTask<CallToolResult> SearchWorkspace(McpToolCall call, CancellationToken cancellationToken) =>
        call.WithWorkspaceAsync(
            SearchJsonContext.Default.SearchWorkspaceArgs,
            (args, workspace, token) => OnPool(() => SearchWorkspaceIn(args, workspace, token), token),
            cancellationToken);

    private static CallToolResult SearchWorkspaceIn(SearchWorkspaceArgs args, Workspace workspace, CancellationToken cancellationToken)
    {
        var maxFiles = args.MaxFiles ?? DefaultFilesPerPage;
        if (maxFiles is < 1 or > MaxFilesPerPage)
        {
            return Invalid($"maxFiles must be between 1 and {MaxFilesPerPage}.");
        }

        var query = ToQuery(args.Pattern, args.MatchCase, args.IsRegex);
        var page = workspace.Search.SearchPage(query, maxFiles, args.Cursor, cancellationToken);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        // Each file keeps only the matches that fit its own budget, and says so; the page then keeps only the files
        // that fit the list budget. Cutting files means the cursor must resume after the last kept file, so the page
        // is re-run for exactly those files.
        var files = new List<FileMatches>(page.Value.Files.Count);
        foreach (var file in page.Value.Files)
        {
            var lines = file.Matches
                .Select(m => new LineMatch(m.Line, m.Column, m.Range.Start, m.Range.End, ClipLine(m.LineText)))
                .ToList();
            var fit = ResponseBudget.FitCount(lines, SearchJsonContext.Default.LineMatch, FileMatchBytes);
            files.Add(new FileMatches(file.Path.Value, lines.GetRange(0, fit), file.Truncated || fit < lines.Count));
        }

        var kept = ResponseBudget.FitCount(files, SearchJsonContext.Default.FileMatches, ResponseBudget.ListBytes);
        if (kept == 0 && files.Count > 0)
        {
            return McpResults.Failure(new OperationError(
                ErrorCodes.LimitExceeded,
                "The first file's matches do not fit in one response; narrow the pattern or search one file with search_document."));
        }

        var result = page.Value;
        if (kept < files.Count)
        {
            var resumed = workspace.Search.SearchPage(query, kept, args.Cursor, cancellationToken);
            if (!resumed.IsSuccess)
            {
                return McpResults.Failure(resumed.Error);
            }

            result = resumed.Value;
            files.RemoveRange(kept, files.Count - kept);
        }

        var skipped = result.Skipped;
        return McpResults.Success(
            new WorkspaceSearchResult(
                files,
                result.NextCursor,
                result.FilesScanned,
                new SearchSkipCounts(skipped.Binary, skipped.TooLarge, skipped.Unreadable)),
            SearchJsonContext.Default.WorkspaceSearchResult);
    }

    private static ValueTask<CallToolResult> FindFiles(McpToolCall call, CancellationToken cancellationToken) =>
        call.WithWorkspaceAsync(
            SearchJsonContext.Default.FindFilesArgs,
            (args, workspace, token) => OnPool(() => FindFilesIn(args, workspace, token), token),
            cancellationToken);

    private static CallToolResult FindFilesIn(FindFilesArgs args, Workspace workspace, CancellationToken cancellationToken)
    {
        var maxResults = args.MaxResults ?? DefaultFileResults;
        if (maxResults is < 1 or > MaxFileResults)
        {
            return Invalid($"maxResults must be between 1 and {MaxFileResults}.");
        }

        var found = workspace.Search.FindFiles(new FileNameQuery(args.Text, args.MatchCase ?? false), maxResults, cancellationToken);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        var all = found.Value.Matches
            .Select(m => new FoundFile(m.Path.Value, m.Kind.ToString().ToLowerInvariant()))
            .ToList();
        var kept = ResponseBudget.FitCount(all, SearchJsonContext.Default.FoundFile, ResponseBudget.ListBytes);
        var files = kept == all.Count ? all : all.GetRange(0, kept);
        return McpResults.Success(
            new FindFilesResult(files, found.Value.Truncated || kept < all.Count, found.Value.FilesScanned),
            SearchJsonContext.Default.FindFilesResult);
    }

    /// <summary>Runs a search body on the thread pool: a large search never blocks the request loop, and the token stops it.</summary>
    private static ValueTask<CallToolResult> OnPool(Func<CallToolResult> body, CancellationToken cancellationToken) =>
        new(Task.Run(body, cancellationToken));

    /// <summary>Cuts a line to <see cref="MaxLineText"/> characters without splitting a surrogate pair.</summary>
    private static string ClipLine(string line)
    {
        if (line.Length <= MaxLineText)
        {
            return line;
        }

        var cut = char.IsHighSurrogate(line[MaxLineText - 1]) ? MaxLineText - 1 : MaxLineText;
        return line[..cut] + "…";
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

    public string? Cursor { get; init; }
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

/// <summary>
/// Result of <c>search_document</c>: one page of matches in the document's current text (unsaved changes included).
/// Pass <see cref="NextCursor"/> back to continue; <paramref name="Version"/> is the version the cursor is bound to.
/// </summary>
internal sealed record DocumentSearchResult(string Path, long Version, IReadOnlyList<DocumentMatch> Matches, string? NextCursor, bool Truncated);

/// <summary>One match in a workspace file, with its line text (cut to <see cref="SearchTools.MaxLineText"/>).</summary>
internal sealed record LineMatch(int Line, int Column, int Start, int End, string LineText);

/// <summary>The matches of one file in a <c>search_workspace</c> page; <see cref="Truncated"/> means more matches exist.</summary>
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
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SearchDocumentArgs))]
[JsonSerializable(typeof(SearchWorkspaceArgs))]
[JsonSerializable(typeof(FindFilesArgs))]
[JsonSerializable(typeof(DocumentMatch))]
[JsonSerializable(typeof(DocumentSearchResult))]
[JsonSerializable(typeof(LineMatch))]
[JsonSerializable(typeof(FileMatches))]
[JsonSerializable(typeof(WorkspaceSearchResult))]
[JsonSerializable(typeof(FoundFile))]
[JsonSerializable(typeof(FindFilesResult))]
internal sealed partial class SearchJsonContext : JsonSerializerContext;
