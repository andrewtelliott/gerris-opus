using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace Gerris.Languages.Lsp;

/// <summary>
/// A request id: an integer or a string (LSP 3.17 <c>RequestMessage.id: integer | string</c>). The number 1 and the
/// string "1" are different ids. A response whose id is JSON null is modelled as a null <c>JsonRpcId?</c>, so id 0
/// stays distinct from "no id".
/// </summary>
internal readonly record struct JsonRpcId
{
    public JsonRpcId(long number) => Number = number;

    public JsonRpcId(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Text = text;
    }

    /// <summary>The numeric id; meaningful only when <see cref="Text"/> is null.</summary>
    public long Number { get; }

    /// <summary>The string id, or null for a numeric id.</summary>
    public string? Text { get; }

    public static implicit operator JsonRpcId(long number) => new(number);

    public static implicit operator JsonRpcId(string text) => new(text);

    public override string ToString() => Text is null ? Number.ToString(CultureInfo.InvariantCulture) : $"\"{Text}\"";

    internal void WriteTo(Utf8JsonWriter writer)
    {
        if (Text is null)
        {
            writer.WriteNumber("id"u8, Number);
        }
        else
        {
            writer.WriteString("id"u8, Text);
        }
    }
}

/// <summary>Error codes predefined by JSON-RPC 2.0 (section 5.1 "Error object").</summary>
internal static class JsonRpcErrorCodes
{
    /// <summary>Invalid JSON was received.</summary>
    public const int ParseError = -32700;

    /// <summary>The JSON sent is not a valid Request object.</summary>
    public const int InvalidRequest = -32600;

    public const int MethodNotFound = -32601;

    public const int InvalidParams = -32602;

    public const int InternalError = -32603;
}

/// <summary>The <c>error</c> member of a response. <see cref="Data"/> is Undefined when the member is omitted.</summary>
internal sealed class JsonRpcError(int code, string message, JsonElement data = default)
{
    public int Code { get; } = code;

    public string Message { get; } = message ?? throw new ArgumentNullException(nameof(message));

    public JsonElement Data { get; } = data;
}

internal enum JsonRpcDecodeFailureKind
{
    /// <summary>The content is not UTF-8 JSON text (JSON-RPC -32700).</summary>
    ParseError,

    /// <summary>
    /// Valid JSON that is not a request or notification, and not recognizable as a response: a batch, a value that
    /// is not an object, or an object with a wrong version, id, method or params (JSON-RPC -32600).
    /// </summary>
    InvalidRequest,

    /// <summary>
    /// An object without <c>method</c> that carries <c>result</c> or <c>error</c> but is not a valid response.
    /// JSON-RPC defines no reply to a response, so there is no code for it.
    /// </summary>
    InvalidResponse,
}

/// <summary>
/// Why the content of a correctly framed message was rejected. The stream stays usable: framing told where the
/// next message starts.
/// </summary>
/// <param name="Id">The message's id when it was readable, so its sender or the waiting request can be told.</param>
internal sealed record JsonRpcDecodeFailure(JsonRpcDecodeFailureKind Kind, string Message, JsonRpcId? Id = null)
{
    /// <summary>The predefined error code for answering the sender, or null when the message was a response.</summary>
    public int? ReplyCode => Kind switch
    {
        JsonRpcDecodeFailureKind.ParseError => JsonRpcErrorCodes.ParseError,
        JsonRpcDecodeFailureKind.InvalidRequest => JsonRpcErrorCodes.InvalidRequest,
        _ => null,
    };
}

