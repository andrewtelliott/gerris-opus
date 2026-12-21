using System.Text;
using System.Text.Json.Serialization;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Argument and result contracts of the document lifecycle, read, edit, persistence and diff tools.</summary>
internal sealed class DocumentPathArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }
}

internal sealed class CloseDocumentArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    /// <summary>What to do with unsaved changes: <c>reject</c> (default), <c>discard</c> or <c>save</c>.</summary>
    public string? UnsavedPolicy { get; init; }
}

internal sealed class PageArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Cursor from a previous page of the same listing; null for the first page.</summary>
    public string? Cursor { get; init; }
}

internal sealed class ReadRangeArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required int Offset { get; init; }

    public required int Length { get; init; }

    public string? Cursor { get; init; }
}

internal sealed class ReplaceDocumentArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required long ExpectedVersion { get; init; }

    public required string Text { get; init; }
}

internal sealed class SaveDocumentArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    /// <summary>Overwrite the file even when it changed on disk since it was loaded.</summary>
    public bool? Force { get; init; }
}

internal sealed class WorkspaceOnlyArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
}

internal sealed class ReloadDocumentArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    /// <summary>Replace unsaved changes with the file's content. Without it, a dirty document is refused.</summary>
    public bool? DiscardChanges { get; init; }
}

internal sealed class DiffArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>State of one open document.</summary>
internal sealed record DocumentState(string Path, long Version, bool Dirty, string Mode, string Encoding, string LineEnding);

/// <summary>State of one open document, with the id of the language its path is recognised as.</summary>
internal sealed record DocumentInfo(string Path, long Version, bool Dirty, string Mode, string Encoding, string LineEnding, string Language);

internal sealed record DocumentListResult(IReadOnlyList<DocumentState> Documents, string? NextCursor);

internal sealed record DocumentPathResult(string Path);

internal sealed record DocumentRangeResult(string Path, long Version, string Text, string? NextCursor);

internal sealed record SaveFailure(string Path, string Code, string Message);

/// <summary>Result of saving every dirty document; <see cref="Failures"/> holds at most <see cref="DocumentToolSupport.MaxSaveFailures"/> entries.</summary>
internal sealed record SaveAllResult(int Saved, int FailedCount, IReadOnlyList<SaveFailure> Failures);

/// <summary>One changed line; <see cref="Kind"/> is <c>added</c> or <c>removed</c>, <see cref="Text"/> is cut at <see cref="DocumentToolSupport.MaxDiffLineChars"/>.</summary>
internal sealed record DiffEntry(string Kind, int Line, string Text, bool Truncated);

internal sealed record DocumentDiffResult(string Path, long Version, int ChangedLines, bool FinalNewlineChanged, IReadOnlyList<DiffEntry> Changes, string? NextCursor);

/// <summary>The source-generated JSON contracts of the document tool groups (same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DocumentPathArgs))]
[JsonSerializable(typeof(CloseDocumentArgs))]
[JsonSerializable(typeof(PageArgs))]
[JsonSerializable(typeof(ReadRangeArgs))]
[JsonSerializable(typeof(ReplaceDocumentArgs))]
[JsonSerializable(typeof(SaveDocumentArgs))]
[JsonSerializable(typeof(WorkspaceOnlyArgs))]
[JsonSerializable(typeof(ReloadDocumentArgs))]
[JsonSerializable(typeof(DiffArgs))]
[JsonSerializable(typeof(DocumentState))]
[JsonSerializable(typeof(DocumentInfo))]
[JsonSerializable(typeof(DocumentListResult))]
[JsonSerializable(typeof(DocumentPathResult))]
[JsonSerializable(typeof(DocumentRangeResult))]
[JsonSerializable(typeof(DocumentVersionResult))]
[JsonSerializable(typeof(SaveAllResult))]
[JsonSerializable(typeof(DiffEntry))]
[JsonSerializable(typeof(DocumentDiffResult))]
internal sealed partial class DocumentToolsJsonContext : JsonSerializerContext;

/// <summary>Shared helpers of the document tool groups: lookups, state descriptions, bounds and listing versions.</summary>
internal static class DocumentToolSupport
{
    /// <summary>Largest text <c>replace_document</c> accepts, in UTF-16 code units: bounds the request size.</summary>
    internal const int MaxTextChars = 8 * 1024 * 1024;

    /// <summary>Most failures <c>save_all_documents</c> lists; the rest are counted.</summary>
    internal const int MaxSaveFailures = 100;

    /// <summary>Longest changed line a diff entry returns; longer lines are cut and flagged.</summary>
    internal const int MaxDiffLineChars = 4096;

    /// <summary>The open document at <paramref name="path"/>, or <c>not_found</c>.</summary>
    internal static OperationResult<OpenDocument> FindOpen(Workspace workspace, string path)
    {
        var open = workspace.Documents.Find(path);
        return open is null
            ? OperationResult<OpenDocument>.Failure(ErrorCodes.NotFound, "The document is not open. Open it with open_document first.")
            : OperationResult<OpenDocument>.Success(open);
    }

    internal static DocumentState Describe(OpenDocument open) =>
        new(
            open.Id.Path.Value,
            open.Document.Version.Value,
            open.Document.IsDirty,
            open.Mode.ToString(),
            open.Document.Format.Encoding.ToString(),
            open.Document.Format.Newline.ToString());

    /// <summary>
    /// Identifies the state of a listing, so a cursor issued for an earlier state is reported stale. It folds each
    /// document's path, version and dirty flag into the string <c>McpPaging</c> fingerprints.
    /// </summary>
    internal static string ListingVersion(IEnumerable<OpenDocument> documents)
    {
        var builder = new StringBuilder();
        foreach (var open in documents)
        {
            builder.Append(open.Id.Path.Value).Append('\n').Append(open.Document.Version.Value).Append(open.Document.IsDirty ? "*\n" : "\n");
        }

        return builder.ToString();
    }

    internal static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));
}
