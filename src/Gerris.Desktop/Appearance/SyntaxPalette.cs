using Avalonia.Media;
using Avalonia.Media.Immutable;
using Gerris.Languages.Highlighting;

namespace Gerris.Desktop.Appearance;

/// <summary>
/// The brush of every <see cref="HighlightCategory"/> in one theme, with the user's overrides applied. Immutable and
/// built once per theme or settings change; a lookup is an array read, so painting a span allocates nothing.
/// </summary>
public sealed class SyntaxPalette
{
    private readonly IBrush[] _brushes;

    private SyntaxPalette(IBrush[] brushes, bool isDark)
    {
        _brushes = brushes;
        IsDark = isDark;
    }

    /// <summary>True for the dark theme's colors.</summary>
    public bool IsDark { get; }

    /// <summary>
    /// The palette for one theme. <paramref name="overrides"/> maps category names (ignoring case) to <c>#RRGGBB</c>;
    /// names that are not a category are ignored, and so are colors that do not parse (settings validation has
    /// already rejected them).
    /// </summary>
    public static SyntaxPalette Create(bool isDark, IReadOnlyDictionary<string, string>? overrides = null)
    {
        var brushes = new IBrush[CategoryCount];
        foreach (var category in Enum.GetValues<HighlightCategory>())
        {
            brushes[(int)category] = Brush(DefaultHex(category, isDark));
        }

        if (overrides is not null)
        {
            foreach (var (name, hex) in overrides)
            {
                if (TryParseCategory(name, out var category) && Color.TryParse(hex, out var color))
                {
                    brushes[(int)category] = new ImmutableSolidColorBrush(color);
                }
            }
        }

        return new SyntaxPalette(brushes, isDark);
    }

    /// <summary>The brush that paints text of <paramref name="category"/>.</summary>
    public IBrush BrushOf(HighlightCategory category) => _brushes[(int)category];

    /// <summary>Parses a category name as written in settings (ignoring case); false for names that are not categories.</summary>
    public static bool TryParseCategory(string name, out HighlightCategory category)
    {
        foreach (var candidate in Enum.GetValues<HighlightCategory>())
        {
            if (string.Equals(candidate.ToString(), name, StringComparison.OrdinalIgnoreCase))
            {
                category = candidate;
                return true;
            }
        }

        category = default;
        return false;
    }

    private static readonly int CategoryCount = Enum.GetValues<HighlightCategory>().Length;

    private static IBrush Brush(string hex) => new ImmutableSolidColorBrush(Color.Parse(hex));

    // The default colors, one arm per category and theme. A category added to the enum without an arm throws in
    // Create (every category is visited there), so the palette tests catch it.
    private static string DefaultHex(HighlightCategory category, bool isDark) => (category, isDark) switch
    {
        (HighlightCategory.Plain, false) => "#1E1E1E",
        (HighlightCategory.Plain, true) => "#D4D4D4",
        (HighlightCategory.Comment, false) => "#008000",
        (HighlightCategory.Comment, true) => "#6A9955",
        (HighlightCategory.Keyword, false) => "#0000FF",
        (HighlightCategory.Keyword, true) => "#569CD6",
        (HighlightCategory.String, false) => "#A31515",
        (HighlightCategory.String, true) => "#CE9178",
        (HighlightCategory.Escape, false) => "#EE0000",
        (HighlightCategory.Escape, true) => "#D7BA7D",
        (HighlightCategory.Number, false) => "#098658",
        (HighlightCategory.Number, true) => "#B5CEA8",
        (HighlightCategory.Constant, false) => "#0000FF",
        (HighlightCategory.Constant, true) => "#4FC1FF",
        (HighlightCategory.Type, false) => "#267F99",
        (HighlightCategory.Type, true) => "#4EC9B0",
        (HighlightCategory.Function, false) => "#795E26",
        (HighlightCategory.Function, true) => "#DCDCAA",
        (HighlightCategory.Variable, false) => "#001080",
        (HighlightCategory.Variable, true) => "#9CDCFE",
        (HighlightCategory.Property, false) => "#001080",
        (HighlightCategory.Property, true) => "#9CDCFE",
        (HighlightCategory.Operator, false) => "#000000",
        (HighlightCategory.Operator, true) => "#D4D4D4",
        (HighlightCategory.Punctuation, false) => "#000000",
        (HighlightCategory.Punctuation, true) => "#D4D4D4",
        (HighlightCategory.Tag, false) => "#800000",
        (HighlightCategory.Tag, true) => "#569CD6",
        (HighlightCategory.Attribute, false) => "#E50000",
        (HighlightCategory.Attribute, true) => "#9CDCFE",
        (HighlightCategory.Heading, false) => "#0070C1",
        (HighlightCategory.Heading, true) => "#569CD6",
        (HighlightCategory.Emphasis, false) => "#3B6E9B",
        (HighlightCategory.Emphasis, true) => "#C9A0DC",
        (HighlightCategory.Strong, false) => "#000080",
        (HighlightCategory.Strong, true) => "#569CD6",
        (HighlightCategory.Link, false) => "#0451A5",
        (HighlightCategory.Link, true) => "#3794FF",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "not a highlight category"),
    };
}
