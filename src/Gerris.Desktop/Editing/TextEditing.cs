using Gerris.Core.Documents;
using Gerris.Core.Text;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The edit a keystroke makes at the selection, or null when it changes nothing. A selection is always replaced as
/// a whole. With a bare caret, Backspace and Delete remove one whole character as the user sees it (a grapheme
/// cluster): a surrogate pair, a base letter with its marks, a joined emoji, or a line terminator (CR LF as one,
/// which joins the two lines). After any of these edits the caret stands at <see cref="CaretAfter"/>.
/// </summary>
internal static class TextEditing
{
    /// <summary>Typing or pasting: <paramref name="text"/> replaces the selection.</summary>
    public static TextEdit? Insert(TextSelection selection, string text) =>
        text.Length == 0 && selection.IsEmpty ? null : new TextEdit(selection.Range, text);

    public static TextEdit? Backspace(TextSnapshot text, TextSelection selection) =>
        Remove(selection.IsEmpty ? TextRange.FromBounds(TextBoundaries.Previous(text, selection.Caret), selection.Caret) : selection.Range);

    public static TextEdit? Delete(TextSnapshot text, TextSelection selection) =>
        Remove(selection.IsEmpty ? TextRange.FromBounds(selection.Caret, TextBoundaries.Next(text, selection.Caret)) : selection.Range);

    /// <summary>Where the caret stands once <paramref name="edit"/> is applied: behind the text it put in.</summary>
    public static int CaretAfter(TextEdit edit) => edit.Range.Start + edit.NewText.Length;

    private static TextEdit? Remove(TextRange range) => range.IsEmpty ? null : new TextEdit(range, string.Empty);
}
