using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp.Results;

/// <summary>A related location attached to a diagnostic (LSP 3.17 <c>DiagnosticRelatedInformation</c>).</summary>
internal sealed record DiagnosticRelatedInfo(LspLocation Location, string Message);

/// <summary>
/// A normalized diagnostic (LSP 3.17 §3.15 <c>Diagnostic</c>). <see cref="Severity"/> is 1 (Error) to 4 (Hint).
/// <see cref="Code"/> is the code as text, whether the server sent a number or a string.
/// </summary>
internal sealed record LspDiagnostic(
    LspRange Range,
    int Severity,
    string? Code,
    string? Source,
    string Message,
    IReadOnlyList<DiagnosticRelatedInfo> RelatedInformation);

/// <summary>A normalized <c>textDocument/publishDiagnostics</c> notification (LSP 3.17 §3.15).</summary>
internal sealed record PublishDiagnosticsResult(LspDocumentUri Uri, int? Version, IReadOnlyList<LspDiagnostic> Diagnostics, int DroppedItems);

/// <summary>Normalizes <c>textDocument/publishDiagnostics</c> parameters (LSP 3.17 §3.15).</summary>
internal static class DiagnosticResults
{
    private const int DefaultSeverity = 1;
    private const int MinSeverity = 1;
    private const int MaxSeverity = 4;

    /// <summary>
    /// Normalizes the notification params. A missing or malformed <c>uri</c> or <c>diagnostics</c> returns a failure
    /// with <see cref="ErrorCodes.ProviderFailure"/>. A malformed diagnostic is dropped and counted.
    /// </summary>
    /// <remarks>
    /// [INFERENCE] A missing <c>severity</c> is read as 1 (Error). The 3.17 spec leaves it optional without naming a
    /// default. This follows the convention used by common clients, and is not verified against a real server.
    /// </remarks>
    public static OperationResult<PublishDiagnosticsResult> Normalize(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !LspJson.TryRequired(parameters, "uri", LocationResults.TryDocumentUri, out LspDocumentUri uri) ||
            !LspJson.TryRequired(parameters, "diagnostics", IsArray, out JsonElement diagnostics) ||
            !LspJson.TryOptionalValue(parameters, "version", LspJson.TryInt, out int? version))
        {
            return LspJson.Malformed<PublishDiagnosticsResult>("publishDiagnostics");
        }

        int dropped = 0;
        var list = LspJson.ReadItems<LspDiagnostic>(diagnostics, TryDiagnostic, LspLimits.Diagnostics, ref dropped);
        return OperationResult<PublishDiagnosticsResult>.Success(new PublishDiagnosticsResult(uri, version, list, dropped));
    }

    private static bool IsArray(JsonElement element, out JsonElement array)
    {
        array = element;
        return element.ValueKind == JsonValueKind.Array;
    }

    private static bool TryDiagnostic(JsonElement element, out LspDiagnostic diagnostic)
    {
        diagnostic = default!;
        if (!LspJson.TryRequired(element, "range", LspJson.TryRange, out LspRange range) ||
            !LspJson.TryRequired(element, "message", LspJson.TryString, out string message) ||
            !LspJson.TryOptionalValue(element, "severity", LspJson.TryInt, out int? severity) ||
            !TryCode(element, out string? code) ||
            !LspJson.TryOptional(element, "source", LspJson.TryString, out string? source) ||
            !TryRelated(element, out var related))
        {
            return false;
        }

        int level = severity ?? DefaultSeverity;
        if (level is < MinSeverity or > MaxSeverity)
        {
            return false;
        }

        diagnostic = new LspDiagnostic(range, level, code, source, message, related);
        return true;
    }

    /// <summary>Reads <c>code</c>, which is an integer or a string (LSP 3.17 <c>integer | string</c>).</summary>
    private static bool TryCode(JsonElement element, out string? code)
    {
        code = null;
        if (!LspJson.TryGet(element, "code", out var member))
        {
            return true;
        }

        if (LspJson.TryString(member, out var text))
        {
            code = text;
            return true;
        }

        if (LspJson.TryInt(member, out int number))
        {
            code = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static bool TryRelated(JsonElement element, out IReadOnlyList<DiagnosticRelatedInfo> related)
    {
        related = [];
        if (!LspJson.TryGet(element, "relatedInformation", out var array))
        {
            return true;
        }

        if (array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        int dropped = 0;
        related = LspJson.ReadItems<DiagnosticRelatedInfo>(array, TryRelatedInfo, LspLimits.RelatedInformation, ref dropped);

        // Related information is advisory. Dropping an entry must not lose the diagnostic itself.
        return true;
    }

    private static bool TryRelatedInfo(JsonElement element, out DiagnosticRelatedInfo info)
    {
        info = default!;
        if (!LspJson.TryRequired(element, "location", LocationResults.TryPlainLocation, out LspLocation location) ||
            !LspJson.TryRequired(element, "message", LspJson.TryString, out string message))
        {
            return false;
        }

        info = new DiagnosticRelatedInfo(location, message);
        return true;
    }
}
