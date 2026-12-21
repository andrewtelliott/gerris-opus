using Avalonia.Media;
using Gerris.Tools.Terminals;

namespace Gerris.Desktop.Terminals;

/// <summary>Colors of the terminal theme: the default foreground and background and the xterm 256-color table.</summary>
internal static class TerminalPalette
{
    public static readonly Color Foreground = Color.FromRgb(0xD4, 0xD4, 0xD4);
    public static readonly Color Background = Color.FromRgb(0x1E, 0x1E, 0x1E);

    private static readonly Color[] Table = BuildTable();

    /// <summary>The color a cell color stands for; <paramref name="fallback"/> for the theme default.</summary>
    public static Color Resolve(TerminalColor color, Color fallback) => color.Kind switch
    {
        TerminalColorKind.Palette => Table[color.Value & 0xFF],
        TerminalColorKind.Rgb => Color.FromRgb((byte)(color.Value >> 16), (byte)(color.Value >> 8), (byte)color.Value),
        _ => fallback,
    };

    /// <summary>The xterm table: the 16 ANSI colors, the 6×6×6 color cube, then 24 grays.</summary>
    private static Color[] BuildTable()
    {
        ReadOnlySpan<uint> ansi =
        [
            0x000000, 0xCD0000, 0x00CD00, 0xCDCD00, 0x0000EE, 0xCD00CD, 0x00CDCD, 0xE5E5E5,
            0x7F7F7F, 0xFF0000, 0x00FF00, 0xFFFF00, 0x5C5CFF, 0xFF00FF, 0x00FFFF, 0xFFFFFF,
        ];
        var table = new Color[256];
        for (var index = 0; index < 16; index++)
        {
            table[index] = Color.FromRgb((byte)(ansi[index] >> 16), (byte)(ansi[index] >> 8), (byte)ansi[index]);
        }

        for (var index = 16; index < 232; index++)
        {
            var cube = index - 16;
            table[index] = Color.FromRgb(CubeLevel(cube / 36), CubeLevel(cube / 6 % 6), CubeLevel(cube % 6));
        }

        for (var index = 232; index < 256; index++)
        {
            var gray = (byte)(8 + ((index - 232) * 10));
            table[index] = Color.FromRgb(gray, gray, gray);
        }

        return table;
    }

    private static byte CubeLevel(int step) => step == 0 ? (byte)0 : (byte)(55 + (step * 40));
}
