using System.Globalization;
using System.Text.Json.Serialization;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Replace tool rows (G-255). Previews never change text. Replacements go through the same version-checked edit path
/// the desktop replace uses (<see cref="DocumentReplace"/>, <see cref="WorkspaceReplacement"/>); a stale preview is
/// rejected with <c>stale_version</c> and changes nothing.
/// </summary>
internal static class ReplaceTools
{
    /// <summary>
    /// Most files one workspace replacement may touch. Each file's <c>changed</c> entry and each preview entry are
    /// small, so 100 files keep the response inside <see cref="McpPaging.MaxPageBytes"/> with room to spare.
    /// </summary>
    internal const int MaxWorkspaceFiles = 100;

    private const int DefaultPreviewMatches = 200;
    private const int DefaultPreviewFiles = 100;

    private const string PreviewSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Document to preview in. Omit to preview across the workspace."},
          "pattern":{"type":"string","description":"Text to find, or a regular expression when isRegex is true."},
          "replacement":{"type":"string","description":"Replacement text; with isRegex, may use capture groups."},
          "matchCase":{"type":"boolean","description":"Case-sensitive match. Default false."},
          "isRegex":{"type":"boolean","description":"Treat pattern as a regular expression. Default false."},
          "maxMatches":{"type":"integer","minimum":1,"maximum":1000,"description":"Document mode: matches to list. Default 200."},
          "cursor":{"type":"string","description":"Document mode: nextCursor of the previous page; omit for the first page."},
          "maxFiles":{"type":"integer","minimum":1,"maximum":100,"description":"Workspace mode: files to list. Default 100."}
        },"required":["workspaceId","pattern","replacement"],"additionalProperties":false}
        """;

    private const string ReplaceInDocumentSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Document to change, relative to the workspace root."},
          "expectedVersion":{"type":"integer","minimum":1,"description":"Version the preview was made against; a mismatch is rejected."},
          "pattern":{"type":"string","description":"Text to find, or a regular expression when isRegex is true."},
          "replacement":{"type":"string","description":"Replacement text; with isRegex, may use capture groups."},
          "matchCase":{"type":"boolean","description":"Case-sensitive match. Default false."},
          "isRegex":{"type":"boolean","description":"Treat pattern as a regular expression. Default false."}
        },"required":["workspaceId","path","expectedVersion","pattern","replacement"],"additionalProperties":false}
        """;

    private const string ReplaceInWorkspaceSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "pattern":{"type":"string","description":"Text to find, or a regular expression when isRegex is true."},
          "replacement":{"type":"string","description":"Replacement text; with isRegex, may use capture groups."},
          "matchCase":{"type":"boolean","description":"Case-sensitive match. Default false."},
          "isRegex":{"type":"boolean","description":"Treat pattern as a regular expression. Default false."},
          "maxFiles":{"type":"integer","minimum":1,"maximum":100,"description":"Most files the replacement may touch. Default 100."},
          "expected":{"type":"array","minItems":1,"maxItems":100,"description":"The files and versions from preview_replacement (workspace mode). Must match exactly.","items":{
            "type":"object","properties":{
              "path":{"type":"string"},
              "version":{"type":"integer","minimum":1}
            },"required":["path","version"],"additionalProperties":false}}
        },"required":["workspaceId","pattern","replacement","expected"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("preview_replacement", PreviewSchema, McpToolAdapters.Sync(PreviewReplacement), ReplaceJsonContext.Default.ReplacementPreviewResult),
        new("replace_in_document", ReplaceInDocumentSchema, McpToolAdapters.Sync(ReplaceInDocument), ReplaceJsonContext.Default.ChangedDocument),
        new("replace_in_workspace", ReplaceInWorkspaceSchema, McpToolAdapters.Sync(ReplaceInWorkspace), ReplaceJsonContext.Default.WorkspaceReplaceOutcome),
    ];

    private static CallToolResult PreviewReplacement(McpToolCall call) =>
        call.WithWorkspace(ReplaceJsonContext.Default.PreviewArgs, PreviewIn);

    private static CallToolResult PreviewIn(PreviewArgs args, Workspace workspace)
    {
        var query = SearchTools.ToQuery(args.Pattern, args.MatchCase, args.IsRegex);
        return args.Path is null
            ? PreviewWorkspace(args, workspace, query)
            : PreviewDocument(args, workspace, query);
    }

    private static CallToolResult PreviewDocument(PreviewArgs args, Workspace workspace, SearchQuery query)
    {
        var maxMatches = args.MaxMatches ?? DefaultPreviewMatches;
        if (maxMatches is < 1 or > SearchTools.MaxMatches)
        {
            return SearchTools.Invalid($"maxMatches must be between 1 and {SearchTools.MaxMatches}.");
        }

        var opened = workspace.Documents.Open(args.Path!);
        if (!opened.IsSuccess)
        {
            return McpResults.Failure(opened.Error);
        }

        var preview = DocumentReplace.Preview(opened.Value.Document, query, args.Replacement, maxMatches);
        if (!preview.IsSuccess)
        {
            return McpResults.Failure(preview.Error);
        }

        var version = preview.Value.Version.Value;
        var page = McpPaging.Items(
            preview.Value.Preview.Items.Select(ToItem).ToList(),
            version.ToString(CultureInfo.InvariantCulture),
            args.Cursor,
            ReplaceJsonContext.Default.ReplacementItemResult);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new ReplacementPreviewResult(
                opened.Value.Id.Path.Value,
                version,
                page.Value.Items,
                null,
                preview.Value.Preview.Items.Count,
                preview.Value.Preview.Truncated,
                page.Value.NextCursor),
            ReplaceJsonContext.Default.ReplacementPreviewResult);
    }

    private static CallToolResult PreviewWorkspace(PreviewArgs args, Workspace workspace, SearchQuery query)
    {
        var maxFiles = args.MaxFiles ?? DefaultPreviewFiles;
        if (maxFiles is < 1 or > MaxWorkspaceFiles)
        {
            return SearchTools.Invalid($"maxFiles must be between 1 and {MaxWorkspaceFiles}.");
        }

        // Staging computes every proposal; disposing without committing rolls back, so the preview changes no text.
        var staged = WorkspaceReplacement.Stage(workspace, query, args.Replacement, maxFiles);
        if (!staged.IsSuccess)
        {
            return McpResults.Failure(staged.Error);
        }

        using var replacement = staged.Value;
        var all = replacement.Files
            .Select(f => new FileReplacementPreview(f.Id.Path.Value, f.BaseVersion.Value, f.Items.Count))
            .ToList();
        var kept = ResponseBudget.FitCount(all, ReplaceJsonContext.Default.FileReplacementPreview, ResponseBudget.ListBytes);
        var files = kept == all.Count ? all : all.GetRange(0, kept);
        return McpResults.Success(
            new ReplacementPreviewResult(null, null, null, files, replacement.TotalReplacements, kept < all.Count, null),
            ReplaceJsonContext.Default.ReplacementPreviewResult);
    }

    private static CallToolResult ReplaceInDocument(McpToolCall call) =>
        call.WithWorkspace(ReplaceJsonContext.Default.ReplaceInDocumentArgs, ReplaceInDocumentIn);

    private static CallToolResult ReplaceInDocumentIn(ReplaceInDocumentArgs args, Workspace workspace)
    {
        var opened = workspace.Documents.Open(args.Path);
        if (!opened.IsSuccess)
        {
            return McpResults.Failure(opened.Error);
        }

        var document = opened.Value.Document;
        var query = SearchTools.ToQuery(args.Pattern, args.MatchCase, args.IsRegex);
        var preview = DocumentReplace.Preview(document, query, args.Replacement, SearchTools.MaxMatches);
        if (!preview.IsSuccess)
        {
            return McpResults.Failure(preview.Error);
        }

        if (preview.Value.Version.Value != args.ExpectedVersion)
        {
            return StaleVersion(args.ExpectedVersion, preview.Value.Version.Value);
        }

        if (preview.Value.Preview.Truncated)
        {
            return McpResults.Failure(new OperationError(
                ErrorCodes.LimitExceeded,
                $"The replacement matches more than {SearchTools.MaxMatches} times; narrow the pattern."));
        }

        var applied = DocumentReplace.Apply(document, preview.Value);
        if (!applied.IsSuccess)
        {
            return McpResults.Failure(applied.Error);
        }

        return McpResults.Success(
            new ChangedDocument(opened.Value.Id.Path.Value, applied.Value.NewVersion.Value),
            ReplaceJsonContext.Default.ChangedDocument);
    }

    private static CallToolResult ReplaceInWorkspace(McpToolCall call) =>
        call.WithWorkspace(ReplaceJsonContext.Default.ReplaceInWorkspaceArgs, ReplaceInWorkspaceIn);

    private static CallToolResult ReplaceInWorkspaceIn(ReplaceInWorkspaceArgs args, Workspace workspace)
    {
        var maxFiles = args.MaxFiles ?? DefaultPreviewFiles;
        if (maxFiles is < 1 or > MaxWorkspaceFiles)
        {
            return SearchTools.Invalid($"maxFiles must be between 1 and {MaxWorkspaceFiles}.");
        }

        if (args.Expected is null)
        {
            return SearchTools.Invalid("expected is required.");
        }

        // The caller's spellings are resolved to the workspace's canonical paths, so "./a.txt" matches "a.txt".
        var expected = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var file in args.Expected)
        {
            if (file?.Path is null)
            {
                return SearchTools.Invalid("each expected entry needs a path and a version.");
            }

            var resolved = workspace.Root.Resolve(file.Path);
            if (!resolved.IsSuccess)
            {
                return McpResults.Failure(resolved.Error);
            }

            if (!expected.TryAdd(resolved.Value.Relative.Value, file.Version))
            {
                return SearchTools.Invalid($"expected lists '{file.Path}' more than once.");
            }
        }

        var query = SearchTools.ToQuery(args.Pattern, args.MatchCase, args.IsRegex);
        var staged = WorkspaceReplacement.Stage(workspace, query, args.Replacement, maxFiles);
        if (!staged.IsSuccess)
        {
            return McpResults.Failure(staged.Error);
        }

        using var replacement = staged.Value;
        var mismatch = FirstMismatch(replacement.Files, expected);
        if (mismatch is not null)
        {
            return mismatch;
        }

        var committed = replacement.Commit(WorkspaceSavePolicy.LeaveUnsaved);
        if (!committed.IsSuccess)
        {
            return McpResults.Failure(committed.Error);
        }

        var changed = committed.Value.Changes
            .Select((change, i) => new ChangedDocument(replacement.Files[i].Id.Path.Value, change.NewVersion.Value))
            .ToList();
        return McpResults.Success(
            new WorkspaceReplaceOutcome(changed, replacement.TotalReplacements),
            ReplaceJsonContext.Default.WorkspaceReplaceOutcome);
    }

    /// <summary>
    /// Compares the staged files with the caller's expected set. The expected set must name exactly the staged files
    /// at their staged versions; anything else means the workspace changed since the preview.
    /// </summary>
    private static CallToolResult? FirstMismatch(IReadOnlyList<FileReplacement> files, Dictionary<string, long> expected)
    {
        if (files.Count != expected.Count)
        {
            return McpResults.Failure(new OperationError(
                ErrorCodes.StaleVersion,
                "The files this replacement touches differ from the preview; preview again.",
                new Dictionary<string, string>
                {
                    ["expectedFiles"] = expected.Count.ToString(CultureInfo.InvariantCulture),
                    ["actualFiles"] = files.Count.ToString(CultureInfo.InvariantCulture),
                }));
        }

        foreach (var file in files)
        {
            var path = file.Id.Path.Value;
            if (!expected.TryGetValue(path, out var version) || version != file.BaseVersion.Value)
            {
                return McpResults.Failure(new OperationError(
                    ErrorCodes.StaleVersion,
                    $"'{path}' changed since the preview; preview again.",
                    new Dictionary<string, string> { ["path"] = path }));
            }
        }

        return null;
    }

    private static CallToolResult StaleVersion(long expected, long actual) =>
        McpResults.Failure(new OperationError(
            ErrorCodes.StaleVersion,
            "The document changed since the preview; preview again.",
            new Dictionary<string, string>
            {
                ["expected"] = expected.ToString(CultureInfo.InvariantCulture),
                ["actual"] = actual.ToString(CultureInfo.InvariantCulture),
            }));

    private static ReplacementItemResult ToItem(ReplacementItem item) =>
        new(item.Range.Start, item.Range.End, item.Line, item.OriginalText, item.NewText);
}

