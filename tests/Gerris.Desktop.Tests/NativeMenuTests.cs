using System.Text.Json;
using Avalonia;
using Avalonia.Input;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Core.Documents;
using Gerris.Desktop.Commands;
using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-297: the native menu is built from the command registry; each command appears once and the command key comes from the platform.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class NativeMenuTests
{
    [TestMethod]
    public void Entries_OnMacCommandKey_GesturesUseMetaAndNotControl()
    {
        var entries = EntriesWithEveryLayoutCommand(KeyModifiers.Meta, macOS: true);

        AssertGesture(entries, ShellWindow.SaveFileCommand, Key.S, KeyModifiers.Meta);
        AssertGesture(entries, ShellWindow.QuitCommand, Key.Q, KeyModifiers.Meta);
        AssertGesture(entries, ShellWindow.CommandPaletteCommand, Key.P, KeyModifiers.Meta | KeyModifiers.Shift);
        // Back and forward are the platform's browser-style gestures on macOS, so only they use Control.
        var controlOnly = entries.Where(entry => entry.Gesture?.KeyModifiers.HasFlag(KeyModifiers.Control) == true).Select(entry => entry.CommandId);
        CollectionAssert.AreEquivalent(new[] { ShellWindow.NavigateBackCommand, ShellWindow.NavigateForwardCommand }, controlOnly.ToList(), "Control is not the command key on macOS");
    }

    [TestMethod]
    public void Entries_OnWindowsControlKey_GesturesUseControlAndNotMeta()
    {
        var entries = EntriesWithEveryLayoutCommand(KeyModifiers.Control, macOS: false);

        AssertGesture(entries, ShellWindow.SaveFileCommand, Key.S, KeyModifiers.Control);
        AssertGesture(entries, ShellWindow.QuitCommand, Key.Q, KeyModifiers.Control);
        AssertGesture(entries, ShellWindow.CommandPaletteCommand, Key.P, KeyModifiers.Control | KeyModifiers.Shift);
        Assert.IsFalse(entries.Any(entry => entry.Gesture?.KeyModifiers.HasFlag(KeyModifiers.Meta) == true), "Meta is not the command key off macOS");
    }

    [TestMethod]
    public void Entries_OnMac_QuitIsOnlyInTheApplicationMenu()
    {
        var entries = EntriesWithEveryLayoutCommand(KeyModifiers.Meta, macOS: true);

        var quit = entries.Where(entry => entry.CommandId == ShellWindow.QuitCommand).ToList();
        Assert.AreEqual(1, quit.Count, "Quit appears once");
        Assert.AreEqual(NativeMenuBuilder.ApplicationMenu, quit[0].Menu);
    }

    [TestMethod]
    public void Entries_OnWindows_QuitIsInFileMenu()
    {
        var entries = EntriesWithEveryLayoutCommand(KeyModifiers.Control, macOS: false);

        var quit = entries.Single(entry => entry.CommandId == ShellWindow.QuitCommand);
        Assert.AreEqual("File", quit.Menu);
    }

    [TestMethod]
    public void Entries_UnregisteredLayoutCommand_IsLeftOut()
    {
        var registry = new CommandRegistry();
        registry.Register(new CommandDescriptor(ShellWindow.SaveFileCommand, "Save File", "File", null, UiOnly: true), NoOp);

        var entries = NativeMenuBuilder.Entries(registry, ShortcutMap.Defaults(KeyModifiers.Meta), macOS: false);

        var entry = entries.Single();
        Assert.AreEqual(ShellWindow.SaveFileCommand, entry.CommandId);
        Assert.AreEqual("Save File", entry.Title, "the title comes from the registered command");
        Assert.AreEqual("File", entry.Menu);
    }

    [TestMethod]
    public void Entries_EveryLayoutCommandRegistered_EachCommandAndGestureAppearsOnce()
    {
        foreach (var macOS in new[] { true, false })
        {
            var entries = EntriesWithEveryLayoutCommand(KeyModifiers.Meta, macOS);

            var expected = NativeMenuBuilder.Layout(macOS).Sum(section => section.Commands.Length);
            Assert.AreEqual(expected, entries.Count);
            Assert.AreEqual(entries.Count, entries.Select(entry => entry.CommandId).Distinct().Count(), "no command appears twice");
            var gestures = entries.Where(entry => entry.Gesture is not null).Select(entry => entry.Gesture!).ToList();
            Assert.AreEqual(gestures.Count, gestures.Select(g => (g.Key, g.KeyModifiers)).Distinct().Count(), "no gesture appears twice");
        }
    }

    [TestMethod]
    public void Entries_NullArguments_Throw()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => NativeMenuBuilder.Entries(null!, ShortcutMap.Defaults(KeyModifiers.Meta), macOS: true));
        Assert.ThrowsExactly<ArgumentNullException>(() => NativeMenuBuilder.Entries(new CommandRegistry(), null!, macOS: true));
    }

    [TestMethod]
    public void ShellMenu_EveryItemResolvesToARegisteredCommandAndNoCommandRepeats()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);

            var expected = NativeMenuBuilder.Layout(OperatingSystem.IsMacOS()).Sum(section => section.Commands.Length);
            Assert.AreEqual(expected, shell.MenuEntries.Count, "every layout command is registered by the shell");
            foreach (var entry in shell.MenuEntries)
            {
                var descriptor = engine.Commands.Find(entry.CommandId);
                Assert.IsNotNull(descriptor, entry.CommandId);
                Assert.AreEqual(descriptor.Title, entry.Title);
            }

            Assert.AreEqual(shell.MenuEntries.Count, shell.MenuEntries.Select(e => e.CommandId).Distinct().Count());
            var gestures = shell.MenuEntries.Where(e => e.Gesture is not null).Select(e => e.Gesture!).ToList();
            Assert.AreEqual(gestures.Count, gestures.Select(g => (g.Key, g.KeyModifiers)).Distinct().Count());
            shell.Close();
        });
    }

    [TestMethod]
    public void ShellMenu_SaveAndCloseTab_EnabledOnlyWithAnActiveTab()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = app.CreateMainWindow(new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);

            Assert.IsFalse(shell.IsMenuEnabled(ShellWindow.SaveFileCommand));
            Assert.IsFalse(shell.IsMenuEnabled(ShellWindow.SaveFileAsCommand));
            Assert.IsFalse(shell.IsMenuEnabled(ShellWindow.CloseTabCommand));
            shell.Tabs.Open("a.txt");
            Assert.IsTrue(shell.IsMenuEnabled(ShellWindow.SaveFileCommand));
            Assert.IsTrue(shell.IsMenuEnabled(ShellWindow.SaveFileAsCommand));
            Assert.IsTrue(shell.IsMenuEnabled(ShellWindow.CloseTabCommand));
            shell.Close();
        });
    }

    [TestMethod]
    public void ShellMenu_SaveAll_EnabledOnlyWhenADocumentIsDirty()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = app.CreateMainWindow(new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);
            var tab = shell.Tabs.Open("a.txt").Value;

            Assert.IsFalse(shell.IsMenuEnabled(ShellWindow.SaveAllCommand), "a clean tab has nothing to save");
            MakeDirty(tab.Document);
            Assert.IsTrue(shell.IsMenuEnabled(ShellWindow.SaveAllCommand));
            shell.Close();
        });
    }

    [TestMethod]
    public void ShellMenu_QuitCommand_WithUnsavedDocumentAndCancel_KeepsWindowOpen()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var dialogs = new FakeShellDialogs();
            var shell = app.CreateMainWindow(dialogs);
            shell.Show();
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);
            MakeDirty(shell.Tabs.Open("a.txt").Value.Document);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Cancel);

            var result = await engine.Commands.InvokeAsync(ShellWindow.QuitCommand, null, CommandContext.Desktop, CancellationToken.None);
            UiSession.Pump();

            Assert.IsTrue(result.IsSuccess);
            Assert.IsTrue(shell.IsVisible, "cancelling the unsaved prompt keeps the window open");
            CollectionAssert.AreEqual(new[] { "close:a.txt" }, dialogs.Asked);
            shell.Close();
        });
    }

    private static ValueTask<OperationResult<JsonElement?>> NoOp(CommandContext context, JsonElement? arguments, CancellationToken cancellationToken) =>
        ValueTask.FromResult(OperationResult<JsonElement?>.Success(null));

    private static List<MenuEntry> EntriesWithEveryLayoutCommand(KeyModifiers command, bool macOS)
    {
        var registry = new CommandRegistry();
        foreach (var (_, commands) in NativeMenuBuilder.Layout(macOS))
        {
            foreach (var id in commands)
            {
                registry.Register(new CommandDescriptor(id, id, "Test", null, UiOnly: true), NoOp);
            }
        }

        return NativeMenuBuilder.Entries(registry, ShortcutMap.Defaults(command), macOS).ToList();
    }

    private static void AssertGesture(IReadOnlyList<MenuEntry> entries, string commandId, Key key, KeyModifiers modifiers)
    {
        var gesture = entries.Single(entry => entry.CommandId == commandId).Gesture;
        Assert.IsNotNull(gesture, commandId);
        Assert.AreEqual(key, gesture.Key);
        Assert.AreEqual(modifiers, gesture.KeyModifiers);
    }

    private static void MakeDirty(Document document)
    {
        var (version, _) = document.Current;
        Assert.IsTrue(document.ApplyEdits(version, [TextEdit.Insert(0, "x")]).IsSuccess);
        UiSession.Pump();
    }
}
