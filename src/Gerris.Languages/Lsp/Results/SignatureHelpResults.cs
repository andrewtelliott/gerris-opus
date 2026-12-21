using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Languages.Lsp.Results;

/// <summary>
/// A signature parameter (LSP 3.17 <c>ParameterInformation</c>). For a label given as offsets, <see cref="Label"/> is
/// the sliced signature label and <see cref="LabelRange"/> is its UTF-16 range within the signature label.
/// </summary>
internal sealed record SignatureParameter(string Label, TextRange? LabelRange, LspMarkup? Documentation);

/// <summary>A signature (LSP 3.17 <c>SignatureInformation</c>) with its kept parameters.</summary>
internal sealed record SignatureInformation(string Label, LspMarkup? Documentation, IReadOnlyList<SignatureParameter> Parameters);

/// <summary>
/// A normalized signature help result. <see cref="ActiveSignature"/> indexes <see cref="Signatures"/>.
/// <see cref="ActiveParameter"/> indexes the active signature's parameters and is null when that signature has none.
/// </summary>
internal sealed record SignatureHelpResult(
    IReadOnlyList<SignatureInformation> Signatures,
    int ActiveSignature,
    int? ActiveParameter,
    int DroppedItems);

/// <summary>
/// Normalizes <c>textDocument/signatureHelp</c> results (LSP 3.17 §3.15 <c>SignatureHelp</c>). Malformed signatures and
/// parameters are dropped. Active indices are remapped to the kept entries. An active index that was dropped or is
/// out of range falls back to 0.
/// </summary>
internal static class SignatureHelpResults
{
    /// <summary>
    /// Normalizes a result. Null gives null. A malformed top-level shape returns a failure with
    /// <see cref="ErrorCodes.ProviderFailure"/>.
    /// </summary>
    public static OperationResult<SignatureHelpResult?> Normalize(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Null)
        {
            return OperationResult<SignatureHelpResult?>.Success(null);
        }

        if (result.ValueKind != JsonValueKind.Object ||
            !LspJson.TryRequired(result, "signatures", ArrayReader, out JsonElement signatures) ||
            !LspJson.TryOptionalValue(result, "activeSignature", LspJson.TryUInt, out int? activeSignature) ||
            !LspJson.TryOptionalValue(result, "activeParameter", LspJson.TryUInt, out int? activeParameter))
        {
            return LspJson.Malformed<SignatureHelpResult?>("Signature help");
        }

        int dropped = 0;
        var kept = new List<ParsedSignature>();
        int original = 0;
        foreach (var element in signatures.EnumerateArray())
        {
            int index = original++;
            if (kept.Count == LspLimits.Signatures || !TryParseSignature(element, index, out var parsed))
            {
                dropped++;
                continue;
            }

            dropped += parsed.DroppedParameters;
            kept.Add(parsed);
        }

        if (kept.Count == 0)
        {
            return OperationResult<SignatureHelpResult?>.Success(new SignatureHelpResult([], 0, null, dropped));
        }

        int requested = activeSignature ?? 0;
        int activeIndex = kept.FindIndex(k => k.OriginalIndex == requested);
        if (activeIndex < 0)
        {
            activeIndex = 0;
        }

        var chosen = kept[activeIndex];
        int? activeParameterIndex = null;
        if (chosen.Signature.Parameters.Count > 0)
        {
            // A parameter index on the signature overrides the top-level one, which applies to the active signature.
            activeParameterIndex = Remap(chosen.ParameterRemap, chosen.OwnActiveParameter ?? activeParameter);
        }

        var signatureList = kept.ConvertAll(k => k.Signature);
        return OperationResult<SignatureHelpResult?>.Success(
            new SignatureHelpResult(signatureList, activeIndex, activeParameterIndex, dropped));
    }

    private static bool ArrayReader(JsonElement element, out JsonElement array)
    {
        array = element;
        return element.ValueKind == JsonValueKind.Array;
    }

    private static int Remap(int[] remap, int? requested)
    {
        if (requested is not int raw || raw >= remap.Length || remap[raw] < 0)
        {
            return 0;
        }

        return remap[raw];
    }

    private static bool TryParseSignature(JsonElement element, int originalIndex, out ParsedSignature parsed)
    {
        parsed = default!;
        if (!LspJson.TryRequired(element, "label", LspJson.TryString, out string label) ||
            !LspJson.TryOptionalValue(element, "documentation", LspMarkup.TryDocumentation, out MarkupSegment? documentation) ||
            !LspJson.TryOptionalValue(element, "activeParameter", LspJson.TryUInt, out int? ownActive))
        {
            return false;
        }

        var parameters = new List<SignatureParameter>();
        int[] remap = [];
        int droppedParameters = 0;
        if (LspJson.TryGet(element, "parameters", out var list))
        {
            if (list.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            remap = new int[list.GetArrayLength()];
            int slot = 0;
            foreach (var item in list.EnumerateArray())
            {
                if (parameters.Count < LspLimits.Parameters && TryParameter(item, label, out var parameter))
                {
                    remap[slot] = parameters.Count;
                    parameters.Add(parameter);
                }
                else
                {
                    remap[slot] = -1;
                    droppedParameters++;
                }

                slot++;
            }
        }

        var signature = new SignatureInformation(
            label,
            documentation is { } segment ? LspMarkup.Render([segment]) : null,
            parameters);
        parsed = new ParsedSignature(originalIndex, signature, remap, ownActive, droppedParameters);
        return true;
    }

    private static bool TryParameter(JsonElement element, string signatureLabel, out SignatureParameter parameter)
    {
        parameter = default!;
        if (element.ValueKind != JsonValueKind.Object || !LspJson.TryGet(element, "label", out var label) ||
            !LspJson.TryOptionalValue(element, "documentation", LspMarkup.TryDocumentation, out MarkupSegment? documentation))
        {
            return false;
        }

        var doc = documentation is { } segment ? LspMarkup.Render([segment]) : null;
        if (LspJson.TryString(label, out var text))
        {
            parameter = new SignatureParameter(text, null, doc);
            return true;
        }

        // LSP 3.17 [start, end]: UTF-16 offsets into the signature label. Both must fall on code point boundaries.
        if (!TryOffsets(label, out int start, out int end) || end > signatureLabel.Length ||
            start > end || !IsBoundary(signatureLabel, start) || !IsBoundary(signatureLabel, end))
        {
            return false;
        }

        parameter = new SignatureParameter(signatureLabel[start..end], TextRange.FromBounds(start, end), doc);
        return true;
    }

    private static bool TryOffsets(JsonElement element, out int start, out int end)
    {
        start = 0;
        end = 0;
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 2)
        {
            return false;
        }

        var values = element.EnumerateArray();
        values.MoveNext();
        var first = values.Current;
        values.MoveNext();
        var second = values.Current;
        return LspJson.TryUInt(first, out start) && LspJson.TryUInt(second, out end);
    }

    private static bool IsBoundary(string text, int index) =>
        index == 0 || index == text.Length || !(char.IsHighSurrogate(text[index - 1]) && char.IsLowSurrogate(text[index]));

    private sealed record ParsedSignature(
        int OriginalIndex,
        SignatureInformation Signature,
        int[] ParameterRemap,
        int? OwnActiveParameter,
        int DroppedParameters);
}
