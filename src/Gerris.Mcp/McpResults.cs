using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// The one mapping from shared service outcomes (<see cref="OperationResult{T}"/>, <see cref="OperationError"/>) to
/// MCP <c>tools/call</c> responses. Every tool adapter answers through it so agents see one shape.
/// </summary>
/// <remarks>
/// <para>
/// Spec: MCP 2025-11-25 "Tools" (Structured Content, Error Handling) and <c>CallToolResult</c> in its schema;
/// types from ModelContextProtocol.Core 2.4.1 (<c>CallToolResult</c>, <c>McpProtocolException</c>, <c>McpErrorCode</c>).
/// </para>
/// <para>
/// <b>Success</b>: <c>structuredContent</c> is the value as a JSON object and one text block carries the same JSON
/// (the spec's backwards-compatibility SHOULD). <c>structuredContent</c> must be an object before protocol
/// 2026-07-28, so a value that serializes to anything else (array, string, number, null) is wrapped as
/// <c>{"result": value}</c>, the envelope the SDK itself uses for such values.
/// </para>
/// <para>
/// <b>Tool errors</b> (<c>isError: true</c>): every <see cref="OperationError"/> a service returns, whatever its
/// code, including <c>invalid_argument</c> for arguments that are missing, of the wrong type or out of range (the
/// spec's "input validation errors": the model can read them and retry), <c>stale_version</c>,
/// <c>permission_denied</c>, <c>unsupported</c>, <c>provider_unavailable</c>, <c>provider_failure</c>, a
/// service-reported <c>cancelled</c> or <c>timeout</c>, and unexpected exceptions (<see cref="FromException"/>).
/// <c>structuredContent</c> is <c>{"code","message","details"}</c>: <c>code</c> is one of the pinned
/// <see cref="ErrorCodes"/>, <c>details</c> is always an object of string values (empty when there are none). The
/// text block repeats code, message and details for hosts that only forward text to the model.
/// </para>
/// <para>
/// <b>Protocol errors</b> (JSON-RPC error <c>-32602</c>, no tool result): only requests the server cannot route to
/// a tool handler, that is an unknown tool name (<see cref="UnknownTool"/>) or a call that does not satisfy the
/// <c>CallToolRequest</c> schema (<see cref="MalformedCall"/>). The SDK passes a thrown
/// <see cref="McpProtocolException"/> through as the JSON-RPC error; a cancelled request is likewise left to the
/// SDK (rethrow the <see cref="OperationCanceledException"/> of the request token instead of mapping it).
/// </para>
/// </remarks>
public static class McpResults
{
    /// <summary>Detail key naming the capability an <c>unsupported</c> operation needs.</summary>
    public const string CapabilityDetail = "capability";

    /// <summary>Detail key naming the provider that lacks the capability.</summary>
    public const string ProviderDetail = "provider";

    // Models read this JSON as the text block, so BMP text and HTML-sensitive characters are written as-is: the
    // default encoder's \uXXXX escapes would inflate such text up to sixfold and make it unreadable.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The bytes parsed back were just produced by the writer; its depth limit (1000) is the only one that applies.
    private static readonly JsonReaderOptions ReaderOptions = new() { MaxDepth = 1000 };

    /// <summary>Maps a service outcome; <paramref name="valueType"/> is the source-generated contract of the value.</summary>
    public static CallToolResult From<T>(OperationResult<T> result, JsonTypeInfo<T> valueType) =>
        result.IsSuccess ? Success(result.Value, valueType) : Failure(result.Error);

    /// <summary>Maps the outcome of an operation without a value: success is the empty object.</summary>
    public static CallToolResult From(OperationResult<Unit> result) =>
        result.IsSuccess ? Structured("{}"u8, "{}", isError: false) : Failure(result.Error);

