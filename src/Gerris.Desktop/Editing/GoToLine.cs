using Gerris.Core.Results;

namespace Gerris.Desktop.Editing;

/// <summary>Where a go-to-line request points: a 1-based line and, when given, a 1-based column in UTF-16 code units.</summary>
internal readonly record struct GoToTarget(int Line, int? Column);

/// <summary>Reads what the user types into the go-to-line prompt.</summary>
internal static class GoToLine
{
    private static readonly Dictionary<string, string> Malformed = new() { ["reason"] = "malformed" };

    /// <summary>
    /// Parses <c>line</c>, <c>line:column</c> or either with a leading colon (<c>:line</c>, as pasted from
    /// <c>file:line</c>). Blanks around the input and around the numbers are ignored. Only the form is checked here:
    /// whether the line exists is the document's answer (<see cref="EditorSession.GoTo"/>), and numbers too large
    /// for an <see cref="int"/> become <see cref="int.MaxValue"/> so that they fail, or clamp, the same way there.
    /// </summary>
    public static OperationResult<GoToTarget> Parse(string? input)
    {
        var text = input.AsSpan().Trim();
        if (text.Length > 0 && text[0] == ':')
        {
            text = text[1..];
        }

        var colon = text.IndexOf(':');
        if (!TryNumber(colon < 0 ? text : text[..colon], out var line))
        {
            return Failure();
        }

        if (colon < 0)
        {
            return OperationResult.Success(new GoToTarget(line, null));
        }

        return TryNumber(text[(colon + 1)..], out var column)
            ? OperationResult.Success(new GoToTarget(line, column))
            : Failure();
    }

    /// <summary>One run of ASCII digits (no sign, no separators), saturating at <see cref="int.MaxValue"/>.</summary>
    private static bool TryNumber(ReadOnlySpan<char> text, out int number)
    {
        text = text.Trim();
        long value = 0;
        foreach (var unit in text)
        {
            if (!char.IsAsciiDigit(unit))
            {
                number = 0;
                return false;
            }

            value = Math.Min((value * 10) + (unit - '0'), int.MaxValue);
        }

        number = (int)value;
        return text.Length > 0;
    }

    private static OperationResult<GoToTarget> Failure() =>
        OperationResult<GoToTarget>.Failure(
            ErrorCodes.InvalidArgument, "Enter a line number, or a line and a column like 12:5.", Malformed);
}
