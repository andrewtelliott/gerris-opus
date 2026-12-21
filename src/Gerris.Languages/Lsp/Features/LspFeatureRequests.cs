using System.IO;
using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>A server response with the document version it was requested for.</summary>
internal sealed record FeatureResponse(DocumentVersion Version, TextSnapshot Snapshot, JsonElement Result);

/// <summary>
/// The shared steps of the feature requests: the capability gate, the <c>textDocument</c> parameters, and the
/// stale check. A result is returned only while the document still has the version it was asked for.
/// </summary>
internal static class LspFeatureRequests
{
    /// <summary>
    /// Requires the client to be initialized and the server to advertise <paramref name="provider"/> (LSP 3.17
    /// ServerCapabilities). Fails with <see cref="ErrorCodes.InvalidState"/> before initialization and with
    /// <see cref="ErrorCodes.Unsupported"/> (<c>reason=capability_missing</c>) when the server lacks the provider.
    /// </summary>
    public static OperationResult<LspServerCapabilities> Gate(LspClient client, string provider)
    {
        var capabilities = client.Capabilities;
        if (capabilities is null)
        {
            return OperationResult<LspServerCapabilities>.Failure(
                ErrorCodes.InvalidState,
                "The language server is not initialized.",
                new Dictionary<string, string> { ["reason"] = "not_initialized" });
        }

        return capabilities.Supports(provider)
            ? OperationResult<LspServerCapabilities>.Success(capabilities)
            : OperationResult<LspServerCapabilities>.Failure(
                ErrorCodes.Unsupported,
                $"The language server does not advertise {provider}.",
                new Dictionary<string, string> { ["reason"] = "capability_missing", ["provider"] = provider });
    }

    /// <summary>
    /// Sends a request for the position <paramref name="offset"/> of <paramref name="document"/>, at the version and
    /// text read before sending. <paramref name="writeExtra"/> adds members to the parameters object. The response is
    /// discarded with <see cref="ErrorCodes.StaleVersion"/> when the document has moved on before it arrives.
    /// </summary>
    public static async Task<OperationResult<FeatureResponse>> SendAsync(
        LspClient client,
        LspServerCapabilities capabilities,
        string method,
        Document document,
        AbsolutePath path,
        int offset,
        Action<Utf8JsonWriter>? writeExtra,
        CancellationToken cancellationToken)
    {
        var current = document.Current;
        var position = LspPositionConversion.FromOffset(current.Snapshot, offset, capabilities.PositionEncoding);
        if (!position.IsSuccess)
        {
            return position.Error!;
        }

        return await SendDocumentAsync(
            client,
            method,
            document,
            current,
            path,
            writer =>
            {
                writer.WriteStartObject("position");
                writer.WriteNumber("line", position.Value.Line);
                writer.WriteNumber("character", position.Value.Character);
                writer.WriteEndObject();
                writeExtra?.Invoke(writer);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a request whose parameters are the <c>textDocument</c> identifier plus the members <paramref name="writeParams"/>
    /// writes (none when null). <paramref name="current"/> is the version and text the request is made for, so a caller
    /// that computed positions from it cannot be out of step with the version it sends. The response is discarded with
    /// <see cref="ErrorCodes.StaleVersion"/> when the document has moved on before it arrives.
    /// </summary>
    public static async Task<OperationResult<FeatureResponse>> SendDocumentAsync(
        LspClient client,
        string method,
        Document document,
        (DocumentVersion Version, TextSnapshot Snapshot) current,
        AbsolutePath path,
        Action<Utf8JsonWriter>? writeParams,
        CancellationToken cancellationToken)
    {
        string uri = LspFileUri.ToUri(path).AbsoluteUri;
        var parameters = Build(writer =>
        {
            writer.WriteStartObject("textDocument");
            writer.WriteString("uri", uri);
            writer.WriteEndObject();
            writeParams?.Invoke(writer);
        });

        var response = await client.RequestAsync(method, parameters, null, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        if (document.Version != current.Version)
        {
            return OperationResult<FeatureResponse>.Failure(
                ErrorCodes.StaleVersion,
                "The document changed while the request was in flight; the result was discarded.",
                new Dictionary<string, string> { ["reason"] = "stale_version" });
        }

        return OperationResult<FeatureResponse>.Success(new FeatureResponse(current.Version, current.Snapshot, response.Value));
    }

    /// <summary>Builds a parameters object. The returned element is a deep copy, independent of the writer's buffer.</summary>
    public static JsonElement Build(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, JsonRpcMessage.WriterOptions))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }
}