    /// <summary>
    /// Serializes <paramref name="value"/> once; the structured content and the text block are both read from that
    /// one buffer. Bounding the size of a response is the caller's concern (paging).
    /// </summary>
    public static CallToolResult Success<T>(T value, JsonTypeInfo<T> valueType)
    {
        ArgumentNullException.ThrowIfNull(valueType);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            JsonSerializer.Serialize(writer, value, valueType);
        }

        // The writer emits no leading whitespace, so the first byte tells whether the value is a JSON object.
        if (buffer.WrittenSpan[0] != (byte)'{')
        {
            var wrapped = new ArrayBufferWriter<byte>(buffer.WrittenCount + 16);
            using (var writer = new Utf8JsonWriter(wrapped, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("result"u8);
                writer.WriteRawValue(buffer.WrittenSpan, skipInputValidation: true);
                writer.WriteEndObject();
            }

            buffer = wrapped;
        }

        return Structured(buffer.WrittenSpan, Encoding.UTF8.GetString(buffer.WrittenSpan), isError: false);
    }

    /// <summary>Maps a service failure to a tool error carrying its stable code, message and details.</summary>
    public static CallToolResult Failure(OperationError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var buffer = new ArrayBufferWriter<byte>();
        var text = new StringBuilder(error.Code).Append(": ").Append(error.Message);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("code"u8, error.Code);
            writer.WriteString("message"u8, error.Message);
            writer.WriteStartObject("details"u8);
            if (error.Details is { } details)
            {
                foreach (var (key, value) in details)
                {
                    writer.WriteString(key, value);
                    text.Append('\n').Append(key).Append(": ").Append(value);
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Structured(buffer.WrittenSpan, text.ToString(), isError: true);
    }

    /// <summary>
    /// Maps an exception that escaped a tool handler. Only what <see cref="OperationError.FromException"/> keeps
    /// reaches the client: the exception type name and the first line of its message, never a stack trace or an
    /// inner exception.
    /// </summary>
    public static CallToolResult FromException(Exception exception) => Failure(OperationError.FromException(exception));

    /// <summary>
    /// The capability response: an <c>unsupported</c> error whose details name the missing
    /// <paramref name="capability"/> and, when one is active, the <paramref name="provider"/> that lacks it, so an
    /// agent can pick another operation or provider instead of retrying.
    /// </summary>
    public static OperationError MissingCapability(string capability, string? provider, string message)
    {
        var details = new Dictionary<string, string> { [CapabilityDetail] = capability };
        if (provider is not null)
        {
            details[ProviderDetail] = provider;
        }

        return new OperationError(ErrorCodes.Unsupported, message, details);
    }

    /// <summary>Detail key naming why an <c>unsupported</c> operation is unavailable.</summary>
    public const string ReasonDetail = "reason";

    /// <summary>The <c>unsupported</c> response for language tools on a document opened in large-file mode.</summary>
    public static OperationError LargeFile() => new(ErrorCodes.Unsupported, "Language help is off for large files.", new Dictionary<string, string> { [ReasonDetail] = "large_file" });

    /// <summary>Protocol error for a tool name this server does not expose (same message as the SDK's own handler).</summary>
    public static McpProtocolException UnknownTool(string? name) =>
        new($"Unknown tool: '{name}'", McpErrorCode.InvalidParams);

    /// <summary>
    /// Protocol error for a call to <paramref name="tool"/> that does not satisfy the <c>CallToolRequest</c> schema.
    /// Argument values a tool rejects are <c>invalid_argument</c> tool errors, not this.
    /// </summary>
    public static McpProtocolException MalformedCall(string tool, string message) =>
        new($"Malformed call to '{tool}': {message}", McpErrorCode.InvalidParams);

    private static CallToolResult Structured(ReadOnlySpan<byte> utf8Object, string text, bool isError)
    {
        var reader = new Utf8JsonReader(utf8Object, ReaderOptions);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            StructuredContent = JsonElement.ParseValue(ref reader),
            IsError = isError ? true : null,
        };
    }
}