internal sealed class PreviewArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? Path { get; init; }

    public required string Pattern { get; init; }

    public required string Replacement { get; init; }

    public bool? MatchCase { get; init; }

    public bool? IsRegex { get; init; }

    public int? MaxMatches { get; init; }

    public string? Cursor { get; init; }

    public int? MaxFiles { get; init; }
}

internal sealed class ReplaceInDocumentArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required long ExpectedVersion { get; init; }

    public required string Pattern { get; init; }

    public required string Replacement { get; init; }

    public bool? MatchCase { get; init; }

    public bool? IsRegex { get; init; }
}

internal sealed class ReplaceInWorkspaceArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Pattern { get; init; }

    public required string Replacement { get; init; }

    public bool? MatchCase { get; init; }

    public bool? IsRegex { get; init; }

    public int? MaxFiles { get; init; }

    public required IReadOnlyList<ExpectedFile> Expected { get; init; }
}

/// <summary>A file and version a workspace preview reported; the replace must match them exactly.</summary>
internal sealed record ExpectedFile(string Path, long Version);

/// <summary>One replacement in a document preview; offsets are UTF-16.</summary>
internal sealed record ReplacementItemResult(int Start, int End, int Line, string Original, string Replacement);

/// <summary>One file in a workspace preview.</summary>
internal sealed record FileReplacementPreview(string Path, long Version, int Replacements);

