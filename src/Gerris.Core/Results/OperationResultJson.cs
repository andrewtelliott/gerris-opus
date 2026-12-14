using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Gerris.Core.Results;

/// <summary>
/// Wire envelope for results: <c>{"ok":true,"value":…}</c> or <c>{"ok":false,"error":{"code","message","details"}}</c>.
/// The value is (de)serialized with a caller-supplied source-generated <see cref="JsonTypeInfo{T}"/> (AOT-safe).
/// </summary>
public static class OperationResultJson
{
    public static string Serialize<T>(OperationResult<T> result, JsonTypeInfo<T> valueType)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, result, valueType);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static void Write<T>(Utf8JsonWriter writer, OperationResult<T> result, JsonTypeInfo<T> valueType)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("ok", result.IsSuccess);
        if (result.IsSuccess)
        {
            writer.WritePropertyName("value");
            JsonSerializer.Serialize(writer, result.Value, valueType);
        }
        else
        {
            writer.WritePropertyName("error");
            JsonSerializer.Serialize(writer, result.Error, CoreJsonContext.Default.OperationError);
        }

        writer.WriteEndObject();
    }

    /// <exception cref="JsonException">The payload is not a result envelope.</exception>
    public static OperationResult<T> Deserialize<T>(string json, JsonTypeInfo<T> valueType)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new JsonException("Result envelope requires a boolean 'ok' property.");
        }

        if (ok.GetBoolean())
        {
            return root.TryGetProperty("value", out var value)
                ? OperationResult<T>.Success(value.Deserialize(valueType)!)
                : throw new JsonException("Successful result envelope requires 'value'.");
        }

        var error = root.TryGetProperty("error", out var errorElement)
            ? errorElement.Deserialize(CoreJsonContext.Default.OperationError)
            : null;
        return error is { Code.Length: > 0 }
            ? OperationResult<T>.Failure(error)
            : throw new JsonException("Failed result envelope requires 'error' with a code.");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OperationError))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;
