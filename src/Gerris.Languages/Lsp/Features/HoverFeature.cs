using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>
/// <c>textDocument/hover</c> (LSP 3.17 §3.6). Gated on <c>hoverProvider</c>. The result is discarded with
/// <see cref="ErrorCodes.StaleVersion"/> when the document changes before it arrives. A null hover means there is none.
/// </summary>
internal static class HoverFeature
{
    /// <summary>Requests the hover at <paramref name="offset"/>. Contents are normalized by <see cref="HoverResults"/>.</summary>
    public static async Task<OperationResult<HoverResult?>> RequestAsync(
        LspClient client,
        Document document,
        AbsolutePath path,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var gate = LspFeatureRequests.Gate(client, "hoverProvider");
        if (!gate.IsSuccess)
        {
            return gate.Error!;
        }

        var response = await LspFeatureRequests.SendAsync(
            client, gate.Value, "textDocument/hover", document, path, offset, null, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        var hover = HoverResults.Normalize(response.Value.Result);
        return hover.IsSuccess
            ? OperationResult<HoverResult?>.Success(hover.Value)
            : hover.Error!;
    }
}
