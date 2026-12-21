namespace Gerris.Desktop.Languages;

/// <summary>Diagnostic severity, most severe first (the order the panel's filter relies on).</summary>
internal enum DiagnosticSeverity
{
    Error,
    Warning,
    Information,
    Hint,
}

/// <summary>One completion candidate as the editor shows it. <see cref="InsertText"/> is plain text; snippets are already expanded.</summary>
internal sealed record CompletionEntry(string Label, string? Detail, string InsertText, IReadOnlyList<string> CommitCharacters);

/// <summary>
/// A completion list computed at <see cref="Version"/>. <see cref="ReplaceStart"/> is the document offset where the
/// replaced word begins; the typed text from there to the caret is the filter. <see cref="IsIncomplete"/> asks the
/// editor to request the list again as the filter grows.
/// </summary>
internal sealed record CompletionList(long Version, int ReplaceStart, bool IsIncomplete, IReadOnlyList<CompletionEntry> Items);

/// <summary>Hover text at a document offset, computed at <see cref="Version"/>. The text is shown as plain text.</summary>
internal sealed record HoverInfo(long Version, int Offset, string Text);

/// <summary>
/// Signature help computed at <see cref="Version"/>: the label, and the range of the active parameter within it.
/// <see cref="ActiveLength"/> is 0 when no parameter is active.
/// </summary>
internal sealed record SignatureInfo(long Version, string Label, int ActiveStart, int ActiveLength);

/// <summary>
/// One diagnostic. Lines and columns are 1-based; the end is exclusive. The panel navigates to the exact range.
/// </summary>
internal sealed record DiagnosticEntry(DiagnosticSeverity Severity, string Message, int StartLine, int StartColumn, int EndLine, int EndColumn);

/// <summary>
/// The requests the UI makes. Each takes the caret offset and returns null when the server has nothing; the editor
/// discards results whose document version has moved on.
/// </summary>
internal sealed record LanguageUiRequests(
    Func<int, CancellationToken, Task<CompletionList?>> Complete,
    Func<int, CancellationToken, Task<HoverInfo?>> Hover,
    Func<int, CancellationToken, Task<SignatureInfo?>> Signature);
