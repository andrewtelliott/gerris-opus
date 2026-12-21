using Gerris.Core.Text;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Highlighting;

/// <summary>
/// Turns grammar captures into non-overlapping highlight spans (G-106) and maps capture names to palette categories.
/// Where captures overlap, the winner is the one with the later query pattern, then the narrower capture, then the
/// later capture. The result depends only on the captures, so the same input always yields the same spans.
/// </summary>
internal static class HighlightResolver
{
    private static readonly Dictionary<string, HighlightCategory> Categories = new(StringComparer.Ordinal)
    {
        ["comment"] = HighlightCategory.Comment,
        ["keyword"] = HighlightCategory.Keyword,
        ["string"] = HighlightCategory.String,
        ["string.escape"] = HighlightCategory.Escape,
        ["number"] = HighlightCategory.Number,
        ["constant"] = HighlightCategory.Constant,
        ["type"] = HighlightCategory.Type,
        ["function"] = HighlightCategory.Function,
        ["variable"] = HighlightCategory.Variable,
        ["property"] = HighlightCategory.Property,
        ["operator"] = HighlightCategory.Operator,
        ["punctuation"] = HighlightCategory.Punctuation,
        ["tag"] = HighlightCategory.Tag,
        ["attribute"] = HighlightCategory.Attribute,
        ["markup.heading"] = HighlightCategory.Heading,
        ["markup.bold"] = HighlightCategory.Strong,
        ["markup.italic"] = HighlightCategory.Emphasis,
        ["markup.link"] = HighlightCategory.Link,
    };

    /// <summary>
    /// Category for a capture name: the exact name, else its nearest dotted prefix (so <c>variable.builtin</c> is
    /// <see cref="HighlightCategory.Variable"/>). Returns <see cref="HighlightCategory.Plain"/> for unknown names.
    /// </summary>
    public static HighlightCategory Category(string capture)
    {
        var name = capture;
        while (true)
        {
            if (Categories.TryGetValue(name, out var category))
            {
                return category;
            }

            var dot = name.LastIndexOf('.');
            if (dot < 0)
            {
                return HighlightCategory.Plain;
            }

            name = name[..dot];
        }
    }

    /// <summary>Resolves captures into sorted, non-overlapping spans clipped to <paramref name="clip"/>, merging adjacent equal categories.</summary>
    public static IReadOnlyList<DocumentHighlightSpan> Resolve(IReadOnlyList<SyntaxCapture> captures, TextRange clip)
    {
        var items = new List<Candidate>(captures.Count);
        for (var i = 0; i < captures.Count; i++)
        {
            var capture = captures[i];
            var category = Category(capture.Name);
            var start = Math.Max(capture.Range.Start, clip.Start);
            var end = Math.Min(capture.Range.End, clip.End);
            if (category == HighlightCategory.Plain || start >= end)
            {
                continue;
            }

            items.Add(new Candidate(start, end, category, capture.PatternIndex, capture.Range.Length, i));
        }

        // Ascending rank: index in this list is the rank, and a higher index wins an overlap.
        items.Sort(static (a, b) =>
        {
            var byPattern = a.Pattern.CompareTo(b.Pattern);
            if (byPattern != 0)
            {
                return byPattern;
            }

            var byLength = b.Length.CompareTo(a.Length);
            return byLength != 0 ? byLength : a.Order.CompareTo(b.Order);
        });

        var byStart = new int[items.Count];
        for (var i = 0; i < byStart.Length; i++)
        {
            byStart[i] = i;
        }

        Array.Sort(byStart, (a, b) => items[a].Start.CompareTo(items[b].Start));

        var bounds = new int[items.Count * 2];
        for (var i = 0; i < items.Count; i++)
        {
            bounds[2 * i] = items[i].Start;
            bounds[(2 * i) + 1] = items[i].End;
        }

        Array.Sort(bounds);

        var spans = new List<DocumentHighlightSpan>();
        var active = new PriorityQueue<int, int>();
        var next = 0;
        for (var b = 0; b + 1 < bounds.Length; b++)
        {
            var from = bounds[b];
            var to = bounds[b + 1];
            if (from == to)
            {
                continue;
            }

            while (next < byStart.Length && items[byStart[next]].Start <= from)
            {
                active.Enqueue(byStart[next], -byStart[next]);
                next++;
            }

            while (active.TryPeek(out var top, out _) && items[top].End <= from)
            {
                active.Dequeue();
            }

            if (active.Count == 0)
            {
                continue;
            }

            Append(spans, from, to - from, items[active.Peek()].Category);
        }

        return spans;
    }

    private static void Append(List<DocumentHighlightSpan> spans, int start, int length, HighlightCategory category)
    {
        if (spans.Count > 0)
        {
            var last = spans[^1];
            if (last.Category == category && last.Start + last.Length == start)
            {
                spans[^1] = last with { Length = last.Length + length };
                return;
            }
        }

        spans.Add(new DocumentHighlightSpan(start, length, category));
    }

    /// <summary>A capture clipped to the query range. <see cref="Length"/> is the unclipped length, used for precedence.</summary>
    private readonly record struct Candidate(int Start, int End, HighlightCategory Category, int Pattern, int Length, int Order);
}
