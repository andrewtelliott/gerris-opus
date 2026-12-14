using System.Text;
using Gerris.Core.Results;

namespace Gerris.Core.Text;

/// <summary>Unit of the character component of a <see cref="LinePosition"/> (LSP <c>positionEncoding</c>).</summary>
public enum PositionEncoding
{
    Utf16,
    Utf8,
    Utf32,
}

/// <summary>Zero-based line and character, the character counted in some <see cref="PositionEncoding"/>.</summary>
public readonly record struct LinePosition(int Line, int Character);

/// <summary>
/// Converts between UTF-16 document offsets and line/character positions in UTF-16 code units, UTF-8 bytes or
/// Unicode scalar values. Positions inside a surrogate pair, inside a UTF-8 sequence, past the end of a line's
/// content or inside a CRLF terminator are rejected rather than clamped.
/// </summary>
public static class TextCoordinates
{
    public static OperationResult<LinePosition> ToPosition(TextSnapshot snapshot, int offset, PositionEncoding encoding)
    {
        if ((uint)offset > (uint)snapshot.Length)
        {
            return Invalid<LinePosition>($"Offset {offset} is outside the document [0, {snapshot.Length}].");
        }

        var line = snapshot.GetLineIndex(offset);
        var (start, length, _) = snapshot.GetLine(line);
        var column = offset - start;
        if (column > length)
        {
            return Invalid<LinePosition>($"Offset {offset} is inside the line terminator of line {line}.");
        }

        var text = snapshot.GetText(start, length);
        if (column > 0 && column < text.Length && char.IsLowSurrogate(text[column]) && char.IsHighSurrogate(text[column - 1]))
        {
            return Invalid<LinePosition>($"Offset {offset} splits a surrogate pair.");
        }

        var prefix = text.AsSpan(0, column);
        var character = encoding switch
        {
            PositionEncoding.Utf16 => column,
            PositionEncoding.Utf8 => Encoding.UTF8.GetByteCount(prefix),
            _ => CountScalars(prefix),
        };
        return OperationResult.Success(new LinePosition(line, character));
    }

    public static OperationResult<int> ToOffset(TextSnapshot snapshot, LinePosition position, PositionEncoding encoding)
    {
        if (position.Line < 0 || position.Line >= snapshot.LineCount)
        {
            return Invalid<int>($"Line {position.Line} is outside [0, {snapshot.LineCount}).");
        }

        if (position.Character < 0)
        {
            return Invalid<int>($"Character {position.Character} is negative.");
        }

        var (start, length, _) = snapshot.GetLine(position.Line);
        var text = snapshot.GetText(start, length);
        var units = 0;
        var index = 0;
        while (units < position.Character)
        {
            if (index >= text.Length)
            {
                return Invalid<int>($"Character {position.Character} is past the end of line {position.Line} ({units} {encoding} units).");
            }

            var width = char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
            var size = encoding switch
            {
                PositionEncoding.Utf16 => width,
                PositionEncoding.Utf8 => Encoding.UTF8.GetByteCount(text.AsSpan(index, width)),
                _ => 1,
            };
            if (units + size > position.Character)
            {
                return Invalid<int>($"Character {position.Character} on line {position.Line} falls inside a {encoding} encoded character.");
            }

            units += size;
            index += width;
        }

        return OperationResult.Success(start + index);
    }

    private static int CountScalars(ReadOnlySpan<char> text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }

            count++;
        }

        return count;
    }

    private static OperationResult<T> Invalid<T>(string message) => OperationResult<T>.Failure(ErrorCodes.InvalidArgument, message);
}
