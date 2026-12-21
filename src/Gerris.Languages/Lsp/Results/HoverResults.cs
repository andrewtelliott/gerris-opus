using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp.Results;

/// <summary>A normalized hover (LSP 3.17 <c>Hover</c>). <see cref="DroppedItems"/> counts malformed or over-limit entries.</summary>
internal sealed record HoverResult(LspMarkup Contents, LspRange? Range, int DroppedItems);

/// <summary>Normalizes <c>textDocument/hover</c> results (LSP 3.17 §3.6 <c>Hover</c>).</summary>
internal static class HoverResults
{
    /// <summary>
    /// Normalizes a result. Null gives null. <c>contents</c> may be one MarkedString or MarkupContent, or an array of
    /// MarkedStrings. A malformed <c>contents</c> returns a failure with <see cref="ErrorCodes.ProviderFailure"/>. A
    /// malformed <c>range</c> is ignored and counted as dropped.
    /// </summary>
    public static OperationResult<HoverResult?> Normalize(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Null)
        {
            return OperationResult<HoverResult?>.Success(null);
        }

        if (result.ValueKind != JsonValueKind.Object || !LspJson.TryGet(result, "contents", out var contents))
        {
            return LspJson.Malformed<HoverResult?>("Hover");
        }

        int dropped = 0;
        List<MarkupSegment> segments;
        if (contents.ValueKind == JsonValueKind.Array)
        {
            segments = LspJson.ReadItems<MarkupSegment>(contents, LspMarkup.TryMarkedString, LspLimits.MarkupSegments, ref dropped);
        }
        else if (LspMarkup.TryMarkedString(contents, out var single))
        {
            segments = [single];
        }
        else
        {
            return LspJson.Malformed<HoverResult?>("Hover");
        }

        LspRange? range = null;
        if (LspJson.TryOptionalValue(result, "range", LspJson.TryRange, out LspRange? parsedRange))
        {
            range = parsedRange;
        }
        else
        {
            dropped++;
        }

        return OperationResult<HoverResult?>.Success(new HoverResult(LspMarkup.Render(segments), range, dropped));
    }
}
