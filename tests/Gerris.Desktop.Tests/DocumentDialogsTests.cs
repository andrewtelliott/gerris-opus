using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Desktop.Tests;

[TestClass]
[TestCategory("UI")]
public sealed class DocumentDialogsTests
{
    [TestMethod]
    public void Open_CancelledPicker_LeavesTabsAndActiveUnchanged()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var a = shell.Tabs.Open("a.txt").Value;
            dialogs.OpenPicks.Enqueue(null);

            await shell.Files.OpenAsync();

            CollectionAssert.AreEqual(new[] { a }, shell.Tabs.Tabs.ToList());
            Assert.AreSame(a, shell.Tabs.Active);
            CollectionAssert.AreEqual(new[] { "open" }, dialogs.Asked);
        });
    }

    [TestMethod]
    public void Open_PickedFile_OpensItInANewTab()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "bravo");
        WithShell(temp, async (shell, dialogs, workspace) =>
        {
            dialogs.OpenPicks.Enqueue(Path.Combine(workspace.Root.Path.Value, "b.txt"));

            await shell.Files.OpenAsync();

            Assert.AreEqual("b.txt", shell.Tabs.Active!.Title);
            Assert.AreEqual(1, shell.Tabs.Tabs.Count);
        });
    }

    [TestMethod]
    public void SaveAs_CancelledPicker_LeavesFileAndDirtyDocumentUnchanged()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.SavePicks.Enqueue(null);

            await shell.Files.SaveAsAsync();

            Assert.AreEqual("alpha", File.ReadAllText(temp.PathOf("a.txt")));
            Assert.IsTrue(tab.IsDirty);
            Assert.AreEqual("a.txt", tab.Title);
            Assert.IsFalse(File.Exists(temp.PathOf("renamed.txt")));
        });
    }

    [TestMethod]
    public void SaveAs_PickedNewPath_WritesCopyAndRenamesTab()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, workspace) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.SavePicks.Enqueue(Path.Combine(workspace.Root.Path.Value, "renamed.txt"));

            await shell.Files.SaveAsAsync();

            Assert.AreEqual("xalpha", File.ReadAllText(temp.PathOf("renamed.txt")));
            Assert.AreEqual("renamed.txt", tab.Title);
            Assert.IsFalse(tab.IsDirty);
        });
    }

    [TestMethod]
    public void SaveAs_ExistingTargetDeclined_NeverOverwrites()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("taken.txt", "other");
        WithShell(temp, async (shell, dialogs, workspace) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.SavePicks.Enqueue(Path.Combine(workspace.Root.Path.Value, "taken.txt"));
            dialogs.OverwriteAnswers.Enqueue(false);

            await shell.Files.SaveAsAsync();

            Assert.AreEqual("other", File.ReadAllText(temp.PathOf("taken.txt")));
            Assert.IsTrue(tab.IsDirty);
            Assert.AreEqual("a.txt", tab.Title);
        });
    }

    [TestMethod]
    public void SaveAs_ExistingTargetAccepted_ReplacesIt()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("taken.txt", "other");
        WithShell(temp, async (shell, dialogs, workspace) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.SavePicks.Enqueue(Path.Combine(workspace.Root.Path.Value, "taken.txt"));
            dialogs.OverwriteAnswers.Enqueue(true);

            await shell.Files.SaveAsAsync();

            Assert.AreEqual("xalpha", File.ReadAllText(temp.PathOf("taken.txt")));
            Assert.IsFalse(tab.IsDirty);
        });
    }

    [TestMethod]
    public void Save_DiskChangedDeclined_NothingOverwritten()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            temp.WriteText("a.txt", "changed on disk");

            await shell.Files.SaveAsync();

            Assert.AreEqual("changed on disk", File.ReadAllText(temp.PathOf("a.txt")));
            Assert.IsTrue(tab.IsDirty);
            CollectionAssert.AreEqual(new[] { "overwrite" }, dialogs.Asked);
        });
    }

    [TestMethod]
    public void Save_DiskChangedAccepted_WritesEditorVersion()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            temp.WriteText("a.txt", "changed on disk");
            dialogs.OverwriteAnswers.Enqueue(true);

            await shell.Files.SaveAsync();
            UiSession.Pump();

            Assert.AreEqual("xalpha", File.ReadAllText(temp.PathOf("a.txt")));
            Assert.IsFalse(tab.IsDirty);
        });
    }

    [TestMethod]
    public void CloseTab_SaveDecision_SavesThenCloses()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Save);

            var result = await shell.Tabs.CloseAsync(tab);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("xalpha", File.ReadAllText(temp.PathOf("a.txt")));
            Assert.AreEqual(0, shell.Tabs.Tabs.Count);
        });
    }

    [TestMethod]
    public void CloseTab_DiscardDecision_ClosesWithoutWriting()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Discard);

            var result = await shell.Tabs.CloseAsync(tab);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("alpha", File.ReadAllText(temp.PathOf("a.txt")));
            Assert.AreEqual(0, shell.Tabs.Tabs.Count);
        });
    }

    [TestMethod]
    public void CloseTab_SaveConflictDeclined_KeepsTabOpenAndDisk()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            temp.WriteText("a.txt", "changed on disk");
            dialogs.CloseAnswers.Enqueue(CloseDecision.Save);
            dialogs.OverwriteAnswers.Enqueue(false);

            var result = await shell.Tabs.CloseAsync(tab);

            Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
            Assert.AreEqual("changed on disk", File.ReadAllText(temp.PathOf("a.txt")));
            CollectionAssert.AreEqual(new[] { tab }, shell.Tabs.Tabs.ToList());
            Assert.IsTrue(tab.IsDirty);
        });
    }

    [TestMethod]
    public void CloseTab_Cancel_KeepsTabAndChanges()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Cancel);

            var result = await shell.Tabs.CloseAsync(tab);

            Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
            CollectionAssert.AreEqual(new[] { tab }, shell.Tabs.Tabs.ToList());
            Assert.IsTrue(tab.IsDirty);
            Assert.AreEqual("alpha", File.ReadAllText(temp.PathOf("a.txt")));
        });
    }

    [TestMethod]
    public void ResolveUnsaved_SeveralDirtyTabs_AsksInStripOrderAndStopsAtCancel()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "bravo");
        temp.WriteText("c.txt", "charlie");
        WithShell(temp, async (shell, dialogs, _) =>
        {
            var a = shell.Tabs.Open("a.txt").Value;
            var b = shell.Tabs.Open("b.txt").Value;
            var c = shell.Tabs.Open("c.txt").Value;
            MakeDirty(a);
            MakeDirty(b);
            MakeDirty(c);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Save);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Discard);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Cancel);

            var resolved = await shell.Files.ResolveUnsavedAsync();

            Assert.IsFalse(resolved);
            CollectionAssert.AreEqual(new[] { "close:a.txt", "close:b.txt", "close:c.txt" }, dialogs.Asked);
            Assert.AreEqual("xalpha", File.ReadAllText(temp.PathOf("a.txt")));
            Assert.AreEqual("bravo", File.ReadAllText(temp.PathOf("b.txt")));
            CollectionAssert.AreEqual(new[] { c }, shell.Tabs.Tabs.ToList());
        });
    }

    [TestMethod]
    public void WindowClose_UnsavedTabAndCancel_StaysOpen()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, (shell, dialogs, _) =>
        {
            MakeDirty(shell.Tabs.Open("a.txt").Value);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Cancel);

            shell.Close();
            UiSession.Pump();

            Assert.IsTrue(shell.IsVisible);
            CollectionAssert.AreEqual(new[] { "close:a.txt" }, dialogs.Asked);
            Assert.AreEqual(1, shell.Tabs.Tabs.Count);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void WindowClose_SeveralUnsavedTabsAllSaved_Closes()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "bravo");
        WithShell(temp, (shell, dialogs, _) =>
        {
            MakeDirty(shell.Tabs.Open("a.txt").Value);
            MakeDirty(shell.Tabs.Open("b.txt").Value);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Save);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Save);

            shell.Close();
            UiSession.Pump();

            Assert.IsFalse(shell.IsVisible);
            Assert.AreEqual("xalpha", File.ReadAllText(temp.PathOf("a.txt")));
            Assert.AreEqual("xbravo", File.ReadAllText(temp.PathOf("b.txt")));
            return Task.CompletedTask;
        });
    }

    /// <summary>Window close covers documents no tab shows: an edit made through the engine registry is never dropped.</summary>
    [TestMethod]
    public void WindowClose_DirtyDocumentWithoutTabSaved_WritesItAndCloses()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("c.txt", "charlie");
        WithShell(temp, (shell, dialogs, workspace) =>
        {
            var open = workspace.Documents.Open("c.txt").Value;
            MakeDirty(open.Document);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Save);

            shell.Close();
            UiSession.Pump();

            Assert.IsFalse(shell.IsVisible);
            CollectionAssert.AreEqual(new[] { "close:c.txt" }, dialogs.Asked);
            Assert.AreEqual("xcharlie", File.ReadAllText(temp.PathOf("c.txt")));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void WindowClose_DirtyDocumentWithoutTabCancelled_StaysOpenAndUnsaved()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("c.txt", "charlie");
        WithShell(temp, (shell, dialogs, workspace) =>
        {
            var open = workspace.Documents.Open("c.txt").Value;
            MakeDirty(open.Document);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Cancel);

            shell.Close();
            UiSession.Pump();

            Assert.IsTrue(shell.IsVisible);
            Assert.IsTrue(open.Document.IsDirty);
            Assert.AreEqual("charlie", File.ReadAllText(temp.PathOf("c.txt")));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void WindowClose_DirtyDocumentWithoutTabDiscarded_ClosesWithoutWriting()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("c.txt", "charlie");
        WithShell(temp, (shell, dialogs, workspace) =>
        {
            var open = workspace.Documents.Open("c.txt").Value;
            MakeDirty(open.Document);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Discard);

            shell.Close();
            UiSession.Pump();

            Assert.IsFalse(shell.IsVisible);
            Assert.IsNull(workspace.Documents.Find(open.Id));
            Assert.AreEqual("charlie", File.ReadAllText(temp.PathOf("c.txt")));
            return Task.CompletedTask;
        });
    }

    /// <summary>G-080: Command+S is a registry command; the shortcut reaches it through the key path, not a switch.</summary>
    [TestMethod]
    public void Shortcut_CommandS_SavesActiveDocument()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, (shell, _, _) =>
        {
            MakeDirty(shell.Tabs.Open("a.txt").Value);
            var command = (RawInputModifiers)(int)((App)Application.Current!).PlatformSettings!.HotkeyConfiguration.CommandModifiers;

            shell.KeyPress(Key.S, command, PhysicalKey.None, null);
            shell.KeyRelease(Key.S, command, PhysicalKey.None, null);
            UiSession.Pump();

            Assert.IsFalse(shell.Tabs.Active!.Document.IsDirty);
            Assert.AreEqual("xalpha", File.ReadAllText(temp.PathOf("a.txt")));
            return Task.CompletedTask;
        });
    }

    private static void MakeDirty(EditorTab tab) => MakeDirty(tab.Document);

    private static void MakeDirty(Document document)
    {
        var (version, _) = document.Current;
        Assert.IsTrue(document.ApplyEdits(version, [TextEdit.Insert(0, "x")]).IsSuccess);
        UiSession.Pump();
    }

    private static void WithShell(TempWorkspace temp, Func<ShellWindow, FakeShellDialogs, Workspace, Task> body) =>
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var dialogs = new FakeShellDialogs();
            var shell = app.CreateMainWindow(dialogs);
            shell.Show();
            ShellTesting.Settle(shell);
            var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
            await body(shell, dialogs, workspace);
            shell.Close();
        });
}
