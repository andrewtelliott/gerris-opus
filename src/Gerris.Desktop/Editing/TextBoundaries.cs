using System.Buffers;
using System.Globalization;
using System.Text;
using Gerris.Core.Text;

namespace Gerris.Desktop.Editing;

/// <summary>
/// Where a caret may stand and how it steps. A valid position is a boundary between extended grapheme clusters
/// (Unicode UAX #29, as implemented by <see cref="StringInfo"/>): never between the halves of a surrogate pair,
/// between CR and LF, or between a base character and its combining marks or joined emoji parts. Everything
/// reads the snapshot locally around the position; no line or document text is materialized.
/// </summary>
internal static class TextBoundaries
{
    private enum CharKind
    {
        Space,
        Word,
        Punctuation,
    }

    public static bool IsBoundary(TextSnapshot text, int offset) =>
        offset == 0 || offset == text.Length || (offset > 0 && offset < text.Length && ClusterBefore(text, offset).End == offset);

    /// <summary><paramref name="offset"/> clamped into the text and, when it falls inside a cluster, moved back to the cluster's start.</summary>
    public static int Snap(TextSnapshot text, int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        if (offset == 0 || offset == text.Length)
        {
            return offset;
        }

        var cluster = ClusterBefore(text, offset);
        return cluster.End == offset ? offset : cluster.Start;
    }

    /// <summary>The first boundary after <paramref name="offset"/> (the text length at the end).</summary>
    public static int Next(TextSnapshot text, int offset) =>
        offset >= text.Length ? text.Length : ClusterBefore(text, Math.Max(offset, 0) + 1).End;

    /// <summary>The last boundary before <paramref name="offset"/> (0 at the start).</summary>
    public static int Previous(TextSnapshot text, int offset) =>
        offset <= 0 ? 0 : ClusterBefore(text, Math.Min(offset, text.Length)).Start;

    public static int LineStart(TextSnapshot text, int offset) => text.GetLineStart(text.GetLineIndex(offset));

    /// <summary>The end of the line's text, in front of its terminator.</summary>
    public static int LineEnd(TextSnapshot text, int offset)
    {
        var line = text.GetLine(text.GetLineIndex(offset));
        return line.Start + line.Length;
    }

    /// <summary>
    /// The end of the next word: skips blanks, then one run of word characters or of punctuation. At the end of a
    /// line it steps over the line terminator instead.
    /// </summary>
    public static int NextWord(TextSnapshot text, int offset)
    {
        if (offset >= text.Length)
        {
            return text.Length;
        }

        var line = text.GetLine(text.GetLineIndex(offset));
        var end = line.Start + line.Length;
        if (offset >= end)
        {
            return end + line.BreakLength;
        }

        var position = offset;
        var kind = KindAt(text, position, end, out var size);
        while (kind == CharKind.Space && (position += size) < end)
        {
            kind = KindAt(text, position, end, out size);
        }

        var run = kind;
        while (position < end && kind == run)
        {
            position += size;
            if (position < end)
            {
                kind = KindAt(text, position, end, out size);
            }
        }

        // A run may stop inside a cluster (a symbol followed by a joiner): finish the cluster.
        var snapped = Snap(text, position);
        return snapped == position ? position : Next(text, snapped);
    }

    /// <summary>
    /// The start of the previous word: skips blanks backwards, then one run of word characters or of punctuation.
    /// At the start of a line it steps back over the previous line's terminator instead.
    /// </summary>
    public static int PreviousWord(TextSnapshot text, int offset)
    {
        if (offset <= 0)
        {
            return 0;
        }

        var start = LineStart(text, offset);
        if (offset <= start)
        {
            return LineEnd(text, start - 1);
        }

        var position = offset;
        var kind = KindBefore(text, position, start, out var size);
        while (kind == CharKind.Space && (position -= size) > start)
        {
            kind = KindBefore(text, position, start, out size);
        }

        var run = kind;
        while (position > start && kind == run)
        {
            position -= size;
            if (position > start)
            {
                kind = KindBefore(text, position, start, out size);
            }
        }

        return Snap(text, position);
    }

    /// <summary>
    /// The visual column of <paramref name="offset"/> in the line starting at <paramref name="lineStart"/>: one
    /// per cluster, tabs advance to the next multiple of <paramref name="tabWidth"/>.
    /// </summary>
    public static int Column(TextSnapshot text, int lineStart, int offset, int tabWidth)
    {
        var column = 0;
        for (var position = lineStart; position < offset; position = ClusterEnd(text, position))
        {
            column += text[position] == '\t' ? tabWidth - (column % tabWidth) : 1;
        }

        return column;
    }

