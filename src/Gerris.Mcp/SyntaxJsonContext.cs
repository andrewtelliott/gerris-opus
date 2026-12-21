using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Gerris.Mcp;

/// <summary>Arguments naming an open document in a workspace: the base of every syntax tool argument object.</summary>
internal interface ISyntaxDocumentArguments : IWorkspaceArguments
{
    string Path { get; }
}

/// <summary>Arguments of <c>get_syntax_tree</c>: the root, and a page of its children.</summary>
internal sealed class SyntaxTreeArgs : ISyntaxDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public int? Offset { get; init; }

    public int? Limit { get; init; }
}

/// <summary>Arguments of <c>get_syntax_node</c> and <c>get_parent_node</c>: one node by its version-scoped id.</summary>
internal sealed class SyntaxNodeArgs : ISyntaxDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required string NodeId { get; init; }
}

/// <summary>Arguments of <c>get_child_nodes</c>: a page of one node's children.</summary>
internal sealed class ChildNodesArgs : ISyntaxDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required string NodeId { get; init; }

    public int? Offset { get; init; }

    public int? Limit { get; init; }
}

/// <summary>Arguments of <c>get_enclosing_node</c>: the smallest node covering a range (an empty range is a caret).</summary>
internal sealed class EnclosingArgs : ISyntaxDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required int Offset { get; init; }

    public int? Length { get; init; }
}

/// <summary>Arguments of <c>query_syntax_tree</c>: a Tree-sitter query and its limits; <see cref="Cursor"/> continues a page.</summary>
internal sealed class QuerySyntaxArgs : ISyntaxDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required string Query { get; init; }

    public int? MatchLimit { get; init; }

    public int? MaxCaptures { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of the paged document listings: <c>get_syntax_errors</c>, <c>get_comments</c>.</summary>
internal sealed class SyntaxListArgs : ISyntaxDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_syntax_tokens</c>: highlighting tokens of a range (the whole document when none is named).</summary>
internal sealed class SyntaxTokensArgs : ISyntaxDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public int? Start { get; init; }

    public int? Length { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_supported_languages</c>: the language list is not per document, so it takes no workspace.</summary>
internal sealed class SupportedLanguagesArgs
{
    public string? Cursor { get; init; }
}

/// <summary>A syntax node as a tool result: its id, grammar type and extent in UTF-16 code units.</summary>
internal sealed record SyntaxNodeDto(
    string Id,
    string Type,
    bool IsNamed,
    bool IsError,
    bool IsMissing,
    bool HasError,
    int Start,
    int Length,
    int ChildCount,
    string? FieldName);

/// <summary>Result of <c>get_syntax_tree</c>: the root, and a page of its children (<see cref="NextOffset"/> continues them).</summary>
internal sealed record SyntaxTreeResult(
    string Path,
    long Version,
    SyntaxNodeDto Root,
    IReadOnlyList<SyntaxNodeDto> Children,
    int Total,
    int? NextOffset);

/// <summary>Result of <c>get_syntax_node</c>: one node of the named version.</summary>
internal sealed record SyntaxNodeResult(string Path, long Version, SyntaxNodeDto Node);

/// <summary>Result of <c>get_parent_node</c>: the parent, or null for the root.</summary>
internal sealed record SyntaxParentResult(string Path, long Version, SyntaxNodeDto? Parent);

/// <summary>Result of <c>get_child_nodes</c>: a page of children.</summary>
internal sealed record SyntaxChildrenResult(
    string Path,
    long Version,
    IReadOnlyList<SyntaxNodeDto> Nodes,
    int Offset,
    int Total,
    int? NextOffset);

/// <summary>One capture of a query: its name, the node type it matched and its extent.</summary>
internal sealed record SyntaxCaptureDto(string Name, string NodeType, int Start, int Length, int PatternIndex, int MatchIndex);

/// <summary>Result of <c>query_syntax_tree</c>: a page of captures with the query's truncation flags.</summary>
internal sealed record SyntaxQueryPage(
    string Path,
    long Version,
    bool Truncated,
    bool MatchLimitExceeded,
    IReadOnlyList<SyntaxCaptureDto> Captures,
    string? NextCursor);

/// <summary>One error, missing token or comment: <see cref="Kind"/> is <c>error</c>, <c>missing</c> or <c>comment</c>.</summary>
internal sealed record SyntaxFindingDto(string Kind, string NodeType, int Start, int Length);

/// <summary>A page of findings, with the document version they came from; <see cref="Truncated"/> when the extraction hit its cap.</summary>
internal sealed record SyntaxFindingsResult(string Path, long Version, IReadOnlyList<SyntaxFindingDto> Items, bool Truncated, string? NextCursor);

/// <summary>One highlighting token: a range and its category name.</summary>
internal sealed record SyntaxTokenDto(int Start, int Length, string Category);

/// <summary>A page of highlighting tokens.</summary>
internal sealed record SyntaxTokensResult(string Path, long Version, IReadOnlyList<SyntaxTokenDto> Items, string? NextCursor);

/// <summary>Result of <c>get_supported_languages</c>: a page of languages (<see cref="NextCursor"/> continues it).</summary>
internal sealed record SupportedLanguagesResult(IReadOnlyList<SupportedLanguageDto> Languages, string? NextCursor);

/// <summary>One language: its id, display name, file extensions, grammar and whether that grammar loads here.</summary>
internal sealed record SupportedLanguageDto(
    string Id,
    string Name,
    IReadOnlyList<string> Extensions,
    string? Grammar,
    bool GrammarAvailable);

/// <summary>The one source-generated JSON contract of the syntax tool groups (NativeAOT-safe).</summary>
// Same options as McpJsonContext: an argument the schema does not name is an invalid_argument.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SyntaxTreeArgs))]
[JsonSerializable(typeof(SyntaxNodeArgs))]
[JsonSerializable(typeof(ChildNodesArgs))]
[JsonSerializable(typeof(EnclosingArgs))]
[JsonSerializable(typeof(QuerySyntaxArgs))]
[JsonSerializable(typeof(SyntaxListArgs))]
[JsonSerializable(typeof(SyntaxTokensArgs))]
[JsonSerializable(typeof(SupportedLanguagesArgs))]
[JsonSerializable(typeof(SyntaxTreeResult))]
[JsonSerializable(typeof(SyntaxNodeResult))]
[JsonSerializable(typeof(SyntaxParentResult))]
[JsonSerializable(typeof(SyntaxChildrenResult))]
[JsonSerializable(typeof(SyntaxQueryPage))]
[JsonSerializable(typeof(SyntaxFindingsResult))]
[JsonSerializable(typeof(SyntaxTokensResult))]
[JsonSerializable(typeof(SyntaxNodeDto))]
[JsonSerializable(typeof(SyntaxCaptureDto))]
[JsonSerializable(typeof(SyntaxFindingDto))]
[JsonSerializable(typeof(SyntaxTokenDto))]
[JsonSerializable(typeof(SupportedLanguageDto))]
[JsonSerializable(typeof(SupportedLanguagesResult))]
internal sealed partial class SyntaxJsonContext : JsonSerializerContext;
