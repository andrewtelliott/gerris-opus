using System.Collections.Immutable;
using Avalonia.Media;
using Gerris.Core.Settings;
using Gerris.Desktop.Appearance;
using Gerris.Languages.Highlighting;

namespace Gerris.Desktop.Tests;

/// <summary>G-084, G-085, G-086: font family and size resolution, and the light and dark palettes with user overrides.</summary>
[TestClass]
public sealed class EditorAppearanceTests
{
    [TestMethod]
    public void ResolveFontFamily_FirstInstalledNameInList_Wins()
    {
        var resolved = EditorAppearance.ResolveFontFamily("Missing Mono, Fira Code, JetBrains Mono", ["JetBrains Mono", "Fira Code"]);

        Assert.AreEqual("Fira Code", resolved);
    }

    [TestMethod]
    public void ResolveFontFamily_NameDifferingInCase_ReturnsTheSystemSpelling()
    {
        Assert.AreEqual("Fira Code", EditorAppearance.ResolveFontFamily("fira code", ["Fira Code"]));
    }

    [TestMethod]
    public void ResolveFontFamily_NoneInstalled_UsesBuiltInMonospaceFaces()
    {
        Assert.AreEqual(EditorAppearance.BuiltInFontFamily, EditorAppearance.ResolveFontFamily("Missing Mono", ["Arial"]));
    }

    [TestMethod]
    public void ResolveFontFamily_NoRequest_UsesBuiltInMonospaceFaces()
    {
        Assert.AreEqual(EditorAppearance.BuiltInFontFamily, EditorAppearance.ResolveFontFamily(null, ["Fira Code"]));
    }

    [TestMethod]
    public void Resolve_SystemTheme_FollowsThePlatformTheme()
    {
        var dark = EditorAppearance.Resolve(EditorSettings.Default, systemIsDark: true, []);
        var light = EditorAppearance.Resolve(EditorSettings.Default, systemIsDark: false, []);

        Assert.IsTrue(dark.Palette.IsDark);
        Assert.IsFalse(light.Palette.IsDark);
    }

    [TestMethod]
    public void Resolve_ExplicitThemeOverridesThePlatformTheme()
    {
        var light = EditorAppearance.Resolve(EditorSettings.Default with { Theme = ThemePreference.Light }, systemIsDark: true, []);
        var dark = EditorAppearance.Resolve(EditorSettings.Default with { Theme = ThemePreference.Dark }, systemIsDark: false, []);

        Assert.IsFalse(light.Palette.IsDark);
        Assert.IsTrue(dark.Palette.IsDark);
    }

    [TestMethod]
    public void Resolve_FontSizeSetting_IsUsedAsIs()
    {
        var appearance = EditorAppearance.Resolve(EditorSettings.Default with { FontSize = 21 }, systemIsDark: false, []);

        Assert.AreEqual(21, appearance.FontSize);
    }

    [TestMethod]
    public void Create_OverrideNamingACategoryInAnyCase_PaintsThatCategory()
    {
        var palette = SyntaxPalette.Create(isDark: false, Overrides(("keyword", "#FF0000")));

        Assert.AreEqual(Color.Parse("#FF0000"), ColorOf(palette.BrushOf(HighlightCategory.Keyword)));
    }

    [TestMethod]
    public void Create_OverrideNamingNoCategory_LeavesEveryCategoryAtItsDefault()
    {
        var defaults = SyntaxPalette.Create(isDark: true);
        var palette = SyntaxPalette.Create(isDark: true, Overrides(("NotACategory", "#FF0000")));

        foreach (var category in Enum.GetValues<HighlightCategory>())
        {
            Assert.AreEqual(ColorOf(defaults.BrushOf(category)), ColorOf(palette.BrushOf(category)), category.ToString());
        }
    }

    [TestMethod]
    public void Create_DefaultPalettes_DifferBetweenThemes()
    {
        var light = SyntaxPalette.Create(isDark: false);
        var dark = SyntaxPalette.Create(isDark: true);

        Assert.AreNotEqual(ColorOf(light.BrushOf(HighlightCategory.Plain)), ColorOf(dark.BrushOf(HighlightCategory.Plain)));
    }

    [TestMethod]
    public void TryParseCategory_NameInAnyCase_ReturnsTheCategory()
    {
        Assert.IsTrue(SyntaxPalette.TryParseCategory("STRING", out var category));
        Assert.AreEqual(HighlightCategory.String, category);
    }

    [TestMethod]
    public void TryParseCategory_UnknownName_ReturnsFalse()
    {
        Assert.IsFalse(SyntaxPalette.TryParseCategory("Sparkle", out _));
    }

    private static ImmutableSortedDictionary<string, string> Overrides(params (string Name, string Hex)[] entries)
    {
        var builder = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, hex) in entries)
        {
            builder[name] = hex;
        }

        return builder.ToImmutable();
    }

    private static Color ColorOf(IBrush brush) => ((ISolidColorBrush)brush).Color;
}
