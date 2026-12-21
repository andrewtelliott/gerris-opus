using Avalonia;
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
