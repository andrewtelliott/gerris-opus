namespace Gerris.Core.Text;

/// <summary>Half-open range [Start, End) of UTF-16 code-unit offsets. Always 0 ≤ Start ≤ End.</summary>
public readonly record struct TextRange
{
    private TextRange(int start, int end)
    {
        Start = start;
        End = end;
    }

    public int Start { get; }

    public int End { get; }

    public int Length => End - Start;

    public bool IsEmpty => Start == End;

    public static TextRange FromBounds(int start, int end) =>
        TryFromBounds(start, end, out var range)
            ? range
            : throw new ArgumentOutOfRangeException(nameof(start), $"[{start}, {end}) is not a valid range (requires 0 <= start <= end).");

    public static TextRange FromStartLength(int start, int length) =>
        length >= 0 && start <= int.MaxValue - length
            ? FromBounds(start, start + length)
            : throw new ArgumentOutOfRangeException(nameof(length), $"Length {length} at {start} is not a valid range.");

    public static bool TryFromBounds(int start, int end, out TextRange range)
    {
        if (start < 0 || end < start)
        {
            range = default;
            return false;
        }

        range = new TextRange(start, end);
        return true;
    }

    public static TextRange Caret(int offset) => FromBounds(offset, offset);

    /// <summary>True when the range lies inside a document of <paramref name="documentLength"/> code units.</summary>
    public bool FitsIn(int documentLength) => End <= documentLength;

    public bool Contains(int offset) => offset >= Start && offset < End;

    /// <summary>True when the ranges share at least one code unit.</summary>
    public bool Overlaps(TextRange other) => Start < other.End && other.Start < End;

    public override string ToString() => $"[{Start}, {End})";
}
