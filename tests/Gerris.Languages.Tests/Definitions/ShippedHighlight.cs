using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>Colors shipped languages line by line the way the editor does, so tests assert the real spans.</summary>
internal static class ShippedHighlight
{
    public static readonly LanguageRegistry Registry = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);

    private static readonly FallbackHighlighter Highlighter = new(new GrammarStore());

    public static HighlightSelection Select(string languageId) => Highlighter.Select(Registry, languageId);

    /// <summary>Colors the lines in order, carrying the grammar state from one line to the next; returns each line's spans.</summary>
    public static List<List<HighlightSpan>> Lines(HighlightSelection selection, params string[] lines)
    {
        FallbackLineState? state = null;
        var result = new List<List<HighlightSpan>>(lines.Length);
        foreach (var line in lines)
        {
            var spans = new List<HighlightSpan>();
            var previous = state;
            state = Highlighter.TokenizeLine(selection, line.AsMemory(), state, spans, out var complete);
            if (!complete)
            {
                // The time limit cut the line off (loaded machine); a retry runs with the grammar already compiled.
                state = Highlighter.TokenizeLine(selection, line.AsMemory(), previous, spans, out complete);
            }

            Assert.IsTrue(complete, $"Tokenizing '{line}' was cut off by the time limit twice.");
            result.Add(spans);
        }

        return result;
    }

    /// <summary>Asserts that <paramref name="text"/> in <paramref name="line"/> lies inside one span of <paramref name="category"/>.</summary>
    public static void AssertColored(string line, IReadOnlyList<HighlightSpan> spans, string text, HighlightCategory category)
    {
        var start = line.IndexOf(text, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, $"'{text}' is not in '{line}'.");
        Assert.IsTrue(
            spans.Any(span => span.Category == category && span.Start <= start && start + text.Length <= span.Start + span.Length),
            $"'{text}' in '{line}' is not {category}; spans: {string.Join(", ", spans)}");
    }
}
