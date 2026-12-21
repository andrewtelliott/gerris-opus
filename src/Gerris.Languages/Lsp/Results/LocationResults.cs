using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp.Results;

/// <summary>
/// A document URI (LSP 3.17 <c>DocumentUri</c>), kept as parsed. <see cref="FilePath"/> is set only when the URI is a
/// <c>file:</c> URI that <see cref="LspFileUri.TryToPath"/> maps to a valid absolute path. Any other URI is an external
/// document with no local path.
/// </summary>
internal sealed record LspDocumentUri(Uri Uri, AbsolutePath? FilePath)
{
    /// <summary>True when the document has no local file path.</summary>
    public bool IsExternal => FilePath is null;
}

/// <summary>
/// A location from a Location or LocationLink result (LSP 3.17 §3.6). For a Location, <see cref="Range"/> is its range
/// and the selection and origin ranges are null. For a LocationLink, <see cref="Range"/> is <c>targetRange</c>,
/// <see cref="SelectionRange"/> is <c>targetSelectionRange</c> and <see cref="OriginSelectionRange"/> is
/// <c>originSelectionRange</c>.
/// </summary>
internal sealed record LspLocation(LspDocumentUri Target, LspRange Range, LspRange? SelectionRange, LspRange? OriginSelectionRange);

/// <summary>A normalized location result. <see cref="DroppedItems"/> counts malformed or over-limit items.</summary>
internal sealed record LocationResult(IReadOnlyList<LspLocation> Locations, int DroppedItems);

/// <summary>
/// Normalizes <c>textDocument/definition</c>, <c>declaration</c>, <c>typeDefinition</c>, <c>implementation</c> and
/// <c>references</c> results (LSP 3.17 §3.6). Accepts null, a single Location or LocationLink, or an array of them.
/// </summary>
internal static class LocationResults
{
    /// <summary>
    /// Normalizes a result. Null gives an empty list. A malformed top-level shape returns a failure with
    /// <see cref="ErrorCodes.ProviderFailure"/>. A malformed array item is dropped and counted.
    /// </summary>
    public static OperationResult<LocationResult> Normalize(JsonElement result)
    {
        switch (result.ValueKind)
        {
            case JsonValueKind.Null:
                return OperationResult<LocationResult>.Success(new LocationResult([], 0));
            case JsonValueKind.Object:
                return TryLocation(result, out var single)
                    ? OperationResult<LocationResult>.Success(new LocationResult([single], 0))
                    : LspJson.Malformed<LocationResult>("Location");
            case JsonValueKind.Array:
                int dropped = 0;
                var locations = LspJson.ReadItems<LspLocation>(result, TryLocation, LspLimits.Locations, ref dropped);
                return OperationResult<LocationResult>.Success(new LocationResult(locations, dropped));
            default:
                return LspJson.Malformed<LocationResult>("Location");
        }
    }

    /// <summary>Reads a document URI. The text must parse as an absolute URI.</summary>
    public static bool TryDocumentUri(JsonElement element, out LspDocumentUri uri)
    {
        uri = default!;
        if (!LspJson.TryString(element, out var text) || !System.Uri.TryCreate(text, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        AbsolutePath? filePath = null;
        if (LspFileUri.TryToPath(parsed, out var path))
        {
            filePath = path;
        }

        uri = new LspDocumentUri(parsed, filePath);
        return true;
    }

    /// <summary>Reads a Location: <c>uri</c> and <c>range</c> are both required.</summary>
    public static bool TryPlainLocation(JsonElement element, out LspLocation location)
    {
        location = default!;
        if (!LspJson.TryRequired(element, "uri", TryDocumentUri, out LspDocumentUri uri) ||
            !LspJson.TryRequired(element, "range", LspJson.TryRange, out LspRange range))
        {
            return false;
        }

        location = new LspLocation(uri, range, null, null);
        return true;
    }

    /// <summary>
    /// Reads a Location or LocationLink. A <c>targetUri</c> member makes it a LocationLink, which requires
    /// <c>targetRange</c> and <c>targetSelectionRange</c>. <c>originSelectionRange</c> is optional.
    /// </summary>
    public static bool TryLocation(JsonElement element, out LspLocation location)
    {
        location = default!;
        if (!LspJson.TryGet(element, "targetUri", out _))
        {
            return TryPlainLocation(element, out location);
        }

        if (!LspJson.TryRequired(element, "targetUri", TryDocumentUri, out LspDocumentUri target) ||
            !LspJson.TryRequired(element, "targetRange", LspJson.TryRange, out LspRange range) ||
            !LspJson.TryRequired(element, "targetSelectionRange", LspJson.TryRange, out LspRange selection) ||
            !LspJson.TryOptionalValue(element, "originSelectionRange", LspJson.TryRange, out LspRange? origin))
        {
            return false;
        }

        location = new LspLocation(target, range, selection, origin);
        return true;
    }
}
