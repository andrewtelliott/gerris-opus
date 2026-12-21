using Avalonia;
using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Session;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Desktop.Tests;

[TestClass]
public sealed class SessionStoreTests
{
    [TestMethod]
    public void Save_ThenLoad_RoundTripsWorkspaceTabsActiveAndCursor()
    {
        using var temp = TempWorkspace.Create();
        var store = new SessionStore(temp.PathOf("session.json"));
        var state = new SessionState
        {
            Workspace = temp.Root,
            ActiveFile = "b.txt",
            Tabs = [new SessionTab { RelativePath = "a.txt", Anchor = 1, Caret = 3 }, new SessionTab { RelativePath = "b.txt", Anchor = 2, Caret = 5 }],
        };

        Assert.IsTrue(store.Save(state).IsSuccess);
        var loaded = store.Load()!;

        Assert.AreEqual(temp.Root, loaded.Workspace);
        Assert.AreEqual("b.txt", loaded.ActiveFile);
        CollectionAssert.AreEqual(new[] { "a.txt", "b.txt" }, loaded.Tabs.Select(tab => tab.RelativePath).ToList());
        Assert.AreEqual(5, loaded.Tabs[1].Caret);
    }

    [TestMethod]
    public void Save_Twice_KeepsOnlySecondAndLeavesNoTempFile()
    {
        using var temp = TempWorkspace.Create();
        var store = new SessionStore(temp.PathOf("session.json"));

        Assert.IsTrue(store.Save(new SessionState { Workspace = temp.Root, ActiveFile = "a.txt" }).IsSuccess);
        Assert.IsTrue(store.Save(new SessionState { Workspace = temp.Root, ActiveFile = "b.txt" }).IsSuccess);

        Assert.AreEqual("b.txt", store.Load()!.ActiveFile);
        CollectionAssert.AreEqual(new[] { "session.json" }, Directory.GetFiles(temp.Root).Select(Path.GetFileName).ToList());
    }

    [TestMethod]
    public void Save_UnwritablePath_ReturnsFailure()
    {
        using var temp = TempWorkspace.Create();
        var blocker = temp.WriteText("blocker.txt", "file, not a folder");
        var store = new SessionStore(Path.Combine(blocker, "session.json"));

        var result = store.Save(new SessionState());

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNull(store.Load());
    }

    [TestMethod]
    public void Load_MissingFile_IsFreshStart()
    {
        using var temp = TempWorkspace.Create();

        Assert.IsNull(new SessionStore(temp.PathOf("session.json")).Load());
    }

    [TestMethod]
    public void Load_CorruptJson_IsFreshStart()
    {
        using var temp = TempWorkspace.Create();
        var path = temp.WriteText("session.json", "{ not json");

        Assert.IsNull(new SessionStore(path).Load());
    }

    [TestMethod]
    public void Load_OtherVersion_IsFreshStart()
    {
        using var temp = TempWorkspace.Create();
        var path = temp.WriteText("session.json", """{ "version": 99, "workspace": "/x", "tabs": [] }""");

        Assert.IsNull(new SessionStore(path).Load());
    }

    [TestMethod]
    public void Load_TooManyTabs_IsFreshStart()
    {
        using var temp = TempWorkspace.Create();
        var tabs = string.Join(",", Enumerable.Range(0, SessionState.MaxTabs + 1).Select(i => $$"""{ "relativePath": "f{{i}}.txt" }"""));
        var path = temp.WriteText("session.json", $$"""{ "version": 1, "tabs": [{{tabs}}] }""");

        Assert.IsNull(new SessionStore(path).Load());
    }

    [TestMethod]
    public void Load_NullTabEntry_IsFreshStart()
    {
        using var temp = TempWorkspace.Create();
        var path = temp.WriteText("session.json", """{ "version": 1, "tabs": [null] }""");

        Assert.IsNull(new SessionStore(path).Load());
    }

    [TestMethod]
    public void Load_OversizedFile_IsFreshStart()
    {
        using var temp = TempWorkspace.Create();
        var path = temp.WriteBytes("session.json", new byte[SessionStore.MaxFileBytes + 1]);

        Assert.IsNull(new SessionStore(path).Load());
    }
}

