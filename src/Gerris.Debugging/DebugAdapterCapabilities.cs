using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// What a debug adapter supports (DAP <c>Capabilities</c>). Immutable. The flag set is open-ended: a flag that is
/// absent or false is unsupported, and boolean flags newer than <see cref="DapCapability"/> are retained by name.
/// </summary>
public sealed class DebugAdapterCapabilities
{
    private readonly FrozenSet<string> _flags;

    private DebugAdapterCapabilities(
        FrozenSet<string> flags,
        IReadOnlyList<ExceptionBreakpointsFilter> exceptionBreakpointFilters,
        IReadOnlyList<string> completionTriggerCharacters,
        IReadOnlyList<ColumnDescriptor> additionalModuleColumns,
        IReadOnlyList<string> supportedChecksumAlgorithms,
        IReadOnlyList<BreakpointMode> breakpointModes)
    {
        _flags = flags;
        ExceptionBreakpointFilters = exceptionBreakpointFilters;
        CompletionTriggerCharacters = completionTriggerCharacters;
        AdditionalModuleColumns = additionalModuleColumns;
        SupportedChecksumAlgorithms = supportedChecksumAlgorithms;
        BreakpointModes = breakpointModes;
    }

    /// <summary>An adapter that reported nothing: every feature is unsupported.</summary>
    public static DebugAdapterCapabilities None { get; } = new(FrozenSet<string>.Empty, [], [], [], [], []);

    /// <summary>The flags reported as true.</summary>
    public IReadOnlyCollection<string> Flags => _flags;

    public IReadOnlyList<ExceptionBreakpointsFilter> ExceptionBreakpointFilters { get; }

    public IReadOnlyList<string> CompletionTriggerCharacters { get; }

    public IReadOnlyList<ColumnDescriptor> AdditionalModuleColumns { get; }

    /// <summary><c>ChecksumAlgorithm</c> values: <c>MD5</c>, <c>SHA1</c>, <c>SHA256</c>, <c>timestamp</c>.</summary>
    public IReadOnlyList<string> SupportedChecksumAlgorithms { get; }

    public IReadOnlyList<BreakpointMode> BreakpointModes { get; }

    /// <summary>True when the adapter reported the flag (a <see cref="DapCapability"/> name) as true.</summary>
    public bool Supports(string capability) => _flags.Contains(capability);

    /// <summary>Reads the body of an <c>initialize</c> response. A missing body means no capabilities.</summary>
    public static OperationResult<DebugAdapterCapabilities> Parse(JsonElement body) => None.Merge(body);

    /// <summary>
    /// Applies a <c>capabilities</c> event (<c>body.capabilities</c>): only the properties present change, all
    /// others keep their values.
    /// </summary>
    public OperationResult<DebugAdapterCapabilities> Merge(JsonElement changed)
    {
        if (changed.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return OperationResult.Success(this);
        }

        if (changed.ValueKind != JsonValueKind.Object)
        {
            return Malformed("(root)", $"Capabilities must be an object, not {changed.ValueKind}.");
        }

        var flags = new HashSet<string>(_flags, StringComparer.Ordinal);
        var filters = ExceptionBreakpointFilters;
        var triggers = CompletionTriggerCharacters;
        var columns = AdditionalModuleColumns;
        var checksums = SupportedChecksumAlgorithms;
        var modes = BreakpointModes;
        try
        {
            foreach (var property in changed.EnumerateObject())
            {
                var value = property.Value;
                switch (property.Name)
                {
                    case "exceptionBreakpointFilters":
                        filters = ReadArray(value, DapJsonContext.Default.ExceptionBreakpointsFilterArray);
                        break;
                    case "completionTriggerCharacters":
                        triggers = ReadArray(value, DapJsonContext.Default.StringArray);
                        break;
                    case "additionalModuleColumns":
                        columns = ReadArray(value, DapJsonContext.Default.ColumnDescriptorArray);
                        break;
                    case "supportedChecksumAlgorithms":
                        checksums = ReadArray(value, DapJsonContext.Default.StringArray);
                        break;
                    case "breakpointModes":
                        modes = ReadArray(value, DapJsonContext.Default.BreakpointModeArray);
                        break;
                    default:
                        if (value.ValueKind == JsonValueKind.True)
                        {
                            flags.Add(property.Name);
                        }
                        else if (value.ValueKind == JsonValueKind.False)
                        {
                            flags.Remove(property.Name);
                        }
                        else if (DapCapability.All.Contains(property.Name))
                        {
                            return Malformed(property.Name, $"Capability '{property.Name}' must be a boolean, not {value.ValueKind}.");
                        }

                        break;
                }
            }
        }
        catch (JsonException exception)
        {
            return Malformed(exception.Path ?? "(unknown)", $"Capabilities do not match the DAP specification: {exception.Message}");
        }

        return OperationResult.Success(new DebugAdapterCapabilities(
            flags.ToFrozenSet(StringComparer.Ordinal), filters, triggers, columns, checksums, modes));
    }

    /// <summary>The capabilities as a DAP <c>Capabilities</c> object: true flags in ordinal order, then non-empty lists.</summary>
    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        foreach (var flag in _flags.Order(StringComparer.Ordinal))
        {
            writer.WriteBoolean(flag, true);
        }

        WriteArray(writer, "exceptionBreakpointFilters", ExceptionBreakpointFilters, DapJsonContext.Default.ExceptionBreakpointsFilterArray);
        WriteArray(writer, "completionTriggerCharacters", CompletionTriggerCharacters, DapJsonContext.Default.StringArray);
        WriteArray(writer, "additionalModuleColumns", AdditionalModuleColumns, DapJsonContext.Default.ColumnDescriptorArray);
        WriteArray(writer, "supportedChecksumAlgorithms", SupportedChecksumAlgorithms, DapJsonContext.Default.StringArray);
        WriteArray(writer, "breakpointModes", BreakpointModes, DapJsonContext.Default.BreakpointModeArray);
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

    private static T[] ReadArray<T>(JsonElement value, JsonTypeInfo<T[]> type) =>
        value.ValueKind == JsonValueKind.Null ? [] : value.Deserialize(type) ?? [];

    private static void WriteArray<T>(Utf8JsonWriter writer, string name, IReadOnlyList<T> values, JsonTypeInfo<T[]> type)
    {
        if (values.Count > 0)
        {
            writer.WritePropertyName(name);
            JsonSerializer.Serialize(writer, (T[])values, type);
        }
    }

    private static OperationResult<DebugAdapterCapabilities> Malformed(string property, string message) =>
        OperationResult<DebugAdapterCapabilities>.Failure(ErrorCodes.ProviderFailure, message, new Dictionary<string, string>
        {
            ["reason"] = "malformed_capabilities",
            ["property"] = property,
        });
}
