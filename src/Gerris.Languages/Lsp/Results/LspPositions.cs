using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Languages.Lsp.Results;

/// <summary>
/// LSP 3.17 <c>Position</c>: a zero-based line and a character in the negotiated position encoding (UTF-16 by
/// default; <c>general.positionEncodings</c>).
/// </summary>
internal readonly record struct LspPosition(int Line, int Character);

/// <summary>LSP 3.17 <c>Range</c>. Readers reject a range whose end is before its start.</summary>
internal readonly record struct LspRange(LspPosition Start, LspPosition End);

/// <summary>
/// Maps LSP positions onto a <see cref="TextSnapshot"/>, using the core coordinate rules. Per LSP 3.17 a character
/// past the end of its line is clamped to the end of that line's content, not rejected.
/// </summary>
internal static class LspPositionConversion
{
    /// <summary>
    /// Maps a position to a UTF-16 offset. Fails when the line is past the document's last line, or when the character
    /// falls inside a code point in <paramref name="encoding"/>, as <see cref="TextCoordinates"/> does.
    /// </summary>
    public static OperationResult<int> ToOffset(TextSnapshot snapshot, LspPosition position, PositionEncoding encoding)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (position.Line >= snapshot.LineCount)
        {
            return OperationResult<int>.Failure(ErrorCodes.InvalidArgument, "Position line is past the end of the document.");
        }

        var (start, length, _) = snapshot.GetLine(position.Line);
        var lineEnd = TextCoordinates.ToPosition(snapshot, start + length, encoding);
        if (!lineEnd.IsSuccess)
        {
            return OperationResult<int>.Failure(lineEnd.Error!);
        }

        var character = Math.Min(position.Character, lineEnd.Value.Character);
        return TextCoordinates.ToOffset(snapshot, new LinePosition(position.Line, character), encoding);
    }

    /// <summary>Maps a range to a <see cref="TextRange"/> using <see cref="ToOffset"/> for both ends.</summary>
    public static OperationResult<TextRange> ToTextRange(TextSnapshot snapshot, LspRange range, PositionEncoding encoding)
    {
        var start = ToOffset(snapshot, range.Start, encoding);
        if (!start.IsSuccess)
        {
            return OperationResult<TextRange>.Failure(start.Error!);
        }

        var end = ToOffset(snapshot, range.End, encoding);
        if (!end.IsSuccess)
        {
            return OperationResult<TextRange>.Failure(end.Error!);
        }

        return TextRange.TryFromBounds(start.Value, end.Value, out var textRange)
            ? OperationResult<TextRange>.Success(textRange)
            : OperationResult<TextRange>.Failure(ErrorCodes.InvalidArgument, "Range end precedes its start.");
    }

    /// <summary>Maps a UTF-16 offset to a position in <paramref name="encoding"/>.</summary>
    public static OperationResult<LspPosition> FromOffset(TextSnapshot snapshot, int offset, PositionEncoding encoding) =>
        TextCoordinates.ToPosition(snapshot, offset, encoding).Map(p => new LspPosition(p.Line, p.Character));
}