/// <summary>
/// A JSON-RPC 2.0 message as used by the Language Server Protocol: <see cref="JsonRpcRequest"/>,
/// <see cref="JsonRpcNotification"/> or <see cref="JsonRpcResponse"/>.
/// <para>
/// Sources (captured 2026-12-14): JSON-RPC 2.0 Specification, updated 2013-01-04,
/// https://www.jsonrpc.org/specification (sections 4, 4.1, 4.2, 5, 5.1, 6); LSP 3.17 "Base Protocol JSON
/// structures" (Message, RequestMessage, ResponseMessage, ResponseError, NotificationMessage),
/// https://microsoft.github.io/language-server-protocol/specifications/lsp/3.17/specification/.
/// </para>
/// <para>
/// Decoding requires <c>"jsonrpc":"2.0"</c>; a string <c>method</c>; an id that is an integer or a string (LSP
/// narrows JSON-RPC here: no fractions, and null only in responses); <c>params</c> that is an object or an array;
/// and in a response an id plus exactly one of <c>result</c> and <c>error {code: integer, message: string,
/// data?}</c>. Batches (section 6) are rejected: LSP never sends an array as a message. Unknown members are ignored
/// and a repeated member keeps its last value, as System.Text.Json does.
/// </para>
/// <para>
/// Three null placeholders that the specifications do not allow are read as "member absent", because
/// vscode-jsonrpc (the reference LSP client; <c>Message.isResponse</c> and <c>handleResponse</c> in
/// jsonrpc/src/common, branch main, captured 2026-12-14) accepts them too: <c>"params":null</c>,
/// <c>"error":null</c> next to a result, and <c>"result":null</c> next to an error object.
/// </para>
/// </summary>
internal abstract class JsonRpcMessage
{
    /// <summary>
    /// The content is UTF-8 JSON that is never embedded in HTML, so only the escapes JSON itself requires are
    /// written.
    /// </summary>
    public static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Above System.Text.Json's default of 64: a <c>SelectionRange</c> nests one object per syntax level and
    /// document symbols nest two levels per symbol. The reader does not recurse, so depth costs no stack.
    /// </summary>
    private static readonly JsonReaderOptions ReaderOptions = new() { MaxDepth = 1024 };

    private const string VersionRequired = "A message must have the member 'jsonrpc' with the string value \"2.0\".";

    private enum IdState
    {
        Absent,
        Null,
        Valid,
        Invalid,
    }

    /// <summary>Writes the message as one JSON object.</summary>
    public abstract void WriteTo(Utf8JsonWriter writer);

    /// <summary>
    /// Decodes the content part of one framed message. Returns the message, or null with
    /// <paramref name="failure"/> set; never throws for any content. The message owns copies of its
    /// <c>params</c>/<c>result</c>/<c>error</c> values, so <paramref name="utf8"/> can be reused afterwards.
    /// </summary>
    public static JsonRpcMessage? Decode(ReadOnlySpan<byte> utf8, out JsonRpcDecodeFailure? failure)
    {
        // The JSON reader does not validate the bytes inside strings; without this check ill-formed text would
        // surface later, as an exception from whoever reads a string out of params or result.
        if (!Utf8.IsValid(utf8))
        {
            return Reject(out failure, JsonRpcDecodeFailureKind.ParseError, "The message content is not valid UTF-8.");
        }

        try
        {
            return Parse(utf8, out failure);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a string that is read here holds an unpaired surrogate escape.
            return Reject(out failure, JsonRpcDecodeFailureKind.ParseError, $"The message content is not valid JSON: {exception.Message}");
        }
    }

