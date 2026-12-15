using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Editing;

/// <summary>The edits of one comment toggle (sorted, in the offsets of the text they were computed for) and the selection that stands once they are applied.</summary>
internal readonly record struct CommentToggle(IReadOnlyList<TextEdit> Edits, TextSelection Selection);

/// <summary>
/// Comment toggle for the lines a selection touches: every line from the one its start is on to the one its end is
/// on, except that a selection ending at column 0 of a later line does not touch that line. Blank lines (empty, or
/// only spaces and tabs) are never changed and never decide anything.
/// <para>
/// With a line marker: when every other touched line starts with the marker behind its indentation, the marker and
/// one space behind it are removed from each; otherwise (also when only some lines are commented) the marker and a
/// space are added to each, all at the column of the least indented line so the markers line up.
/// </para>
/// <para>
/// With only a block comment: the text of the touched lines (from the first character that is not whitespace to
/// the last) is wrapped in the block markers, or unwrapped when it already starts and ends with them.
/// </para>
/// The selection keeps covering the text it covered: markers added at one of its ends stay outside it.
/// </summary>
internal static class CommentCommands
{
    /// <summary>Null when there is nothing to do: the language has no comment marker, or every touched line is blank.</summary>
    /// <param name="tabSize">Columns per tab stop, for lining markers up across lines indented with tabs and with spaces.</param>
    public static CommentToggle? Toggle(TextSnapshot text, TextSelection selection, CommentSettings comments, int tabSize)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentOutOfRangeException.ThrowIfLessThan(tabSize, 1);

        var first = text.GetLineIndex(selection.Start);
        var last = text.GetLineIndex(selection.End);
        if (last > first && selection.End == text.GetLineStart(last))
        {
            last--;
        }

        if (comments.Line is { Length: > 0 } marker)
        {
            return ToggleLines(text, selection, first, last, marker, tabSize);
        }

        return comments.Block is { Start.Length: > 0, End.Length: > 0 } block ? ToggleBlock(text, selection, first, last, block) : null;
    }

    private static CommentToggle? ToggleLines(TextSnapshot text, TextSelection selection, int first, int last, string marker, int tabSize)
    {
        // The lines that are not blank: where each starts, where its text starts and where it ends.
        var lines = new List<(int Start, int Content, int End)>();
        var commented = true;
        var column = int.MaxValue;
        for (var line = first; line <= last; line++)
        {
            var (start, length, _) = text.GetLine(line);
            var end = start + length;
            var content = Indentation(text, start, end, tabSize, int.MaxValue, out var indent);
            if (content == end)
            {
                continue;
            }

            lines.Add((start, content, end));
            column = Math.Min(column, indent);
            commented = commented && StartsWith(text, content, end, marker);
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var edits = new List<TextEdit>(lines.Count);
        if (commented)
        {
            foreach (var (_, content, end) in lines)
            {
                var length = marker.Length;
                if (content + length < end && text[content + length] == ' ')
                {
                    length++;
                }

                edits.Add(TextEdit.Delete(content, length));
            }
        }
        else
        {
            var added = marker + " ";
            foreach (var (start, content, _) in lines)
            {
                edits.Add(TextEdit.Insert(Indentation(text, start, content, tabSize, column, out _), added));
            }
        }

        return Mapped(edits, selection, caretFollows: true);
    }

    private static CommentToggle? ToggleBlock(TextSnapshot text, TextSelection selection, int first, int last, BlockComment block)
    {
        var start = text.GetLineStart(first);
        var (lastStart, lastLength, _) = text.GetLine(last);
        var end = lastStart + lastLength;
        while (start < end && IsBlank(text[start]))
        {
            start++;
        }

        if (start == end)
        {
            return null;
        }

        while (IsBlank(text[end - 1]))
        {
            end--;
        }

        var (opening, closing) = block;
        if (end - start >= opening.Length + closing.Length && StartsWith(text, start, end, opening) && StartsWith(text, end - closing.Length, end, closing))
        {
            // One space inside each marker goes with it; "/* */" has only one, which goes with the opening marker.
            var openingEnd = start + opening.Length;
            var closingStart = end - closing.Length;
            if (openingEnd < closingStart && text[openingEnd] == ' ')
            {
                openingEnd++;
            }

            if (closingStart > openingEnd && text[closingStart - 1] == ' ')
            {
                closingStart--;
            }

            return Mapped([TextEdit.Delete(start, openingEnd - start), TextEdit.Delete(closingStart, end - closingStart)], selection, caretFollows: true);
        }

        // A bare caret behind the text stays there, in front of the closing marker.
        return Mapped([TextEdit.Insert(start, opening + " "), TextEdit.Insert(end, " " + closing)], selection, caretFollows: selection.Caret < end);
    }

    /// <summary>
    /// Walks the spaces and tabs at the start of a line up to visual column <paramref name="stopColumn"/> and returns
    /// the offset reached: the first other character, <paramref name="end"/>, the position at that column, or the
    /// tab that would jump over it. <paramref name="column"/> is the visual column of that offset.
    /// </summary>
    private static int Indentation(TextSnapshot text, int start, int end, int tabSize, int stopColumn, out int column)
    {
        column = 0;
        var offset = start;
        for (; offset < end && column < stopColumn; offset++)
        {
            var unit = text[offset];
            if (unit is not (' ' or '\t'))
            {
                break;
            }

            var next = unit == '\t' ? column + tabSize - (column % tabSize) : column + 1;
            if (next > stopColumn)
            {
                break;
            }

            column = next;
        }

        return offset;
    }

    /// <summary>Spaces, tabs and line terminators: what surrounds the text of the touched lines.</summary>
    private static bool IsBlank(char unit) => unit is ' ' or '\t' or '\r' or '\n';

    /// <summary>Whether <paramref name="marker"/> stands at <paramref name="offset"/> and ends at or before <paramref name="end"/>.</summary>
    private static bool StartsWith(TextSnapshot text, int offset, int end, string marker)
    {
        if (end - offset < marker.Length)
        {
            return false;
        }

        for (var i = 0; i < marker.Length; i++)
        {
            if (text[offset + i] != marker[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The toggle with the selection moved through <paramref name="edits"/>. Text added exactly at the selection's
    /// start goes in front of it and text added exactly at its end goes behind it, so the same text stays selected.
    /// </summary>
    /// <param name="caretFollows">For a bare caret: whether text added exactly at it goes in front of it (the caret stays with the character behind it).</param>
    private static CommentToggle Mapped(IReadOnlyList<TextEdit> edits, TextSelection selection, bool caretFollows)
    {
        var start = Map(selection.Start, edits, !selection.IsEmpty || caretFollows);
        var end = selection.IsEmpty ? start : Map(selection.End, edits, follows: false);
        return new CommentToggle(edits, selection.Caret < selection.Anchor ? new TextSelection(end, start) : new TextSelection(start, end));
    }

    /// <summary>
    /// <paramref name="offset"/> after <paramref name="edits"/> (insertions and deletions, sorted): an offset inside
    /// removed text moves to where that text was; text added exactly at it goes in front of it only when it <paramref name="follows"/>.
    /// </summary>
    private static int Map(int offset, IReadOnlyList<TextEdit> edits, bool follows)
    {
        var shift = 0;
        foreach (var edit in edits)
        {
            var range = edit.Range;
            if (range.Start > offset || (range.Start == offset && !(range.IsEmpty && follows)))
            {
                break;
            }

            if (range.End > offset)
            {
                return range.Start + shift;
            }

            shift += edit.NewText.Length - range.Length;
        }

        return offset + shift;
    }
}
