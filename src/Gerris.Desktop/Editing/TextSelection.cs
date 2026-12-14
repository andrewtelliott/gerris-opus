using Gerris.Core.Documents;
using Gerris.Core.Text;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The editor's one selection, in UTF-16 offsets of a document version: <see cref="Anchor"/> is where it started,
/// <see cref="Caret"/> is the end that moves. They are equal when nothing is selected. There is exactly one per
/// editor (multicursor and rectangular selection are V1 exclusions).
/// </summary>
internal readonly record struct TextSelection(int Anchor, int Caret)
{
    public static TextSelection At(int offset) => new(offset, offset);

    public bool IsEmpty => Anchor == Caret;

    public int Start => Math.Min(Anchor, Caret);

    public int End => Math.Max(Anchor, Caret);

    public TextRange Range => TextRange.FromBounds(Start, End);

    /// <summary>
    /// The same selection after <paramref name="edits"/> (sorted, in the coordinates this selection is in) were
    /// applied by someone else: text before an end shifts it, an end inside replaced text moves behind the
    /// replacement, and text inserted exactly at an end goes in front of it.
    /// </summary>
    public TextSelection After(IReadOnlyList<TextEdit> edits) => new(Map(Anchor, edits), Map(Caret, edits));

    private static int Map(int offset, IReadOnlyList<TextEdit> edits)
    {
        var shift = 0;
        foreach (var edit in edits)
        {
            var range = edit.Range;
            if (range.End <= offset)
            {
                shift += edit.NewText.Length - range.Length;
            }
            else if (range.Start < offset)
            {
                return range.Start + shift + edit.NewText.Length;
            }
            else
            {
                break;
            }
        }

        return offset + shift;
    }
}
