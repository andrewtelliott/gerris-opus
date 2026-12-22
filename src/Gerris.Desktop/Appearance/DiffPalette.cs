using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace Gerris.Desktop.Appearance;

/// <summary>The roles the diff and error text use; each has one colour per theme.</summary>
public enum DiffRole
{
    Added,
    Removed,
    HunkHeader,
    Error,
}

/// <summary>
/// Diff and error text colours for the Desktop. Each role meets 4.5:1 against <see cref="EditorAppearance.SurfaceFor"/>
/// in its theme; the contrast test enforces it.
/// </summary>
public static class DiffPalette
{
    private static readonly IBrush[] LightBrushes = Brushes(0x116329, 0xCF222E, 0x0550AE, 0xCF222E);
    private static readonly IBrush[] DarkBrushes = Brushes(0x3FB950, 0xF85149, 0x58A6FF, 0xF85149);

    /// <summary>The brush for <paramref name="role"/> in <paramref name="variant"/>; anything but Dark uses the light palette.</summary>
    public static IBrush BrushOf(DiffRole role, ThemeVariant variant) =>
        (variant == ThemeVariant.Dark ? DarkBrushes : LightBrushes)[(int)role];

    private static IBrush[] Brushes(uint added, uint removed, uint hunk, uint error) =>
        new[] { added, removed, hunk, error }
            .Select(hex => (IBrush)new ImmutableSolidColorBrush(Color.FromRgb((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex)))
            .ToArray();
}
