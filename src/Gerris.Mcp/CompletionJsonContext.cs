using System.Text.Json.Serialization;
using Gerris.Languages.Lsp;

namespace Gerris.Mcp;

/// <summary>Arguments that name a caret in an open document: the base of the language feature arguments.</summary>
internal interface ICaretArguments : IWorkspaceArguments
{
    string Path { get; }

    int Position { get; }
}

/// <summary>Arguments of <c>get_completions</c>: a caret and the page of items to return.</summary>
internal sealed class CompletionArgs : ICaretArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required int Position { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_hover_information</c>: a caret and the page of hover text to return.</summary>
internal sealed class HoverArgs : ICaretArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required int Position { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_signature_help</c>: a caret.</summary>
internal sealed class SignatureArgs : ICaretArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required int Position { get; init; }
}

/// <summary>A half-open range of UTF-16 offsets in the text of a signature.</summary>
internal sealed record OffsetRange(int Start, int End);

/// <summary>The completions at a caret, valid only at <see cref="Version"/>. <see cref="Items"/> is one page of them.</summary>
internal sealed record CompletionResult(
    string Path,
    long Version,
    bool IsIncomplete,
    int ReplaceStart,
    IReadOnlyList<CompletionEntry> Items,
    string? NextCursor);

/// <summary>The hover text at a caret, valid at <see cref="Version"/>. <see cref="Text"/> is one page; null when the server has none.</summary>
internal sealed record HoverResult(string Path, long Version, bool IsMarkdown, string? Text, string? NextCursor);

/// <summary>The active signature at a caret, valid at <see cref="Version"/>; null <see cref="Label"/> when the server has none.</summary>
internal sealed record SignatureResult(string Path, long Version, string? Label, OffsetRange? ActiveParameter);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CompletionArgs))]
[JsonSerializable(typeof(HoverArgs))]
[JsonSerializable(typeof(SignatureArgs))]
[JsonSerializable(typeof(CompletionEntry))]
[JsonSerializable(typeof(CompletionResult))]
[JsonSerializable(typeof(HoverResult))]
[JsonSerializable(typeof(SignatureResult))]
internal sealed partial class CompletionJsonContext : JsonSerializerContext;
