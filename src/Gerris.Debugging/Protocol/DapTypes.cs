using System.Text.Json.Serialization;

namespace Gerris.Debugging.Protocol;

// Mirrors of Debug Adapter Protocol 1.71 types (https://microsoft.github.io/debug-adapter-protocol/specification,
// captured 2026-12-14). Property names and optionality follow the specification; `required` members are the
// specification's required properties, so a message that omits one fails to deserialize.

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
internal sealed partial class DapJsonContext : JsonSerializerContext;
