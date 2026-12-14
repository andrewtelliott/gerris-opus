using System.Buffers;
using System.Text;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// One validated debug configuration: <c>{"name", "type", "request": "launch"|"attach", …adapter arguments}</c>.
/// <see cref="Arguments"/> holds every other property verbatim and becomes the arguments of the DAP
/// <c>launch</c>/<c>attach</c> request (DAP 1.71 leaves those arguments to each adapter, apart from <c>noDebug</c>
/// and the client-owned <c>__restart</c>).
/// </summary>
public sealed class DebugConfiguration : IEquatable<DebugConfiguration>
{
    private static readonly JsonDocumentOptions StrictDocument = new() { AllowDuplicateProperties = false };

    private DebugConfiguration(string name, string type, DebugRequestKind request, JsonElement arguments)
    {
        Name = name;
        Type = type;
        Request = request;
        Arguments = arguments;
    }

    public string Name { get; }

    /// <summary>The adapter type (<see cref="DebugAdapterDefinition.Type"/>); sent as <c>adapterID</c> on initialize.</summary>
    public string Type { get; }

    public DebugRequestKind Request { get; }

    /// <summary>The adapter-specific arguments, a JSON object in the order they were configured.</summary>
    public JsonElement Arguments { get; }

    /// <summary>The DAP command that starts this configuration: <c>launch</c> or <c>attach</c>.</summary>
    public string Command => Request == DebugRequestKind.Launch ? "launch" : "attach";

    /// <summary>DAP <c>LaunchRequestArguments.noDebug</c>: launch without enabling debugging.</summary>
    public bool NoDebug =>
        Request == DebugRequestKind.Launch && Arguments.TryGetProperty("noDebug", out var value) && value.ValueKind == JsonValueKind.True;

    public static OperationResult<DebugConfiguration> Parse(string json, DebugAdapterCatalog catalog)
    {
        try
        {
            using var document = JsonDocument.Parse(json, StrictDocument);
            return Parse(document.RootElement, catalog);
        }
        catch (JsonException exception)
        {
            return Invalid("invalid_json", "(root)", $"The debug configuration is not valid JSON: {exception.Message}");
        }
    }

    public static OperationResult<DebugConfiguration> Parse(JsonElement element, DebugAdapterCatalog catalog)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return Invalid("not_object", "(root)", $"A debug configuration must be a JSON object, not {element.ValueKind}.");
        }

        if (RequiredString(element, "name", out var name) is { } nameError)
        {
            return nameError;
        }

        if (RequiredString(element, "type", out var type) is { } typeError)
        {
            return typeError;
        }

        if (catalog.Find(type) is not { } adapter)
        {
            var known = string.Join(", ", catalog.Types.Order(StringComparer.Ordinal));
            return Invalid("unknown_type", "type", $"Debug adapter type '{type}' is not registered. Registered types: {(known.Length == 0 ? "none" : known)}.");
        }

        if (RequiredString(element, "request", out var requestName) is { } requestError)
        {
            return requestError;
        }

        DebugRequestKind request;
        switch (requestName)
        {
            case "launch":
                request = DebugRequestKind.Launch;
                break;
            case "attach":
                request = DebugRequestKind.Attach;
                break;
            default:
                return Invalid("invalid_field", "request", $"'request' must be \"launch\" or \"attach\", not \"{requestName}\".");
        }

        if (adapter.ArgumentsFor(request) is not { } declared)
        {
            return OperationResult<DebugConfiguration>.Failure(ErrorCodes.Unsupported, $"Debug adapter '{type}' does not support the {requestName} request.", new Dictionary<string, string>
            {
                ["reason"] = "request_not_supported",
                ["field"] = "request",
            });
        }

        if (element.TryGetProperty("__restart", out _))
        {
            return Invalid("reserved_field", "__restart", "'__restart' is set by the debugger when a session restarts and cannot be configured.");
        }

        if (request == DebugRequestKind.Launch && element.TryGetProperty("noDebug", out var noDebug)
            && noDebug.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Invalid("invalid_field", "noDebug", $"'noDebug' must be a boolean, not {noDebug.ValueKind}.");
        }

        foreach (var argument in declared)
        {
            if (!element.TryGetProperty(argument.Name, out var value))
            {
                if (argument.Required)
                {
                    return Invalid("missing_field", argument.Name, $"Debug adapter '{type}' requires '{argument.Name}' for {requestName}.");
                }
            }
            else if (!Matches(value.ValueKind, argument.Kind))
            {
                return Invalid("invalid_field", argument.Name, $"'{argument.Name}' must be a {argument.Kind.ToString().ToLowerInvariant()}, not {value.ValueKind}.");
            }
        }

        var buffer = new ArrayBufferWriter<byte>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using (var writer = new Utf8JsonWriter(buffer, DapJson.WriterOptions))
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    return Invalid("duplicate_field", property.Name, $"'{property.Name}' is specified more than once.");
                }

                if (property.Name is not ("name" or "type" or "request"))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return OperationResult.Success(new DebugConfiguration(name, type, request, JsonElement.ParseValue(ref reader)));
    }

    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("name", Name);
        writer.WriteString("type", Type);
        writer.WriteString("request", Command);
        foreach (var property in Arguments.EnumerateObject())
        {
            property.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    public string ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, DapJson.WriterOptions))
        {
            WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public bool Equals(DebugConfiguration? other) =>
        other is not null && Name == other.Name && Type == other.Type && Request == other.Request
        && JsonElement.DeepEquals(Arguments, other.Arguments);

    public override bool Equals(object? obj) => Equals(obj as DebugConfiguration);

    public override int GetHashCode() => HashCode.Combine(Name, Type, Request);

    private static OperationError? RequiredString(JsonElement element, string field, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(field, out var property))
        {
            return Invalid("missing_field", field, $"A debug configuration requires '{field}'.");
        }

        if (property.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.GetString()))
        {
            return Invalid("invalid_field", field, $"'{field}' must be a non-empty string.");
        }

        value = property.GetString()!;
        return null;
    }

    private static bool Matches(JsonValueKind actual, DebugArgumentKind expected) => expected switch
    {
        DebugArgumentKind.String => actual == JsonValueKind.String,
        DebugArgumentKind.Boolean => actual is JsonValueKind.True or JsonValueKind.False,
        DebugArgumentKind.Number => actual == JsonValueKind.Number,
        DebugArgumentKind.Array => actual == JsonValueKind.Array,
        DebugArgumentKind.Object => actual == JsonValueKind.Object,
        _ => false,
    };

    private static OperationError Invalid(string reason, string field, string message) =>
        new(ErrorCodes.InvalidArgument, message, new Dictionary<string, string>
        {
            ["reason"] = reason,
            ["field"] = field,
        });
}
