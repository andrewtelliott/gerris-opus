using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Editing;

/// <summary>
/// What an indentation command does: <see cref="Edits"/> (sorted, without overlap, in the offsets of the text they
/// were computed for) and the selection that stands once they are applied.
/// </summary>
internal sealed record IndentChange(IReadOnlyList<TextEdit> Edits, TextSelection Selection);

/// <summary>
/// Indent (Tab) and outdent (Shift+Tab). The lines a selection touches run from the line its start is on to the
/// line its end is on; a selection that ends at column 0 of a later line does not touch that line. Leading
/// whitespace is spaces and tabs only. Line terminators are never part of an edit, so LF, CR LF and CR documents
/// (and the last line, which has none) are handled alike.
/// </summary>
internal static class IndentCommands
{
    /// <summary>
    /// With a selection that spans lines: puts one <see cref="IndentationSettings.Unit"/> in front of every touched
    /// line that has text (empty and whitespace-only lines stay as they are). The selection keeps covering the same
    /// text, except that an end at column 0 stays there, so whole-line selections stay whole-line. Otherwise (a
    /// caret, or a selection inside one line): the unit replaces the selection and the caret stands behind it.
    /// Null when no line was indented.
    /// </summary>
    public static IndentChange? Indent(TextSnapshot text, TextSelection selection, IndentationSettings indentation)
    {
        var unit = indentation.Unit;
        var first = text.GetLineIndex(selection.Start);
        var last = text.GetLineIndex(selection.End);
        if (first == last)
        {
            return new IndentChange([new TextEdit(selection.Range, unit)], TextSelection.At(selection.Start + unit.Length));
        }

        if (selection.End == text.GetLineStart(last))
        {
            last--;
        }

        var edits = new List<TextEdit>(last - first + 1);
        var startShift = 0;
        for (var line = first; line <= last; line++)
        {
            var (start, length, _) = text.GetLine(line);
            if (IsBlank(text, start, length))
            {
                continue;
            }

            edits.Add(TextEdit.Insert(start, unit));
            if (start < selection.Start)
            {
                startShift = unit.Length;
            }
        }

        // Every indented line starts in front of the selection's end: an end at column 0 is on a line that is not touched.
        return edits.Count == 0 ? null : new IndentChange(edits, Moved(selection, startShift, edits.Count * unit.Length));
    }

    /// <summary>
    /// Removes up to one level from the front of every touched line (the caret's line when nothing is selected):
    /// leading whitespace up to column <see cref="IndentationSettings.Size"/>, where a tab reaches that column from
    /// wherever it stands. That is one tab, <c>Size</c> spaces, fewer spaces followed by a tab, or all the spaces of
    /// a line that has fewer. The selection keeps covering the same text; an end inside removed whitespace moves to
    /// the start of its line. Null when no touched line starts with whitespace.
    /// </summary>
    public static IndentChange? Outdent(TextSnapshot text, TextSelection selection, IndentationSettings indentation)
    {
        var first = text.GetLineIndex(selection.Start);
        var last = text.GetLineIndex(selection.End);
        if (last > first && selection.End == text.GetLineStart(last))
        {
            last--;
        }

        var edits = new List<TextEdit>();
        var startShift = 0;
        var endShift = 0;
        for (var line = first; line <= last; line++)
        {
            var (start, length, breakLength) = text.GetLine(line);
            var count = LevelLength(text, start, length, indentation.Size);
            if (count == 0 || (count == length && JoinsTerminators(text, start, length, breakLength)))
            {
                continue;
            }

            edits.Add(TextEdit.Delete(start, count));
            startShift -= Math.Clamp(selection.Start - start, 0, count);
            endShift -= Math.Clamp(selection.End - start, 0, count);
        }

        return edits.Count == 0 ? null : new IndentChange(edits, Moved(selection, startShift, endShift));
    }

    private static bool IsBlank(TextSnapshot text, int start, int length)
    {
        for (var offset = start; offset < start + length; offset++)
        {
            if (text[offset] is not (' ' or '\t'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>How many leading characters of the line make up its first indentation level (0 when it starts with text).</summary>
    private static int LevelLength(TextSnapshot text, int start, int length, int size)
    {
        var count = 0;
        for (var column = 0; count < length && column < size; count++)
        {
            var unit = text[start + count];
            if (unit == '\t')
            {
                column = size;
            }
            else if (unit == ' ')
            {
                column++;
            }
            else
            {
                break;
            }
        }

        return count;
    }

    /// <summary>
    /// True for a line between a lone CR and an LF (only in documents that mix terminators): emptying it would make
    /// the two one CR LF and so remove a line, which outdent never does.
    /// </summary>
    private static bool JoinsTerminators(TextSnapshot text, int start, int length, int breakLength) =>
        breakLength == 1 && start > 0 && text[start - 1] == '\r' && text[start + length] == '\n';

    /// <summary>The selection with its start and end moved, in the direction it had.</summary>
    private static TextSelection Moved(TextSelection selection, int startShift, int endShift)
    {
        var start = selection.Start + startShift;
        var end = selection.End + endShift;
        return selection.Anchor <= selection.Caret ? new TextSelection(start, end) : new TextSelection(end, start);
    }
}
