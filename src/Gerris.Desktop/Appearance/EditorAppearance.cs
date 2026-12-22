using Avalonia.Media;
using Gerris.Core.Settings;
using Gerris.Languages.Highlighting;

namespace Gerris.Desktop.Appearance;

/// <summary>
/// What the editor shows for one set of settings, the system theme and the installed font families. Pure: no control
/// is touched, so the resolution rules are tested without a window.
/// </summary>
public sealed record EditorAppearance(string FontFamily, double FontSize, SyntaxPalette Palette, Color Background)
{
    /// <summary>Shown when no requested font is installed: the platform's monospace faces, then the generic family.</summary>
    public const string BuiltInFontFamily = "Menlo, Cascadia Mono, Consolas, monospace";

    /// <summary>The surface the editor and the shell chrome share in one theme; the dark one is not black.</summary>
    public static Color SurfaceFor(bool isDark) => isDark ? Color.FromRgb(0x1E, 0x1E, 0x1E) : Color.FromRgb(0xFF, 0xFF, 0xFF);

    /// <summary>The text color: the palette's uncategorised text.</summary>
    public IBrush Foreground => Palette.BrushOf(HighlightCategory.Plain);

    /// <summary>
    /// Resolves <paramref name="settings"/>. <c>System</c> follows <paramref name="systemIsDark"/>; the font is the first
    /// name of the requested list that is installed, or the built-in monospace faces when none is.
    /// </summary>
    public static EditorAppearance Resolve(EditorSettings settings, bool systemIsDark, IEnumerable<string> installedFonts)
    {
        var isDark = settings.Theme switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => systemIsDark,
        };
        return new EditorAppearance(
            ResolveFontFamily(settings.FontFamily, installedFonts),
            settings.FontSize,
            SyntaxPalette.Create(isDark, settings.SyntaxColors),
            SurfaceFor(isDark));
    }

    /// <summary>
    /// The first name in <paramref name="requested"/> (a comma-separated list) that is in <paramref name="installed"/>,
    /// spelled as the system spells it; <see cref="BuiltInFontFamily"/> when none is installed or none was requested.
    /// </summary>
    public static string ResolveFontFamily(string? requested, IEnumerable<string> installed)
    {
        if (requested is null)
        {
            return BuiltInFontFamily;
        }

        var names = new HashSet<string>(installed, StringComparer.OrdinalIgnoreCase);
        foreach (var part in requested.Split(','))
        {
            if (names.TryGetValue(part.Trim(), out var actual))
            {
                return actual;
            }
        }

        return BuiltInFontFamily;
    }
}
