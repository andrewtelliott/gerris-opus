using Gerris.Core.Text;

namespace Gerris.Desktop.Editing;

/// <summary>A keyboard movement of the caret.</summary>
internal enum CaretMotion
{
    Left,
    Right,
    WordLeft,
    WordRight,
    LineStart,
    LineEnd,
    DocumentStart,
    DocumentEnd,
    Up,
    Down,
    PageUp,
    PageDown,
}

internal static class CaretMotions
{
    /// <summary>
    /// Applies <paramref name="motion"/> to the one selection. Without <paramref name="extend"/> the result is a bare
    /// caret (Left and Right first collapse an existing selection to that side); with it the anchor stays and only
    /// the caret moves. The caret always lands on a <see cref="TextBoundaries">valid boundary</see>.
    /// </summary>
    /// <param name="column">The visual column vertical moves aim for; kept across consecutive vertical moves, cleared by any other.</param>
    public static TextSelection Move(
        TextSnapshot text, TextSelection selection, CaretMotion motion, bool extend, int pageLines, int tabWidth, ref int? column)
    {
        int caret;
        switch (motion)
        {
            case CaretMotion.Up:
                caret = Vertical(text, selection.Caret, -1, tabWidth, ref column);
                break;
            case CaretMotion.Down:
                caret = Vertical(text, selection.Caret, 1, tabWidth, ref column);
                break;
            case CaretMotion.PageUp:
                caret = Vertical(text, selection.Caret, -pageLines, tabWidth, ref column);
                break;
            case CaretMotion.PageDown:
                caret = Vertical(text, selection.Caret, pageLines, tabWidth, ref column);
                break;
            default:
                column = null;
                caret = motion switch
                {
                    CaretMotion.Left when !extend && !selection.IsEmpty => selection.Start,
                    CaretMotion.Right when !extend && !selection.IsEmpty => selection.End,
                    CaretMotion.Left => TextBoundaries.Previous(text, selection.Caret),
                    CaretMotion.Right => TextBoundaries.Next(text, selection.Caret),
                    CaretMotion.WordLeft => TextBoundaries.PreviousWord(text, selection.Caret),
                    CaretMotion.WordRight => TextBoundaries.NextWord(text, selection.Caret),
                    CaretMotion.LineStart => TextBoundaries.LineStart(text, selection.Caret),
                    CaretMotion.LineEnd => TextBoundaries.LineEnd(text, selection.Caret),
                    CaretMotion.DocumentStart => 0,
                    CaretMotion.DocumentEnd => text.Length,
                    _ => throw new ArgumentOutOfRangeException(nameof(motion), motion, null),
                };
                break;
        }

        return extend ? selection with { Caret = caret } : TextSelection.At(caret);
    }

    /// <summary>Moves by whole lines towards the remembered column; past the first or last line it goes to the start or end of the text.</summary>
    private static int Vertical(TextSnapshot text, int caret, int lines, int tabWidth, ref int? column)
    {
        var line = text.GetLineIndex(caret);
        var target = line + lines;
        if (target < 0)
        {
            return 0;
        }

        if (target >= text.LineCount)
        {
            return text.Length;
        }

        column ??= TextBoundaries.Column(text, text.GetLineStart(line), caret, tabWidth);
        return TextBoundaries.OffsetAtColumn(text, target, column.Value, tabWidth);
    }
}
