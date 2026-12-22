using Avalonia.Media;
using Avalonia.Styling;
using Gerris.Desktop.Appearance;
using Gerris.Languages.Highlighting;

namespace Gerris.Desktop.Tests;

[TestClass]
public sealed class SyntaxContrastTests
{
    [TestMethod]
    public void Palette_EveryCategory_MeetsContrastAgainstItsSurface()
    {
        var failures = new List<string>();
        foreach (var isDark in new[] { false, true })
        {
            var palette = SyntaxPalette.Create(isDark);
            var surface = EditorAppearance.SurfaceFor(isDark);
            foreach (var category in Enum.GetValues<HighlightCategory>())
            {
                var text = ((ISolidColorBrush)palette.BrushOf(category)).Color;
                var required = category is HighlightCategory.Comment or HighlightCategory.Punctuation ? 3.0 : 4.5;
                var ratio = Contrast(text, surface);
                if (ratio < required)
                {
                    failures.Add($"{(isDark ? "dark" : "light")} {category} {ratio:F2} < {required}");
                }
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
    }

    [TestMethod]
    public void DiffPalette_EveryRole_MeetsContrastAgainstItsSurface()
    {
        var failures = new List<string>();
        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var surface = EditorAppearance.SurfaceFor(variant == ThemeVariant.Dark);
            foreach (var role in Enum.GetValues<DiffRole>())
            {
                var text = ((ISolidColorBrush)DiffPalette.BrushOf(role, variant)).Color;
                var ratio = Contrast(text, surface);
                if (ratio < 4.5)
                {
                    failures.Add($"{variant} {role} {ratio:F2} < 4.5");
                }
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
    }

    /// <summary>WCAG 2.x contrast ratio between two opaque colors.</summary>
    private static double Contrast(Color a, Color b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }
}
