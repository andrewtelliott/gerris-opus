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
/// <para>
/// Attaching to a selected local process uses the attach argument <see cref="ProcessIdArgument"/>: validated as a
/// positive integer here, then sent like every other argument.
/// </para>
/// </summary>
public sealed class DebugConfiguration : IEquatable<DebugConfiguration>
{
    private static readonly JsonDocumentOptions StrictDocument = new() { AllowDuplicateProperties = false };

    /// <summary>
    /// The attach argument that names the operating-system process to attach to. DAP 1.71 does not define it
    /// (<c>AttachRequest</c>: "Since attaching is debugger/runtime specific, the arguments for this request are not
    /// part of this specification"); <c>processId</c> is the name Gerris configurations use for it.
    /// </summary>
    public const string ProcessIdArgument = "processId";

    /// <summary>The reserved argument the debugger sets when it starts a session again (see <see cref="ForRestart"/>).</summary>
    public const string RestartArgument = "__restart";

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

    /// <summary>The local process an attach configuration selects (<c>processId</c>), or null when it selects none.</summary>
    public int? ProcessId =>
        Request == DebugRequestKind.Attach && Arguments.TryGetProperty(ProcessIdArgument, out var value) ? value.GetInt32() : null;

    /// <summary>
    /// The attach configuration for one selected local process: <c>processId</c>, then
    /// <paramref name="arguments"/> (a JSON object of adapter-specific arguments, or <c>default</c> for none)
    /// verbatim and in order. Validated exactly like a parsed configuration.
    /// </summary>
    public static OperationResult<DebugConfiguration> AttachToProcess(
        string name,
        string type,
        int processId,
        DebugAdapterCatalog catalog,
        JsonElement arguments = default)
    {
        if (arguments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
        {
            return Invalid("not_object", "arguments", $"The attach arguments must be a JSON object, not {arguments.ValueKind}.");
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, DapJson.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("type", type);
            writer.WriteString("request", "attach");
            writer.WriteNumber(ProcessIdArgument, processId);
            if (arguments.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in arguments.EnumerateObject())
                {
                    if (property.Name is "name" or "type" or "request" or ProcessIdArgument)
                    {
                        return Invalid("reserved_field", property.Name, $"'{property.Name}' is set by the attach itself and cannot be passed as an adapter argument.");
                    }

                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return Parse(JsonElement.ParseValue(ref reader), catalog);
    }

    /// <summary>
    /// Reads a configuration whose type has no registered adapter. Its arguments cannot be checked without that
    /// adapter's declarations, so only name, type and request are validated and the element is kept as written.
    /// Starting such a configuration fails with <see cref="ErrorCodes.ProviderUnavailable"/>.
    /// </summary>
    public static OperationResult<DebugConfiguration> ParseUnregistered(JsonElement element)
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

        if (RequiredString(element, "request", out var requestName) is { } requestError)
        {
            return requestError;
        }

        if (requestName is not ("launch" or "attach"))
        {
            return Invalid("invalid_field", "request", $"'request' must be \"launch\" or \"attach\", not \"{requestName}\".");
        }

        var request = requestName == "launch" ? DebugRequestKind.Launch : DebugRequestKind.Attach;
        return OperationResult.Success(new DebugConfiguration(name, type, request, element.Clone()));
    }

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

        if (element.TryGetProperty(RestartArgument, out _))
        {
            return Invalid("reserved_field", RestartArgument, $"'{RestartArgument}' is set by the debugger when a session restarts and cannot be configured.");
        }

        if (request == DebugRequestKind.Launch && element.TryGetProperty("noDebug", out var noDebug)
            && noDebug.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Invalid("invalid_field", "noDebug", $"'noDebug' must be a boolean, not {noDebug.ValueKind}.");
        }

        if (request == DebugRequestKind.Attach && element.TryGetProperty(ProcessIdArgument, out var processId)
            && !(processId.ValueKind == JsonValueKind.Number && processId.TryGetInt32(out var id) && id > 0))
        {
            return Invalid("invalid_field", ProcessIdArgument, $"'{ProcessIdArgument}' must be a positive integer: the id of the process to attach to.");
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

    /// <summary>
    /// The same configuration with <c>__restart: true</c> added to its arguments, which is what a restarted session
    /// launches or attaches with. A marker from an earlier restart is replaced, not repeated.
    /// </summary>
    internal DebugConfiguration ForRestart()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in Arguments.EnumerateObject())
            {
                if (!property.NameEquals(RestartArgument))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteBoolean(RestartArgument, true);
            writer.WriteEndObject();
        }

        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return new DebugConfiguration(Name, Type, Request, JsonElement.ParseValue(ref reader));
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
