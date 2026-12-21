using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Languages.Lsp;

/// <summary>
/// The <c>ServerCapabilities</c> of an <c>initialize</c> response (LSP 3.17 "Server Capabilities"). A provider is
/// available only when its value is <c>true</c> or an options object; <c>false</c>, <c>null</c> and absent providers
/// are unavailable.
/// </summary>
internal sealed class LspServerCapabilities
{
    private readonly JsonElement _server;

    private LspServerCapabilities(PositionEncoding encoding, JsonElement server)
    {
        PositionEncoding = encoding;
        _server = server;
    }

    /// <summary>The encoding agreed with the server: its <c>positionEncoding</c>, or UTF-16 when it names none.</summary>
    public PositionEncoding PositionEncoding { get; }

    /// <summary>True when the provider is <c>true</c> or an options object.</summary>
    public bool Supports(string provider) => Provider(provider).ValueKind is JsonValueKind.True or JsonValueKind.Object;

    /// <summary>
    /// The raw value of a provider, for callers that need its options or its numeric form (such as
    /// <c>textDocumentSync</c>). Undefined when the server does not name it.
    /// </summary>
    public JsonElement Provider(string provider) =>
        _server.ValueKind == JsonValueKind.Object && _server.TryGetProperty(provider, out var value) ? value : default;

    /// <summary>
    /// Reads the <c>capabilities</c> member of an <c>initialize</c> result. A missing object, or a
    /// <c>positionEncoding</c> that is not one of the offered encodings, is a protocol violation and fails.
    /// </summary>
    public static OperationResult<LspServerCapabilities> Parse(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("capabilities", out var server) || server.ValueKind != JsonValueKind.Object)
        {
            return OperationResult<LspServerCapabilities>.Failure(ErrorCodes.ProviderFailure, "The language server's initialize result has no capabilities object.", new Dictionary<string, string> { ["reason"] = "invalid_response" });
        }

        var encoding = PositionEncoding.Utf16;
        if (server.TryGetProperty("positionEncoding", out var named))
        {
            var text = named.ValueKind == JsonValueKind.String ? named.GetString() : null;
            var chosen = text switch
            {
                "utf-8" => PositionEncoding.Utf8,
                "utf-16" => PositionEncoding.Utf16,
                _ => (PositionEncoding?)null,
            };
            if (chosen is not { } value)
            {
                return OperationResult<LspServerCapabilities>.Failure(ErrorCodes.ProviderFailure, $"The language server chose position encoding '{text ?? named.ValueKind.ToString()}', which the client did not offer.", new Dictionary<string, string> { ["reason"] = "unsupported_position_encoding" });
            }

            encoding = value;
        }

        return OperationResult<LspServerCapabilities>.Success(new LspServerCapabilities(encoding, server.Clone()));
    }
}
