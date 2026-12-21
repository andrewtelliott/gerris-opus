using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Core.Settings;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Settings;

/// <summary>G-276: settings reads and writes for remote callers, with secret-named entries omitted and refused.</summary>
[TestClass]
public sealed class SettingsEditorTests
{
    [TestMethod]
    public void Visible_StoredSecretNamedEntry_IsOmitted()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("settings.json", """{"theme":"dark","apiToken":"abc123secret"}""");
        var store = new SettingsStore(workspace.PathOf("settings.json"));

        var visible = SettingsEditor.Visible(store);

        Assert.IsTrue(visible.ContainsKey("theme"));
        Assert.IsFalse(visible.ContainsKey("apiToken"));
    }

    [TestMethod]
    public void Get_SecretName_ReturnsNotFound()
    {
        using var workspace = TempWorkspace.Create();
        var store = new SettingsStore(workspace.PathOf("settings.json"));

        var result = SettingsEditor.Get(store, "apiToken");

        Assert.AreEqual(ErrorCodes.NotFound, result.Error!.Code);
    }

    [TestMethod]
    public void Set_SecretName_IsRefusedAndWritesNothing()
    {
        using var workspace = TempWorkspace.Create();
        var store = new SettingsStore(workspace.PathOf("settings.json"));

        var result = SettingsEditor.Set(store, "apiToken", JsonSerializer.SerializeToElement("x"));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.IsFalse(File.Exists(store.FilePath));
    }

    [TestMethod]
    public void Set_InvalidValue_LeavesFileUnchanged()
    {
        using var workspace = TempWorkspace.Create();
        var store = new SettingsStore(workspace.PathOf("settings.json"));
        Assert.IsTrue(SettingsEditor.Set(store, "theme", JsonSerializer.SerializeToElement("dark")).IsSuccess);
        var before = File.ReadAllText(store.FilePath);

        var result = SettingsEditor.Set(store, "fontSize", JsonSerializer.SerializeToElement(1));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual(before, File.ReadAllText(store.FilePath));
    }

    [TestMethod]
    public void Set_UnknownName_IsRefusedAndWritesNothing()
    {
        using var workspace = TempWorkspace.Create();
        var store = new SettingsStore(workspace.PathOf("settings.json"));

        var result = SettingsEditor.Set(store, "fontSizes", JsonSerializer.SerializeToElement(12));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, "'fontSizes'");
        Assert.IsFalse(File.Exists(store.FilePath));
    }

    [TestMethod]
    public void Set_ExtraFieldAlreadyInFile_IsRefusedAndFileUnchanged()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("settings.json", """{"theme":"dark","session":{"activeFile":"a.cs"}}""");
        var store = new SettingsStore(workspace.PathOf("settings.json"));
        var before = File.ReadAllText(store.FilePath);

        var result = SettingsEditor.Set(store, "session", JsonSerializer.SerializeToElement("x"));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual(before, File.ReadAllText(store.FilePath));
    }

    [TestMethod]
    public void Set_ValidValue_IsReadBackByStore()
    {
        using var workspace = TempWorkspace.Create();
        var store = new SettingsStore(workspace.PathOf("settings.json"));

        var result = SettingsEditor.Set(store, "theme", JsonSerializer.SerializeToElement("dark"));

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(ThemePreference.Dark, store.Load().Settings.Theme);
    }
}