    private protected static void WriteCall(Utf8JsonWriter writer, JsonRpcId? id, string method, JsonElement parameters)
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc"u8, "2.0"u8);
        id?.WriteTo(writer);
        writer.WriteString("method"u8, method);
        if (parameters.ValueKind != JsonValueKind.Undefined)
        {
            writer.WritePropertyName("params"u8);
            parameters.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    /// <summary>JSON-RPC 4.2: "If present, parameters for the rpc call MUST be provided as a Structured value."</summary>
    private protected static JsonElement Structured(JsonElement parameters, string parameterName) =>
        parameters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array
            ? parameters
            : throw new ArgumentException("JSON-RPC params must be an object or an array, or be omitted.", parameterName);

    private static JsonRpcMessage? Parse(ReadOnlySpan<byte> utf8, out JsonRpcDecodeFailure? failure)
    {
        failure = null;
        var reader = new Utf8JsonReader(utf8, ReaderOptions);
        if (!reader.Read())
        {
            throw new JsonException("The content is empty.");
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            var batch = reader.TokenType == JsonTokenType.StartArray;

            // Read to the end first: text that is not JSON is a parse error whatever it starts with.
            reader.Skip();
            reader.Read();
            return Reject(out failure, JsonRpcDecodeFailureKind.InvalidRequest, batch
                ? "The message is a JSON-RPC batch, which the Language Server Protocol does not use."
                : "A message must be a JSON object.");
        }

        // Members arrive in any order, so they are collected first and judged once the kind of message is known.
        var version = false;
        var idState = IdState.Absent;
        JsonRpcId id = default;
        var hasMethod = false;
        string? method = null;
        JsonElement parameters = default;
        JsonElement result = default;
        JsonElement error = default;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("jsonrpc"u8))
            {
                reader.Read();
                version = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("2.0"u8);
                reader.Skip();
            }
            else if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                switch (reader.TokenType)
                {
                    case JsonTokenType.Number when reader.TryGetInt64(out var number):
                        id = new JsonRpcId(number);
                        idState = IdState.Valid;
                        break;
                    case JsonTokenType.String:
                        id = new JsonRpcId(reader.GetString()!);
                        idState = IdState.Valid;
                        break;
                    case JsonTokenType.Null:
                        idState = IdState.Null;
                        break;
                    default:
                        idState = IdState.Invalid;
                        reader.Skip();
                        break;
                }
            }
            else if (reader.ValueTextEquals("method"u8))
            {
                reader.Read();
                hasMethod = true;
                method = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                reader.Skip();
            }
            else if (reader.ValueTextEquals("params"u8))
            {
                reader.Read();
                parameters = JsonElement.ParseValue(ref reader);
            }
            else if (reader.ValueTextEquals("result"u8))
            {
                reader.Read();
                result = JsonElement.ParseValue(ref reader);
            }
            else if (reader.ValueTextEquals("error"u8))
            {
                reader.Read();
                error = JsonElement.ParseValue(ref reader);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        // Anything but whitespace after the object is an error in the JSON text.
        reader.Read();

        JsonRpcId? knownId = idState == IdState.Valid ? id : (JsonRpcId?)null;
        if (hasMethod)
        {
            const JsonRpcDecodeFailureKind kind = JsonRpcDecodeFailureKind.InvalidRequest;
            if (!version)
            {
                return Reject(out failure, kind, VersionRequired, knownId);
            }

            if (method is null)
            {
                return Reject(out failure, kind, "'method' must be a string.", knownId);
            }

            if (idState is IdState.Invalid or IdState.Null)
            {
                return Reject(out failure, kind, "The 'id' of a request must be an integer or a string.");
            }

            if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array))
            {
                return Reject(out failure, kind, "'params' must be an object or an array.", knownId);
            }

            if (parameters.ValueKind == JsonValueKind.Null)
            {
                parameters = default;
            }

