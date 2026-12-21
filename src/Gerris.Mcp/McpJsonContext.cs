using System.Text.Json.Serialization;
using Gerris.Core.Results;

namespace Gerris.Mcp;

/// <summary>An argument object whose <see cref="WorkspaceId"/> names the workspace a tool acts on (see <c>McpToolCall.WithWorkspace</c>).</summary>
internal interface IWorkspaceArguments
{
    string WorkspaceId { get; }
}

/// <summary>Arguments of <c>read_document</c>. Optional members default in the handler.</summary>
internal sealed class ReadDocumentArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public int? StartLine { get; init; }

    public int? MaxLines { get; init; }
}

/// <summary>Arguments of <c>apply_edits</c>: one batch, applied atomically against <see cref="ExpectedVersion"/>.</summary>
internal sealed class ApplyEditsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required long ExpectedVersion { get; init; }

    public required EditArgs[] Edits { get; init; }
}

/// <summary>One edit: replace <see cref="Length"/> UTF-16 code units at <see cref="Offset"/> with <see cref="Text"/>.</summary>
internal sealed class EditArgs
{
    public required int Offset { get; init; }

    public required int Length { get; init; }

    public required string Text { get; init; }
}

/// <summary>Result of <c>read_document</c>: one page of the document's current text, unsaved changes included.</summary>
internal sealed record DocumentText(
    string Path,
    long Version,
    string Text,
    int StartLine,
    int LineCount,
    int TotalLines,
    bool HasMore);

/// <summary>Result of <c>apply_edits</c>: the document's version after the batch.</summary>
internal sealed record DocumentVersionResult(string Path, long Version);

/// <summary>The one source-generated JSON contract for every MCP tool argument and result (NativeAOT-safe).</summary>
// Disallow: an argument the schema does not name is an invalid_argument, not silently ignored.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WorkspaceDescription))]
[JsonSerializable(typeof(ReadDocumentArgs))]
[JsonSerializable(typeof(ApplyEditsArgs))]
[JsonSerializable(typeof(DocumentText))]
[JsonSerializable(typeof(DocumentVersionResult))]
[JsonSerializable(typeof(Unit))]
internal sealed partial class McpJsonContext : JsonSerializerContext;
