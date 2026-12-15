using Gerris.Core.Results;

namespace Gerris.Desktop.Editing;

/// <summary>Navigation to a position given by the user rather than reached by moving the caret.</summary>
internal sealed partial class EditorSession
{
    /// <summary>
    /// Puts a bare caret on the 1-based <paramref name="line"/>: at its start, or at the 1-based
    /// <paramref name="column"/> (UTF-16 code units). A column past the line's text goes to the end of the text, in
    /// front of the terminator; one inside a character goes to that character's start.
    /// </summary>
    /// <returns>
    /// The caret's offset, or <see cref="ErrorCodes.InvalidArgument"/> when the line does not exist or the column
    /// is below 1 (the selection is then left as it was).
    /// </returns>
    public OperationResult<int> GoTo(int line, int? column = null)
    {
        Mirror.Flush();
        var text = Mirror.Snapshot;
        if (line < 1 || line > text.LineCount)
        {
            return OperationResult<int>.Failure(
                ErrorCodes.InvalidArgument,
                text.LineCount == 1 ? "The document has only line 1." : $"The line must be between 1 and {text.LineCount}.",
                new Dictionary<string, string> { ["reason"] = "line_out_of_range" });
        }

        if (column < 1)
        {
            return OperationResult<int>.Failure(
                ErrorCodes.InvalidArgument,
                "The column must be 1 or greater.",
                new Dictionary<string, string> { ["reason"] = "column_out_of_range" });
        }

        var (start, length, _) = text.GetLine(line - 1);
        Select(TextSelection.At(start + Math.Min((column ?? 1) - 1, length)));
        return OperationResult.Success(Selection.Caret);
    }
}