            return idState == IdState.Absent ? new JsonRpcNotification(method, parameters) : new JsonRpcRequest(id, method, parameters);
        }

        if (result.ValueKind != JsonValueKind.Undefined || error.ValueKind != JsonValueKind.Undefined)
        {
            const JsonRpcDecodeFailureKind kind = JsonRpcDecodeFailureKind.InvalidResponse;
            if (!version)
            {
                return Reject(out failure, kind, VersionRequired, knownId);
            }

            if (idState is IdState.Absent or IdState.Invalid)
            {
                return Reject(out failure, kind, "A response must have an 'id' that is an integer, a string or null.");
            }

            if (error.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return result.ValueKind == JsonValueKind.Undefined
                    ? Reject(out failure, kind, "A response must have 'result' or 'error'.", knownId)
                    : JsonRpcResponse.Success(knownId, result);
            }

            if (result.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                return Reject(out failure, kind, "A response must not have both 'result' and 'error'.", knownId);
            }

            return ReadError(error) is { } responseError
                ? JsonRpcResponse.Failure(knownId, responseError)
                : Reject(out failure, kind, "The 'error' of a response must be an object with an integer 'code' and a string 'message'.", knownId);
        }

        return Reject(out failure, JsonRpcDecodeFailureKind.InvalidRequest, version ? "A message must have 'method', 'result' or 'error'." : VersionRequired, knownId);
    }

    private static JsonRpcError? ReadError(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object
            || !error.TryGetProperty("code"u8, out var code) || code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var number)
            || !error.TryGetProperty("message"u8, out var message) || message.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        error.TryGetProperty("data"u8, out var data);
        return new JsonRpcError(number, message.GetString()!, data);
    }

    private static JsonRpcMessage? Reject(out JsonRpcDecodeFailure? failure, JsonRpcDecodeFailureKind kind, string message, JsonRpcId? id = null)
    {
        failure = new JsonRpcDecodeFailure(kind, message, id);
        return null;
    }
}

/// <summary>A call that expects a response. <see cref="Params"/> is Undefined when the member is omitted.</summary>
internal sealed class JsonRpcRequest(JsonRpcId id, string method, JsonElement parameters = default) : JsonRpcMessage
{
    public JsonRpcId Id { get; } = id;

    public string Method { get; } = method ?? throw new ArgumentNullException(nameof(method));

    public JsonElement Params { get; } = Structured(parameters, nameof(parameters));

    public override void WriteTo(Utf8JsonWriter writer) => WriteCall(writer, Id, Method, Params);
}

/// <summary>A request without an id: no response is sent. <see cref="Params"/> is Undefined when omitted.</summary>
internal sealed class JsonRpcNotification(string method, JsonElement parameters = default) : JsonRpcMessage
{
    public string Method { get; } = method ?? throw new ArgumentNullException(nameof(method));

    public JsonElement Params { get; } = Structured(parameters, nameof(parameters));

    public override void WriteTo(Utf8JsonWriter writer) => WriteCall(writer, null, Method, Params);
}

/// <summary>
/// The answer to a request: a result, or an error when <see cref="Error"/> is not null. <see cref="Id"/> is null
/// when the sender could not read the id of the request it answers (JSON-RPC section 5).
/// </summary>
internal sealed class JsonRpcResponse : JsonRpcMessage
{
    private JsonRpcResponse(JsonRpcId? id, JsonElement result, JsonRpcError? error)
    {
        Id = id;
        Result = result;
        Error = error;
    }

    public JsonRpcId? Id { get; }

    /// <summary>The result of a successful request (JSON null when there is no value); Undefined for an error.</summary>
    public JsonElement Result { get; }

    public JsonRpcError? Error { get; }

    /// <summary>
    /// An Undefined <paramref name="result"/> is written as <c>null</c>: LSP requires the member on success even
    /// when the request has no result value.
    /// </summary>
    public static JsonRpcResponse Success(JsonRpcId? id, JsonElement result = default) => new(id, result, null);

    public static JsonRpcResponse Failure(JsonRpcId? id, JsonRpcError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new JsonRpcResponse(id, default, error);
    }

    public override void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc"u8, "2.0"u8);
        if (Id is { } id)
        {
            id.WriteTo(writer);
        }
        else
        {
            writer.WriteNull("id"u8);
        }

        if (Error is null)
        {
            if (Result.ValueKind == JsonValueKind.Undefined)
            {
                writer.WriteNull("result"u8);
            }
            else
            {
                writer.WritePropertyName("result"u8);
                Result.WriteTo(writer);
            }
        }
        else
        {
            writer.WriteStartObject("error"u8);
            writer.WriteNumber("code"u8, Error.Code);
            writer.WriteString("message"u8, Error.Message);
            if (Error.Data.ValueKind != JsonValueKind.Undefined)
            {
                writer.WritePropertyName("data"u8);
                Error.Data.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }
}
