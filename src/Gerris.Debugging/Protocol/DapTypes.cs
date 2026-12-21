using System.Text.Json.Serialization;

namespace Gerris.Debugging.Protocol;

// Mirrors of Debug Adapter Protocol 1.71 types (https://microsoft.github.io/debug-adapter-protocol/specification,
// captured 2026-12-14). Property names and optionality follow the specification; `required` members are the
// specification's required properties, so a message that omits one fails to deserialize.

/// <summary>
/// DAP <c>InitializeRequestArguments</c>. The optional <c>supports…</c> client flags are added here as the client
/// implements each feature; an omitted flag tells the adapter the feature is not supported.
/// </summary>
internal sealed record InitializeRequestArguments
{
    [JsonPropertyName("clientID")]
    public string? ClientId { get; init; }

    public string? ClientName { get; init; }

    [JsonPropertyName("adapterID")]
    public required string AdapterId { get; init; }

    public string? Locale { get; init; }

    public bool? LinesStartAt1 { get; init; }

    public bool? ColumnsStartAt1 { get; init; }

    /// <summary><c>path</c> (native format, the default) or <c>uri</c>.</summary>
    public string? PathFormat { get; init; }

    /// <summary>"Client supports the `type` attribute for variables."</summary>
    public bool? SupportsVariableType { get; init; }

    /// <summary>"Client supports the paging of variables": adapters honor <c>start</c>/<c>count</c> of <c>variables</c> only then.</summary>
    public bool? SupportsVariablePaging { get; init; }

    /// <summary>Client handles the <c>runInTerminal</c> reverse request; announced only when a handler is injected.</summary>
    public bool? SupportsRunInTerminalRequest { get; init; }
}

/// <summary>DAP <c>Source</c>: either <c>path</c> or a positive <c>sourceReference</c> identifies it.</summary>
public sealed record Source
{
    public string? Name { get; init; }

    public string? Path { get; init; }

    public int? SourceReference { get; init; }

    /// <summary><c>normal</c>, <c>emphasize</c> or <c>deemphasize</c>.</summary>
    public string? PresentationHint { get; init; }

    public string? Origin { get; init; }

    public Source[]? Sources { get; init; }

    /// <summary>Opaque adapter data: "The client should leave the data intact and persist it across sessions."</summary>
    public System.Text.Json.JsonElement? AdapterData { get; init; }

    public Checksum[]? Checksums { get; init; }
}

/// <summary>DAP <c>Checksum</c>.</summary>
public sealed record Checksum
{
    /// <summary><c>MD5</c>, <c>SHA1</c>, <c>SHA256</c> or <c>timestamp</c>.</summary>
    public required string Algorithm { get; init; }

    [JsonPropertyName("checksum")]
    public required string Value { get; init; }
}

/// <summary>DAP <c>SourceBreakpoint</c>: a breakpoint or logpoint requested for a source line.</summary>
public sealed record SourceBreakpoint
{
    public required int Line { get; init; }

    public int? Column { get; init; }

    public string? Condition { get; init; }

    public string? HitCondition { get; init; }

    public string? LogMessage { get; init; }

    public string? Mode { get; init; }
}

/// <summary>DAP <c>Breakpoint</c>: what the adapter made of a requested breakpoint.</summary>
public sealed record Breakpoint
{
    public int? Id { get; init; }

    public required bool Verified { get; init; }

    public string? Message { get; init; }

    public Source? Source { get; init; }

    public int? Line { get; init; }

    public int? Column { get; init; }

    public int? EndLine { get; init; }

    public int? EndColumn { get; init; }

    public string? InstructionReference { get; init; }

    public long? Offset { get; init; }

    /// <summary><c>pending</c> or <c>failed</c> when the breakpoint is not verified and the adapter knows why.</summary>
    public string? Reason { get; init; }
}

/// <summary>DAP <c>FunctionBreakpoint</c>.</summary>
internal sealed record FunctionBreakpoint
{
    public required string Name { get; init; }

    public string? Condition { get; init; }

    public string? HitCondition { get; init; }
}

/// <summary>DAP <c>SetBreakpointsArguments</c> (without the deprecated <c>lines</c>).</summary>
internal sealed record SetBreakpointsArguments
{
    public required Source Source { get; init; }

    public SourceBreakpoint[]? Breakpoints { get; init; }

    public bool? SourceModified { get; init; }
}

/// <summary>Body of the <c>setBreakpoints</c> and <c>setFunctionBreakpoints</c> responses.</summary>
internal sealed record BreakpointsResponseBody
{
    public required Breakpoint[] Breakpoints { get; init; }
}

/// <summary>DAP <c>SetFunctionBreakpointsArguments</c>.</summary>
internal sealed record SetFunctionBreakpointsArguments
{
    public required FunctionBreakpoint[] Breakpoints { get; init; }
}

/// <summary>DAP <c>SetExceptionBreakpointsArguments</c> (filter IDs only).</summary>
internal sealed record SetExceptionBreakpointsArguments
{
    public required string[] Filters { get; init; }
}

/// <summary>DAP <c>ExceptionBreakpointsFilter</c>.</summary>
public sealed record ExceptionBreakpointsFilter
{
    public required string Filter { get; init; }

    public required string Label { get; init; }

    public string? Description { get; init; }

    public bool? Default { get; init; }

    public bool? SupportsCondition { get; init; }

    public string? ConditionDescription { get; init; }
}

/// <summary>DAP <c>ColumnDescriptor</c>.</summary>
public sealed record ColumnDescriptor
{
    public required string AttributeName { get; init; }

    public required string Label { get; init; }

    public string? Format { get; init; }

    /// <summary><c>string</c> (default), <c>number</c>, <c>boolean</c> or <c>unixTimestampUTC</c>.</summary>
    public string? Type { get; init; }

    public int? Width { get; init; }
}

/// <summary>DAP <c>BreakpointMode</c>.</summary>
public sealed record BreakpointMode
{
    public required string Mode { get; init; }

    public required string Label { get; init; }

    public string? Description { get; init; }

    /// <summary><c>BreakpointModeApplicability</c> values: <c>source</c>, <c>exception</c>, <c>data</c>, <c>instruction</c>, or future ones.</summary>
    public required string[] AppliesTo { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ExceptionBreakpointsFilter[]))]
[JsonSerializable(typeof(ColumnDescriptor[]))]
[JsonSerializable(typeof(BreakpointMode[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
[JsonSerializable(typeof(InitializeRequestArguments))]
[JsonSerializable(typeof(SetBreakpointsArguments))]
[JsonSerializable(typeof(BreakpointsResponseBody))]
[JsonSerializable(typeof(SetFunctionBreakpointsArguments))]
[JsonSerializable(typeof(SetExceptionBreakpointsArguments))]
internal sealed partial class DapJsonContext : JsonSerializerContext;
