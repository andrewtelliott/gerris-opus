using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

public sealed partial class DebugSession
{
    /// <summary>
    /// What the adapter reported in <c>output</c> events (debuggee stdout/stderr and debugger messages), in arrival
    /// order. Bounded: read it by cursor. It stays readable after the session ends.
    /// </summary>
    public DebugOutputBuffer Output { get; } = new();

    /// <summary>
    /// Collects one <c>output</c> event. Output is informational, so an event that does not match the specification
    /// is ignored instead of ending the session.
    /// </summary>
    private void OnOutput(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        OutputEventBody? output;
        try
        {
            output = body.Deserialize(DebugOutputJsonContext.Default.OutputEventBody);
        }
        catch (JsonException)
        {
            return;
        }

        if (output is null)
        {
            return;
        }

        DebugOutputCategory category;
        switch (output.Category)
        {
            // "Send the output to telemetry instead of showing it to the user." Gerris collects no telemetry.
            case "telemetry":
                return;
            case "stdout":
                category = DebugOutputCategory.Stdout;
                break;
            case "stderr":
                category = DebugOutputCategory.Stderr;
                break;
            case "important":
                category = DebugOutputCategory.Important;
                break;

            // "If not specified or if the category is not understood by the client, `console` is assumed."
            default:
                category = DebugOutputCategory.Console;
                break;
        }

        var group = output.Group switch
        {
            "start" => DebugOutputGroup.Start,
            "startCollapsed" => DebugOutputGroup.StartCollapsed,
            "end" => DebugOutputGroup.End,
            _ => DebugOutputGroup.None,
        };

        // The retained source is charged with its size as the adapter sent it.
        var sourceBytes = output.Source is not null && body.TryGetProperty("source"u8, out var source)
            ? JsonMarshal.GetRawUtf8Value(source).Length
            : 0;
        Output.Append(category, output.Output, group, output.Source, sourceBytes, output.Line, output.Column);
    }
}

/// <summary>
/// Body of the DAP 1.71 <c>output</c> event (https://microsoft.github.io/debug-adapter-protocol/specification,
/// captured 2026-12-14). <c>variablesReference</c>, <c>locationReference</c> and <c>data</c> are not collected.
/// </summary>
internal sealed record OutputEventBody
{
    /// <summary><c>console</c> (the default), <c>important</c>, <c>stdout</c>, <c>stderr</c>, <c>telemetry</c>, or future values.</summary>
    public string? Category { get; init; }

    public required string Output { get; init; }

    /// <summary><c>start</c>, <c>startCollapsed</c> or <c>end</c>.</summary>
    public string? Group { get; init; }

    public Source? Source { get; init; }

    /// <summary>Line in <see cref="Source"/>; 1-based because the client initializes with <c>linesStartAt1</c>.</summary>
    public long? Line { get; init; }

    /// <summary>UTF-16 position in <see cref="Line"/>; 1-based because the client initializes with <c>columnsStartAt1</c>.</summary>
    public long? Column { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(OutputEventBody))]
internal sealed partial class DebugOutputJsonContext : JsonSerializerContext;
