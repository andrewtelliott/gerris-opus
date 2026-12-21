using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>Which range of an InsertReplaceEdit is replaced (LSP 3.17 §3.15 <c>InsertReplaceEdit</c>).</summary>
internal enum CompletionInsertMode
{
    /// <summary>Replace only the insert range (text before the cursor).</summary>
    Insert,

    /// <summary>Replace the replace range (the whole word at the cursor). Used when the item has no replace range.</summary>
    Replace,
}

/// <summary>
/// The edits a completion produces, in the coordinates of the version it was computed for. The edits are one batch.
/// <see cref="CaretOffset"/> and <see cref="Placeholders"/> are in the coordinates after the batch is applied.
/// </summary>
internal sealed record CompletionPlan(IReadOnlyList<TextEdit> Edits, int CaretOffset, IReadOnlyList<TextRange> Placeholders);

/// <summary>The result of applying a completion: the document change and the final caret and placeholders.</summary>
internal sealed record CompletionApplied(DocumentChange Change, int CaretOffset, IReadOnlyList<TextRange> Placeholders);

/// <summary>
/// Applies a completion item (LSP 3.17 §3.15). The main edit is the item's <c>textEdit</c>, or, without one, the word
/// before the cursor replaced by <c>insertText</c>. The additional edits join the same batch, so the whole completion
/// is one version check and one undo step.
/// </summary>
internal static class CompletionApplication
{
    /// <summary>
    /// Builds the batch for <paramref name="item"/> from the list's snapshot. Fails when an LSP range does not map onto
    /// the snapshot (<see cref="ErrorCodes.InvalidArgument"/>) or the snippet is malformed. Line breaks in the inserted
    /// and additional text (LF, CRLF or CR from the server) are converted to <paramref name="newline"/>, so the document
    /// keeps its newline setting; the caret and placeholders are computed on the converted text.
    /// </summary>
    public static OperationResult<CompletionPlan> Plan(CompletionOutcome outcome, CompletionItemResult item, CompletionInsertMode mode, string newline)
    {
        var snapshot = outcome.Snapshot;
        TextRange main;
        if (item.TextEdit is { } textEdit)
        {
            var range = mode == CompletionInsertMode.Replace && textEdit.Edit.ReplaceRange is { } replace
                ? replace
                : textEdit.Edit.Range;
            var converted = LspPositionConversion.ToTextRange(snapshot, range, outcome.Encoding);
            if (!converted.IsSuccess)
            {
                return converted.Error!;
            }

            main = converted.Value;
        }
        else
        {
            main = TextRange.FromBounds(WordStart(snapshot, outcome.CaretOffset), outcome.CaretOffset);
        }

        string newText = ToNewlines(item.InsertText, newline);
        int caretInText = newText.Length;
        IReadOnlyList<SnippetPlaceholder> stops = [];
        if (item.IsSnippet)
        {
            var parsed = SnippetText.Parse(newText);
            if (!parsed.IsSuccess)
            {
                return parsed.Error!;
            }

            newText = parsed.Value.Text;
            caretInText = parsed.Value.Caret;
            stops = parsed.Value.Placeholders;
        }

        var edits = new List<TextEdit>(item.AdditionalTextEdits.Count + 1) { new(main, newText) };
        int shift = 0;
        foreach (var additional in item.AdditionalTextEdits)
        {
            var converted = LspPositionConversion.ToTextRange(snapshot, additional.Edit.Range, outcome.Encoding);
            if (!converted.IsSuccess)
            {
                return converted.Error!;
            }

            string additionalText = ToNewlines(additional.NewText, newline);
            edits.Add(new TextEdit(converted.Value, additionalText));
            if (converted.Value.End <= main.Start)
            {
                shift += additionalText.Length - converted.Value.Length;
            }
        }

        int origin = main.Start + shift;
        var placeholders = new List<TextRange>(stops.Count);
        foreach (var stop in stops)
        {
            placeholders.Add(TextRange.FromStartLength(origin + stop.Start, stop.Length));
        }

        return OperationResult<CompletionPlan>.Success(new CompletionPlan(edits, origin + caretInText, placeholders));
    }

    /// <summary>
    /// Applies the plan at the version of <paramref name="outcome"/>. Fails with <see cref="ErrorCodes.StaleVersion"/>
    /// when the document has changed since the list was requested, and with no change to the text.
    /// </summary>
    public static OperationResult<CompletionApplied> Apply(Document document, CompletionOutcome outcome, CompletionItemResult item, CompletionInsertMode mode)
    {
        var plan = Plan(outcome, item, mode, document.Format.NewlineText);
        if (!plan.IsSuccess)
        {
            return plan.Error!;
        }

        var change = document.ApplyEdits(outcome.Version, plan.Value.Edits);
        if (!change.IsSuccess)
        {
            return change.Error!;
        }

        return OperationResult<CompletionApplied>.Success(new CompletionApplied(change.Value, plan.Value.CaretOffset, plan.Value.Placeholders));
    }

    /// <summary>
    /// Replaces each LF, CRLF or CR in <paramref name="text"/> with <paramref name="newline"/>. Text without a line break is
    /// returned unchanged, without a copy.
    /// </summary>
    private static string ToNewlines(string text, string newline)
    {
        if (text.IndexOfAny(['\r', '\n']) < 0)
        {
            return text;
        }

        return text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", newline);
    }

    /// <summary>The start of the identifier that ends at <paramref name="caret"/>. It is the caret when no identifier precedes it.</summary>
    internal static int WordStart(TextSnapshot snapshot, int caret)
    {
        int start = caret;
        while (start > 0 && IsWordChar(snapshot[start - 1]))
        {
            start--;
        }

        return start;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
