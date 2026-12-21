using Avalonia.Input;
using Gerris.Desktop.Commands;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Tests;

/// <summary>G-087: shortcuts map a key and exact modifiers to one command; the command key is injected per platform.</summary>
[TestClass]
public sealed class ShortcutMapTests
{
    [TestMethod]
    public void Defaults_OnMacCommandKey_MapCommandAndShiftToTheShellCommands()
    {
        var map = ShortcutMap.Defaults(KeyModifiers.Meta);

        Assert.AreEqual(ShellWindow.ToggleExplorerCommand, map.CommandFor(Key.B, KeyModifiers.Meta));
        Assert.AreEqual(ShellWindow.ToggleBottomPanelCommand, map.CommandFor(Key.J, KeyModifiers.Meta));
        Assert.AreEqual(ShellWindow.CommandPaletteCommand, map.CommandFor(Key.P, KeyModifiers.Meta | KeyModifiers.Shift));
        Assert.IsNull(map.CommandFor(Key.B, KeyModifiers.Control), "Control is not the command key on macOS");
        Assert.AreEqual(ShellWindow.QuickOpenCommand, map.CommandFor(Key.P, KeyModifiers.Meta), "Command+P opens the quick file picker");
        Assert.IsNull(map.CommandFor(Key.B, KeyModifiers.None), "a plain letter is never a shortcut");
    }

    [TestMethod]
    public void Defaults_FolderAndSearchGestures_MapToTheirCommands()
    {
        var mac = ShortcutMap.Defaults(KeyModifiers.Meta);
        Assert.AreEqual(ShellWindow.OpenFolderCommand, mac.CommandFor(Key.O, KeyModifiers.Meta | KeyModifiers.Shift));
        Assert.AreEqual(ShellWindow.NewFileCommand, mac.CommandFor(Key.N, KeyModifiers.Meta));
        Assert.AreEqual(ShellWindow.FindCommand, mac.CommandFor(Key.F, KeyModifiers.Meta));
        Assert.AreEqual(ShellWindow.ReplaceCommand, mac.CommandFor(Key.F, KeyModifiers.Meta | KeyModifiers.Alt));
        Assert.IsNull(mac.CommandFor(Key.H, KeyModifiers.Meta), "Command+H is not Replace on macOS");

        var windows = ShortcutMap.Defaults(KeyModifiers.Control);
        Assert.AreEqual(ShellWindow.OpenFolderCommand, windows.CommandFor(Key.O, KeyModifiers.Control | KeyModifiers.Shift));
        Assert.AreEqual(ShellWindow.ReplaceCommand, windows.CommandFor(Key.H, KeyModifiers.Control));
    }

    [TestMethod]
    public void Defaults_OnWindowsControlKey_MapCommandAndShiftToTheShellCommands()
    {
        var map = ShortcutMap.Defaults(KeyModifiers.Control);

        Assert.AreEqual(ShellWindow.ToggleExplorerCommand, map.CommandFor(Key.B, KeyModifiers.Control));
        Assert.AreEqual(ShellWindow.ToggleBottomPanelCommand, map.CommandFor(Key.J, KeyModifiers.Control));
        Assert.AreEqual(ShellWindow.CommandPaletteCommand, map.CommandFor(Key.P, KeyModifiers.Control | KeyModifiers.Shift));
        Assert.IsNull(map.CommandFor(Key.B, KeyModifiers.Meta), "Meta is not the command key off macOS");
        Assert.IsNull(map.CommandFor(Key.B, KeyModifiers.Control | KeyModifiers.Shift), "extra modifiers do not match");
    }

    [TestMethod]
    public void Defaults_Bindings_HaveNoConflicts()
    {
        Assert.AreEqual(0, ShortcutMap.Defaults(KeyModifiers.Meta).Conflicts.Count);
        Assert.AreEqual(0, ShortcutMap.Defaults(KeyModifiers.Control).Conflicts.Count);
    }

    [TestMethod]
    public void Bind_SecondCommandOnSameGesture_IsReportedAndFirstBindingStays()
    {
        var map = new ShortcutMap();
        map.Bind(Key.K, KeyModifiers.Control, "test.first");
        map.Bind(Key.K, KeyModifiers.Control, "test.second");

        Assert.AreEqual("test.first", map.CommandFor(Key.K, KeyModifiers.Control));
        Assert.AreEqual(1, map.Conflicts.Count);
        StringAssert.Contains(map.Conflicts[0], "test.first");
        StringAssert.Contains(map.Conflicts[0], "test.second");
    }

    [TestMethod]
    public void GestureFor_CommandWithShortcut_ReturnsItsKeyAndModifiers()
    {
        var gesture = ShortcutMap.Defaults(KeyModifiers.Meta).GestureFor(ShellWindow.CommandPaletteCommand);

        Assert.IsNotNull(gesture);
        Assert.AreEqual(Key.P, gesture.Key);
        Assert.AreEqual(KeyModifiers.Meta | KeyModifiers.Shift, gesture.KeyModifiers);
    }

    [TestMethod]
    public void GestureFor_CommandWithoutShortcut_IsNull()
    {
        Assert.IsNull(ShortcutMap.Defaults(KeyModifiers.Meta).GestureFor("test.unbound"));
    }
}