/// <summary>
/// Result of <c>preview_replacement</c>. Document mode fills <see cref="Path"/>, <see cref="Version"/>,
/// <see cref="Items"/>, <see cref="Truncated"/> and <see cref="NextCursor"/>; workspace mode fills <see cref="Files"/>
/// and <see cref="Truncated"/> (true when some files did not fit; narrow the pattern or lower maxFiles).
/// The other fields are null.
/// </summary>
internal sealed record ReplacementPreviewResult(
    string? Path,
    long? Version,
    IReadOnlyList<ReplacementItemResult>? Items,
    IReadOnlyList<FileReplacementPreview>? Files,
    int TotalReplacements,
    bool? Truncated,
    string? NextCursor);

/// <summary>A document after a change, with its new version.</summary>
internal sealed record ChangedDocument(string Path, long Version);

/// <summary>Result of <c>replace_in_workspace</c>: the changed files, in the order previewed.</summary>
internal sealed record WorkspaceReplaceOutcome(IReadOnlyList<ChangedDocument> Changed, int TotalReplacements);

/// <summary>The replace tools' JSON contract (NativeAOT-safe, same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(PreviewArgs))]
[JsonSerializable(typeof(ReplaceInDocumentArgs))]
[JsonSerializable(typeof(ReplaceInWorkspaceArgs))]
[JsonSerializable(typeof(ReplacementItemResult))]
[JsonSerializable(typeof(FileReplacementPreview))]
[JsonSerializable(typeof(ReplacementPreviewResult))]
[JsonSerializable(typeof(ChangedDocument))]
[JsonSerializable(typeof(WorkspaceReplaceOutcome))]
internal sealed partial class ReplaceJsonContext : JsonSerializerContext;
