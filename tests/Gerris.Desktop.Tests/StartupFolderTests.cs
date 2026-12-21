using Avalonia;
using Gerris.Desktop.Session;
using Gerris.Engine;
using Gerris.TestKit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Desktop.Tests;

[TestClass]
public sealed class StartupFolderTests
{
    [TestMethod]
    public void StartShell_FolderArgument_OpensThatFolderInsteadOfTheSavedSession()
    {
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("project"));
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var dialogs = new FakeShellDialogs();
            new SessionStore(temp.PathOf("session.json")).Save(new SessionState { Workspace = temp.Root });
            var shell = app.CreateMainWindow(dialogs);

            App.StartShell(shell, dialogs, engine, temp.PathOf("project"), new SessionStore(temp.PathOf("session.json")));
            shell.Show();
            UiSession.Pump();

            Assert.AreEqual("project", Path.GetFileName(engine.Workspaces.Current!.Root.Path.Value));
            Assert.AreEqual(0, dialogs.Asked.Count);
            shell.Close();
        });
    }

    [TestMethod]
    public void StartShell_FileArgument_OpensItInATabWithItsFolderAsTheWorkspace()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("project/notes.txt", "hello");
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var dialogs = new FakeShellDialogs();
            var shell = app.CreateMainWindow(dialogs);

            App.StartShell(shell, dialogs, engine, temp.PathOf("project/notes.txt"), new SessionStore(temp.PathOf("session.json")));
            shell.Show();
            UiSession.Pump();

            Assert.AreEqual("project", Path.GetFileName(engine.Workspaces.Current!.Root.Path.Value));
            Assert.AreEqual("hello", shell.Tabs.Active!.Document.Snapshot.GetText());
            Assert.AreEqual(0, dialogs.Asked.Count);
            shell.Close();
        });
    }

    [TestMethod]
    public void StartShell_NoFolderArgument_RestoresTheSavedSession()
    {
        using var temp = TempWorkspace.Create();
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var dialogs = new FakeShellDialogs();
            new SessionStore(temp.PathOf("session.json")).Save(new SessionState { Workspace = temp.Root });
            var shell = app.CreateMainWindow(dialogs);

            App.StartShell(shell, dialogs, engine, null, new SessionStore(temp.PathOf("session.json")));
            shell.Show();
            UiSession.Pump();

            Assert.AreEqual(Path.GetFileName(temp.Root), Path.GetFileName(engine.Workspaces.Current!.Root.Path.Value));
            shell.Close();
        });
    }

    [TestMethod]
    public void StartShell_MissingFolderArgument_ReportsErrorAndStartsEmptyWithoutRestoringSession()
    {
        using var temp = TempWorkspace.Create();
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var dialogs = new FakeShellDialogs();
            new SessionStore(temp.PathOf("session.json")).Save(new SessionState { Workspace = temp.Root });
            var shell = app.CreateMainWindow(dialogs);

            App.StartShell(shell, dialogs, engine, temp.PathOf("does-not-exist"), new SessionStore(temp.PathOf("session.json")));
            shell.Show();
            UiSession.Pump();

            Assert.IsNull(engine.Workspaces.Current);
            Assert.AreEqual(1, dialogs.Asked.Count);
            StringAssert.StartsWith(dialogs.Asked[0], "error:");
            shell.Close();
        });
    }
}
