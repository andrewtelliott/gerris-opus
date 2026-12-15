using Gerris.Core.Documents;
using Gerris.Core.Text;

namespace Gerris.Desktop.Editing;

/// <summary>The one edit a line command makes and the selection that stands once it is applied.</summary>
internal readonly record struct LineCommand(TextEdit Edit, TextSelection Selection);

/// <summary>
/// Duplicate and delete for the lines a selection touches: every line from the one its start is on to the one its
/// end is on. A selection that ends at column 0 of a later line does not touch that line (it selects whole lines
/// above it). Terminators are copied and removed as they are, so each line keeps its own style (CR LF, CR or LF).
/// Limit: CR directly followed by LF is always one terminator, so in a document that mixes lone CR with LF a
/// command that brings a lone CR in front of an empty LF-terminated line joins the two into one CR LF.
/// </summary>
internal static class LineCommands
{
    /// <summary>
    /// Inserts a copy of the touched lines directly below them and moves the selection onto the copy (same lines
    /// and columns). The last line of the document has no terminator to copy: <paramref name="newline"/> (the
    /// document's own) separates it from its copy.
    /// </summary>
    public static LineCommand Duplicate(TextSnapshot text, TextSelection selection, string newline)
    {
        var (start, end, terminated) = Block(text, selection, out _);
        var block = text.GetText(start, end - start);
        if (!terminated)
        {
            // An empty last line behind a lone CR: a line feed there would turn that CR into CR LF instead of adding a line.
            var separator = newline == "\n" && end > 0 && text[end - 1] == '\r' ? "\r" : newline;
            block = separator + block;
        }

        return new LineCommand(
            TextEdit.Insert(end, block),
            new TextSelection(selection.Anchor + block.Length, selection.Caret + block.Length));
    }

    /// <summary>
    /// Removes the touched lines with their terminators; the caret goes to the start of the line that takes their
    /// place. When the document's last line is among them there is no terminator behind the block, so the one in
    /// front of it goes instead and the caret goes to the start of the line that is last afterwards. Null when
    /// there is nothing to remove (an empty document).
    /// </summary>
    public static LineCommand? Delete(TextSnapshot text, TextSelection selection)
    {
        var (start, end, terminated) = Block(text, selection, out var firstLine);
        var caret = start;
        if (!terminated && firstLine > 0)
        {
            var previous = text.GetLine(firstLine - 1);
            start = previous.Start + previous.Length;
            caret = previous.Start;
        }

        return start == end ? null : new LineCommand(TextEdit.Delete(start, end - start), TextSelection.At(caret));
    }

    /// <summary>The touched lines as one range including the last one's terminator; <c>Terminated</c> is false when that line is the document's last.</summary>
    private static (int Start, int End, bool Terminated) Block(TextSnapshot text, TextSelection selection, out int firstLine)
    {
        firstLine = text.GetLineIndex(selection.Start);
        var lastLine = text.GetLineIndex(selection.End);
        if (lastLine > firstLine && selection.End == text.GetLineStart(lastLine))
        {
            lastLine--;
        }

        var last = text.GetLine(lastLine);
        return (text.GetLineStart(firstLine), last.Start + last.Length + last.BreakLength, last.BreakLength > 0);
    }
}
