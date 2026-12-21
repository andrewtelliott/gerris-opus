namespace Gerris.Languages.Highlighting;

/// <summary>
/// A highlighted range with absolute document offsets. Unlike <see cref="HighlightSpan"/>, whose <c>Start</c> is
/// relative to its line, this span may cross line breaks. <see cref="DocumentHighlights.SplitByLine"/> converts it
/// into line-relative spans.
/// </summary>
public readonly record struct DocumentHighlightSpan(int Start, int Length, HighlightCategory Category);

/// <summary>Converts document-absolute highlights into the line-relative <see cref="HighlightSpan"/>s the renderers use.</summary>
public static class DocumentHighlights
{
    /// <summary>
    /// Splits <paramref name="spans"/> at line breaks. Lines end at <c>\n</c>; a <c>\r</c> directly before it is part of
    /// the break, so a CRLF line break is never included in a span. Empty pieces are dropped.
    /// </summary>
    /// <param name="text">The document text the offsets refer to.</param>
    /// <param name="spans">Spans sorted by start and non-overlapping, as <see cref="TreeSitterHighlighter"/> returns them.</param>
    /// <returns>Each piece as its zero-based line index and a span relative to that line's start, in document order.</returns>
    public static IReadOnlyList<(int Line, HighlightSpan Span)> SplitByLine(string text, IReadOnlyList<DocumentHighlightSpan> spans)
    {
        var pieces = new List<(int Line, HighlightSpan Span)>();
        var line = 0;
        var lineStart = 0;
        var lineBreak = text.IndexOf('\n');
        foreach (var span in spans)
        {
            var end = span.Start + span.Length;
            while (lineBreak >= 0 && lineBreak < span.Start)
            {
                line++;
                lineStart = lineBreak + 1;
                lineBreak = text.IndexOf('\n', lineStart);
            }

            var from = span.Start;
            while (true)
            {
                var to = Math.Min(end, ContentEnd(text, lineStart, lineBreak));
                if (to > from)
                {
                    pieces.Add((line, new HighlightSpan(from - lineStart, to - from, span.Category)));
                }

                if (lineBreak < 0 || end <= lineBreak)
                {
                    break;
                }

                line++;
                lineStart = lineBreak + 1;
                lineBreak = text.IndexOf('\n', lineStart);
                from = lineStart;
            }
        }

        return pieces;
    }

    private static int ContentEnd(string text, int lineStart, int lineBreak)
    {
        if (lineBreak < 0)
        {
            return text.Length;
        }

        return lineBreak > lineStart && text[lineBreak - 1] == '\r' ? lineBreak - 1 : lineBreak;
    }
}
