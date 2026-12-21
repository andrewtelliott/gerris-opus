using System.Text.Json.Serialization;
using Gerris.Languages.Lsp;

namespace Gerris.Mcp;

/// <summary>Arguments that name a document of a workspace.</summary>
internal interface IDocumentArguments : IWorkspaceArguments
{
    string Path { get; }
}

/// <summary>Arguments of <c>get_document_symbols</c>: a document and the page of symbols to return.</summary>
internal sealed class SymbolArgs : IDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>search_workspace_symbols</c>: a document that selects the server, a query and the page to return.</summary>
internal sealed class WorkspaceSymbolArgs : IDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required string Query { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_diagnostics</c>: a document and the page of diagnostics to return.</summary>
internal sealed class DiagnosticArgs : IDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_language_server_status</c>: the document whose language server is reported.</summary>
internal sealed class LanguageStatusArgs : IDocumentArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }
}

/// <summary>One document symbol as MCP reports it. <see cref="Start"/> and <see cref="End"/> are null when the server gave no range.</summary>
internal sealed record SymbolRow(string Name, int Kind, string? ContainerName, string? Path, bool IsExternal, int Depth, TextPosition? Start, TextPosition? End, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Length);

/// <summary>One diagnostic the server published for a document, as MCP reports it.</summary>
internal sealed record DiagnosticRow(DiagnosticSeverity Severity, string Message, string? Code, string? Source, TextPosition Start, TextPosition End, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Length);

/// <summary>The symbols of one page, at the document version the request used.</summary>
internal sealed record SymbolResult(string Path, long Version, int DroppedItems, IReadOnlyList<SymbolRow> Items, string? NextCursor);

/// <summary>The diagnostics the server published for a document, at the document version the request used.</summary>
internal sealed record DiagnosticResult(string Path, long Version, IReadOnlyList<DiagnosticRow> Items, string? NextCursor);

/// <summary>
/// The language server of a document: its language, whether one is configured, whether the workspace is trusted, whether
/// it is running, and the last failure (<see cref="FailureCode"/> and <see cref="FailureMessage"/>, null when none).
/// </summary>
internal sealed record LanguageStatusResult(string Path, string LanguageId, bool HasServer, bool Trusted, bool IsRunning, string? FailureCode, string? FailureMessage);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SymbolArgs))]
[JsonSerializable(typeof(WorkspaceSymbolArgs))]
[JsonSerializable(typeof(DiagnosticArgs))]
[JsonSerializable(typeof(LanguageStatusArgs))]
[JsonSerializable(typeof(SymbolResult))]
[JsonSerializable(typeof(SymbolRow))]
[JsonSerializable(typeof(DiagnosticResult))]
[JsonSerializable(typeof(DiagnosticRow))]
[JsonSerializable(typeof(LanguageStatusResult))]
internal sealed partial class LanguageJsonContext : JsonSerializerContext;