    /// <summary>The last boundary in <paramref name="line"/> whose visual column does not exceed <paramref name="column"/>.</summary>
    public static int OffsetAtColumn(TextSnapshot text, int line, int column, int tabWidth)
    {
        var (start, length, _) = text.GetLine(line);
        var end = start + length;
        var position = start;
        for (var current = 0; position < end; position = ClusterEnd(text, position))
        {
            current += text[position] == '\t' ? tabWidth - (current % tabWidth) : 1;
            if (current > column)
            {
                break;
            }
        }

        return position;
    }

    /// <summary>The cluster that holds the code unit in front of <paramref name="offset"/> (0 &lt; offset ≤ length).</summary>
    private static (int Start, int End) ClusterBefore(TextSnapshot text, int offset)
    {
        // Clusters cannot be found backwards. Walk back to a position that is a boundary for certain, then segment forwards.
        var start = offset - 1;
        while (start > 0 && !IsCertainBoundary(text[start - 1], text[start]))
        {
            start--;
        }

        while (true)
        {
            var end = ClusterEnd(text, start);
            if (end >= offset)
            {
                return (start, end);
            }

            start = end;
        }
    }

    /// <summary>The end of the cluster starting at the boundary <paramref name="start"/> (start &lt; length).</summary>
    private static int ClusterEnd(TextSnapshot text, int start)
    {
        var remaining = text.Length - start;
        if (remaining == 1 || IsCertainBoundary(text[start], text[start + 1]))
        {
            return start + 1;
        }

        // Measure in a window, widening while the cluster fills it (long combining or joiner sequences).
        for (var window = 32; ; window *= 4)
        {
            var count = Math.Min(window, remaining);
            if (count < remaining && char.IsHighSurrogate(text[start + count - 1]))
            {
                count++; // never cut the window inside a surrogate pair: its halves alone would look like a boundary
            }

            var size = MeasureCluster(text, start, count);
            if (size < count || count == remaining)
            {
                return start + size;
            }
        }
    }

    private static int MeasureCluster(TextSnapshot text, int start, int count)
    {
        char[]? rented = null;
        Span<char> window = count <= 128 ? stackalloc char[count] : (rented = ArrayPool<char>.Shared.Rent(count)).AsSpan(0, count);
        try
        {
            text.CopyTo(start, window);
            return StringInfo.GetNextTextElementLength(window);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// True where a cluster boundary is certain from the two neighbouring code units alone: next to a CR or LF
    /// (except inside CR LF), and between any two ASCII code units, since ASCII holds no combining, joining or
    /// prepending characters.
    /// </summary>
    private static bool IsCertainBoundary(char before, char after)
    {
        if (before == '\r' && after == '\n')
        {
            return false;
        }

        return before is '\r' or '\n' || after is '\r' or '\n' || (before < 0x80 && after < 0x80);
    }

    private static CharKind KindAt(TextSnapshot text, int offset, int end, out int size)
    {
        var first = text[offset];
        if (char.IsHighSurrogate(first) && offset + 1 < end && text[offset + 1] is var second && char.IsLowSurrogate(second))
        {
            size = 2;
            return Kind(new Rune(first, second));
        }

        size = 1;
        return Rune.TryCreate(first, out var rune) ? Kind(rune) : CharKind.Punctuation;
    }

    private static CharKind KindBefore(TextSnapshot text, int offset, int start, out int size)
    {
        var last = text[offset - 1];
        if (char.IsLowSurrogate(last) && offset - 2 >= start && text[offset - 2] is var first && char.IsHighSurrogate(first))
        {
            size = 2;
            return Kind(new Rune(first, last));
        }

        size = 1;
        return Rune.TryCreate(last, out var rune) ? Kind(rune) : CharKind.Punctuation;
    }

    /// <summary>Letters, digits, underscore and the marks and joiners that attach to them form words; everything else that is not blank is punctuation.</summary>
    private static CharKind Kind(Rune rune)
    {
        if (Rune.IsWhiteSpace(rune))
        {
            return CharKind.Space;
        }

        var attachesToWords = Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.ConnectorPunctuation or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.EnclosingMark or UnicodeCategory.Format;
        return Rune.IsLetterOrDigit(rune) || attachesToWords ? CharKind.Word : CharKind.Punctuation;
    }
}