[TestClass]
[TestCategory("UI")]
public sealed class SessionRestoreTests
{
    [TestMethod]
    public void Restore_ReopensWorkspaceTabsActiveFileAndCursors()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "bravo");
        var store = new SessionStore(temp.PathOf("session.json"));
        WithApp(engine =>
        {
            var (shell, _) = Launch(engine, temp);
            shell.Tabs.Open("a.txt");
            shell.Editor.Session!.Select(new TextSelection(1, 3));
            shell.Tabs.Open("b.txt");
            shell.Editor.Session!.Select(new TextSelection(2, 5));
            Assert.IsTrue(store.Save(ShellSession.Capture(engine, shell.Tabs, shell.Editor)).IsSuccess);
            shell.Close();
            Assert.IsTrue(engine.Workspaces.Close().IsSuccess);

            var (restored, _) = Launch(engine, null, store);

            CollectionAssert.AreEqual(new[] { "a.txt", "b.txt" }, restored.Tabs.Tabs.Select(tab => tab.Title).ToList());
            Assert.AreEqual("b.txt", restored.Tabs.Active!.Title);
            Assert.AreEqual(new TextSelection(2, 5), restored.Editor.Session!.Selection);
            Assert.AreEqual(new TextSelection(1, 3), restored.Tabs.Tabs[0].Selection);
            restored.Close();
        });
    }

    [TestMethod]
    public void Restore_MissingFileIsSkipped_ActiveFallsBackToLastRestored()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "bravo");
        var store = SaveState(temp, new SessionState
        {
            Workspace = temp.Root,
            ActiveFile = "gone.txt",
            Tabs = [new SessionTab { RelativePath = "a.txt" }, new SessionTab { RelativePath = "gone.txt" }, new SessionTab { RelativePath = "b.txt" }],
        });
        WithApp(engine =>
        {
            var (shell, _) = Launch(engine, null, store);

            CollectionAssert.AreEqual(new[] { "a.txt", "b.txt" }, shell.Tabs.Tabs.Select(tab => tab.Title).ToList());
            Assert.AreEqual("b.txt", shell.Tabs.Active!.Title);
            shell.Close();
        });
    }

    [TestMethod]
    public void Restore_CursorPastEnd_IsClamped()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        var store = SaveState(temp, new SessionState
        {
            Workspace = temp.Root,
            ActiveFile = "a.txt",
            Tabs = [new SessionTab { RelativePath = "a.txt", Anchor = 999, Caret = -4 }],
        });
        WithApp(engine =>
        {
            var (shell, _) = Launch(engine, null, store);

            Assert.AreEqual(new TextSelection(5, 0), shell.Editor.Session!.Selection);
            shell.Close();
        });
    }

    [TestMethod]
    public void Restore_MovedWorkspace_OpensNothing()
    {
        using var temp = TempWorkspace.Create();
        var store = SaveState(temp, new SessionState
        {
            Workspace = temp.Root + "-moved",
            ActiveFile = "a.txt",
            Tabs = [new SessionTab { RelativePath = "a.txt" }],
        });
        WithApp(engine =>
        {
            var (shell, _) = Launch(engine, null, store);

            Assert.IsNull(engine.Workspaces.Current);
            Assert.AreEqual(0, shell.Tabs.Tabs.Count);
            shell.Close();
        });
    }

    [TestMethod]
    public void Restore_CorruptFile_StartsFresh()
    {
        using var temp = TempWorkspace.Create();
        var store = new SessionStore(temp.WriteText("session.json", "{ not json"));
        WithApp(engine =>
        {
            var (shell, _) = Launch(engine, null, store);

            Assert.IsNull(engine.Workspaces.Current);
            Assert.AreEqual(0, shell.Tabs.Tabs.Count);
            shell.Close();
        });
    }

    /// <summary>
    /// Window close saves the session the user had open, even though the prompts close the tabs they resolve: one
    /// dirty tab saved, the restore brings back both tabs, the active file and the cursors.
    /// </summary>
    [TestMethod]
    public void WindowClose_OneTabDirtyAndSaved_RestoreKeepsBothTabsActiveAndCursors()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "bravo");
        var store = new SessionStore(temp.PathOf("session.json"));
        WithApp(engine =>
        {
            var (shell, dialogs) = LaunchWithSession(engine, temp, store);
            shell.Tabs.Open("a.txt");
            shell.Editor.Session!.Select(new TextSelection(1, 3));
            MakeDirty(shell.Tabs.Open("b.txt").Value.Document);
            shell.Editor.Session!.Select(new TextSelection(2, 5));
            dialogs.CloseAnswers.Enqueue(CloseDecision.Save);

            shell.Close();
            UiSession.Pump();
            Assert.IsFalse(shell.IsVisible);
            Assert.IsTrue(engine.Workspaces.Close().IsSuccess);

            var (restored, _) = Launch(engine, null, store);

            CollectionAssert.AreEqual(new[] { "a.txt", "b.txt" }, restored.Tabs.Tabs.Select(tab => tab.Title).ToList());
            Assert.AreEqual("b.txt", restored.Tabs.Active!.Title);
            Assert.AreEqual(new TextSelection(2, 5), restored.Editor.Session!.Selection);
            Assert.AreEqual(new TextSelection(1, 3), restored.Tabs.Tabs[0].Selection);
            Assert.AreEqual("xbravo", File.ReadAllText(temp.PathOf("b.txt")));
            restored.Close();
        });
    }

    /// <summary>Cancelling the window close leaves the window open and the session file byte-identical.</summary>
    [TestMethod]
    public void WindowClose_Cancelled_LeavesSessionFileUnchanged()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        var store = new SessionStore(temp.PathOf("session.json"));
        WithApp(engine =>
        {
            var (shell, dialogs) = LaunchWithSession(engine, temp, store);
            shell.Tabs.Open("a.txt");
            Assert.IsTrue(store.Save(ShellSession.Capture(engine, shell.Tabs, shell.Editor)).IsSuccess);
            var before = File.ReadAllText(temp.PathOf("session.json"));
            MakeDirty(shell.Tabs.Active!.Document);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Cancel);

            shell.Close();
            UiSession.Pump();

            Assert.IsTrue(shell.IsVisible);
            Assert.IsTrue(shell.Tabs.Active!.Document.IsDirty);
            Assert.AreEqual(before, File.ReadAllText(temp.PathOf("session.json")));
            dialogs.CloseAnswers.Enqueue(CloseDecision.Discard);
            shell.Close();
            UiSession.Pump();
        });
    }

    private static void MakeDirty(Document document)
    {
        var (version, _) = document.Current;
        Assert.IsTrue(document.ApplyEdits(version, [TextEdit.Insert(0, "x")]).IsSuccess);
        UiSession.Pump();
    }

    /// <summary>A window with a workspace open and the session attached, as the app launches it.</summary>
    private static (ShellWindow Shell, FakeShellDialogs Dialogs) LaunchWithSession(GerrisEngine engine, TempWorkspace temp, SessionStore store)
    {
        var dialogs = new FakeShellDialogs();
        var shell = ((App)Application.Current!).CreateMainWindow(dialogs);
        engine.Workspaces.Open(temp.Root, watch: false);
        shell.Show();
        ShellTesting.Settle(shell);
        shell.AttachSession(store);
        return (shell, dialogs);
    }

    private static SessionStore SaveState(TempWorkspace temp, SessionState state)
    {
        var store = new SessionStore(temp.PathOf("session.json"));
        Assert.IsTrue(store.Save(state).IsSuccess);
        return store;
    }

    private static (ShellWindow Shell, FakeShellDialogs Dialogs) Launch(GerrisEngine engine, TempWorkspace? temp, SessionStore? store = null)
    {
        var dialogs = new FakeShellDialogs();
        var shell = ((App)Application.Current!).CreateMainWindow(dialogs);
        if (store is not null)
        {
            shell.AttachSession(store);
        }
        else
        {
            engine.Workspaces.Open(temp!.Root, watch: false);
        }

        shell.Show();
        ShellTesting.Settle(shell);
        return (shell, dialogs);
    }

    private static void WithApp(Action<GerrisEngine> body) =>
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            body(engine);
        });
}
