using Avalonia.Media;
using Gerris.Desktop.Terminals;
using Gerris.Tools.Terminals;

namespace Gerris.Desktop.Tests;

[TestClass]
public sealed class TerminalPaletteTests
{
    private static readonly Color Fallback = Color.FromRgb(1, 2, 3);

    [TestMethod]
    public void Resolve_DefaultColor_UsesTheFallback()
    {
        Assert.AreEqual(Fallback, TerminalPalette.Resolve(new TerminalColor(TerminalColorKind.Default, 0), Fallback));
    }

    [TestMethod]
    public void Resolve_TrueColor_UsesItsRgbChannels()
    {
        Assert.AreEqual(Color.FromRgb(0x12, 0x34, 0x56), TerminalPalette.Resolve(new TerminalColor(TerminalColorKind.Rgb, 0x123456), Fallback));
    }

    [TestMethod]
    public void Resolve_PaletteIndex_UsesTheXtermCube()
    {
        Assert.AreEqual(Color.FromRgb(0, 0, 0), TerminalPalette.Resolve(new TerminalColor(TerminalColorKind.Palette, 16), Fallback));
        Assert.AreEqual(Color.FromRgb(255, 0, 0), TerminalPalette.Resolve(new TerminalColor(TerminalColorKind.Palette, 196), Fallback));
        Assert.AreEqual(Color.FromRgb(255, 255, 255), TerminalPalette.Resolve(new TerminalColor(TerminalColorKind.Palette, 231), Fallback));
    }

    [TestMethod]
    public void Resolve_PaletteIndex_UsesTheGreyscaleRamp()
    {
        Assert.AreEqual(Color.FromRgb(8, 8, 8), TerminalPalette.Resolve(new TerminalColor(TerminalColorKind.Palette, 232), Fallback));
        Assert.AreEqual(Color.FromRgb(238, 238, 238), TerminalPalette.Resolve(new TerminalColor(TerminalColorKind.Palette, 255), Fallback));
    }
}
