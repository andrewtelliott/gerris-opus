using System.Collections.Immutable;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Gerris.Core.Settings;
using Gerris.Desktop.Appearance;
using Gerris.Languages.Highlighting;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-084, G-085, G-086: a change is saved through the settings store, then shown in the editor; a refused change changes nothing.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorAppearanceControllerTests
{
    [TestMethod]
    public void SetFontSize_ValidSize_SavesAndShowsInEditor()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var store = new SettingsStore(workspace.PathOf("settings.json"));
            var editor = new EditorHarness("text");
            var controller = Controller(store, EditorSettings.Default);
            controller.Attach(editor.Editor);

            var result = controller.SetFontSize(20);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(20, editor.Editor.TextArea.FontSize);
            Assert.AreEqual(20, store.Load().Settings.FontSize, "the size must be saved before it is shown");
        });
    }

    [TestMethod]
    public void SetFontSize_OutOfRange_RefusedAndEditorAndFileUnchanged()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var store = new SettingsStore(workspace.PathOf("settings.json"));
            var editor = new EditorHarness("text");
            var controller = Controller(store, EditorSettings.Default);
            controller.Attach(editor.Editor);

            var result = controller.SetFontSize(EditorSettings.MaxFontSize + 1);

            Assert.IsFalse(result.IsSuccess);
            Assert.IsFalse(File.Exists(store.FilePath));
            Assert.AreEqual(EditorSettings.DefaultFontSize, controller.Current.FontSize);
            Assert.AreEqual(EditorSettings.DefaultFontSize, editor.Editor.TextArea.FontSize);
        });
    }

    [TestMethod]
    public void SetFontFamily_InstalledName_ShowsItInEditor()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var store = new SettingsStore(workspace.PathOf("settings.json"));
            var editor = new EditorHarness("text");
            var controller = Controller(store, EditorSettings.Default, fonts: ["Fira Code"]);
            controller.Attach(editor.Editor);

            var result = controller.SetFontFamily("fira code");

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("Fira Code", controller.Current.FontFamily);
            Assert.AreEqual("Fira Code", editor.Editor.TextArea.FontFamily.Name);
        });
    }

    [TestMethod]
    public void SetFontFamily_NotInstalled_ResolvesToBuiltInFaces()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var store = new SettingsStore(workspace.PathOf("settings.json"));
            var controller = Controller(store, EditorSettings.Default, fonts: ["Fira Code"]);

            var result = controller.SetFontFamily("Missing Mono");

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("Missing Mono", controller.Settings.FontFamily, "the requested name is kept");
            Assert.AreEqual(EditorAppearance.BuiltInFontFamily, controller.Current.FontFamily);
        });
    }

    [TestMethod]
    public void SetTheme_Dark_SetsApplicationThemeAndEditorPalette()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var store = new SettingsStore(workspace.PathOf("settings.json"));
            var editor = new EditorHarness("text");
            var controller = Controller(store, EditorSettings.Default);
            controller.Attach(editor.Editor);

            var result = controller.SetTheme(ThemePreference.Dark);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
            Assert.IsTrue(controller.Current.Palette.IsDark);
            Assert.AreSame(controller.Current.Palette, editor.Editor.Colorizer.Palette);
        });
    }

    [TestMethod]
    public void SetTheme_System_ReturnsApplicationToPlatformTheme()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var controller = Controller(new SettingsStore(workspace.PathOf("settings.json")), EditorSettings.Default);
            controller.SetTheme(ThemePreference.Dark);

            var result = controller.SetTheme(ThemePreference.System);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(ThemeVariant.Default, Application.Current!.RequestedThemeVariant);
        });
    }

    [TestMethod]
    public void Attach_SavedSettingsWithSyntaxOverride_PaintsOverrideInEditor()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var settings = EditorSettings.Default with
            {
                FontSize = 18,
                SyntaxColors = ImmutableSortedDictionary<string, string>.Empty.Add("Keyword", "#FF0000"),
            };
            var editor = new EditorHarness("text");
            var controller = Controller(new SettingsStore(workspace.PathOf("settings.json")), settings);

            controller.Attach(editor.Editor);

            Assert.AreEqual(18, editor.Editor.TextArea.FontSize);
            Assert.AreEqual(Color.Parse("#FF0000"), ((ISolidColorBrush)editor.Editor.Colorizer.Palette.BrushOf(HighlightCategory.Keyword)).Color);
        });
    }

    [TestMethod]
    public void OnSystemColorValuesChanged_SystemTheme_ReresolvesAndShowsInEditor()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var dark = false;
            var editor = new EditorHarness("text");
            var controller = new EditorAppearanceController(new SettingsStore(workspace.PathOf("settings.json")), new SettingsLoad(EditorSettings.Default, []), () => dark, () => []);
            controller.Attach(editor.Editor);

            dark = true;
            controller.OnSystemColorValuesChanged();

            Assert.IsTrue(controller.Current.Palette.IsDark);
            Assert.AreSame(controller.Current.Palette, editor.Editor.Colorizer.Palette);
        });
    }

    [TestMethod]
    public void OnSystemColorValuesChanged_ExplicitTheme_KeepsIt()
    {
        UiSession.Run(() =>
        {
            using var workspace = TempWorkspace.Create();
            var dark = false;
            var controller = new EditorAppearanceController(new SettingsStore(workspace.PathOf("settings.json")), new SettingsLoad(EditorSettings.Default with { Theme = ThemePreference.Dark }, []), () => dark, () => []);

            dark = false;
            controller.OnSystemColorValuesChanged();

            Assert.IsTrue(controller.Current.Palette.IsDark);
        });
    }

    [TestMethod]
    public void LoadDiagnostics_MalformedFile_ReportsItAndUsesDefaults()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.PathOf("settings.json");
        File.WriteAllText(path, "{ not json");
        var store = new SettingsStore(path);

        var controller = new EditorAppearanceController(store, store.Load(), () => false, () => []);

        Assert.IsNotEmpty(controller.LoadDiagnostics);
        Assert.AreEqual(EditorSettings.Default, controller.Settings);
    }

    private static EditorAppearanceController Controller(SettingsStore store, EditorSettings settings, bool systemIsDark = false, string[]? fonts = null) =>
        new(store, new SettingsLoad(settings, []), () => systemIsDark, () => fonts ?? Array.Empty<string>());
}
