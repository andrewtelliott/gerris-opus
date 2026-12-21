using Avalonia;
using Gerris.Core.Commands;
using Gerris.Core.Documents;
using Gerris.Desktop.Search;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Desktop.Tests;

/// <summary>G-297: Open Folder, Close Folder and New File run through the command registry; unsaved documents are resolved first.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class WorkspaceCommandsTests
{
    [TestMethod]
    public void OpenFolder_DismissedPicker_LeavesWorkspaceAndTabsUnchanged()
    {
        using var first = TempWorkspace.Create();
        first.WriteText("a.txt", "alpha");
        WithShell(async (shell, dialogs, engine) =>
        {
            var workspace = engine.Workspaces.Open(first.Root, watch: false).Value;
            shell.Tabs.Open("a.txt");
            dialogs.FolderPicks.Enqueue(null);

            await Run(engine, ShellWindow.OpenFolderCommand);

            Assert.AreSame(workspace, engine.Workspaces.Current);
            Assert.AreEqual(1, shell.Tabs.Tabs.Count);
            CollectionAssert.AreEqual(new[] { "open-folder" }, dialogs.Asked);
        });
    }

    [TestMethod]
    public void OpenFolder_PickedFolder_ClosesThePreviousFolderAndOpensTheNewOne()
    {
        using var first = TempWorkspace.Create();
        using var second = TempWorkspace.Create();
        first.WriteText("a.txt", "alpha");
        second.WriteText("b.txt", "bravo");
        WithShell(async (shell, dialogs, engine) =>
        {
            engine.Workspaces.Open(first.Root, watch: false);
            shell.Tabs.Open("a.txt");
            dialogs.FolderPicks.Enqueue(second.Root);

            await Run(engine, ShellWindow.OpenFolderCommand);

            Assert.AreEqual(Path.GetFileName(second.Root), Path.GetFileName(engine.Workspaces.Current!.Root.Path.Value), "the chosen folder is open (macOS resolves the temp path through /private)");
            Assert.AreEqual(0, shell.Tabs.Tabs.Count, "tabs from the previous folder are closed");
        });
    }

    [TestMethod]
    public void OpenFolder_UnsavedCancelled_KeepsFolderAndDirtyDocument()
    {
        using var first = TempWorkspace.Create();
        using var second = TempWorkspace.Create();
        first.WriteText("a.txt", "alpha");
        WithShell(async (shell, dialogs, engine) =>
        {
            var workspace = engine.Workspaces.Open(first.Root, watch: false).Value;
            var tab = shell.Tabs.Open("a.txt").Value;
            MakeDirty(tab);
            dialogs.FolderPicks.Enqueue(second.Root);
            dialogs.CloseAnswers.Enqueue(CloseDecision.Cancel);

            await Run(engine, ShellWindow.OpenFolderCommand);

            Assert.AreSame(workspace, engine.Workspaces.Current);
            Assert.IsTrue(tab.IsDirty);
            Assert.AreEqual("alpha", File.ReadAllText(first.PathOf("a.txt")), "the file on disk is unchanged");
        });
    }

    [TestMethod]
    public void CloseFolder_NoUnsavedDocuments_ClosesWorkspaceAndTabs()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(async (shell, _, engine) =>
        {
            engine.Workspaces.Open(temp.Root, watch: false);
            shell.Tabs.Open("a.txt");

            await Run(engine, ShellWindow.CloseFolderCommand);

            Assert.IsNull(engine.Workspaces.Current);
            Assert.AreEqual(0, shell.Tabs.Tabs.Count);
        });
    }

    [TestMethod]
    public void NewFile_WithoutFolder_ShowsErrorAndCreatesNothing()
    {
        WithShell(async (shell, dialogs, engine) =>
        {
            await Run(engine, ShellWindow.NewFileCommand);

            Assert.IsTrue(dialogs.Asked.Any(asked => asked.StartsWith("error:Open a folder first", StringComparison.Ordinal)));
            Assert.AreEqual(0, shell.Tabs.Tabs.Count);
        });
    }

    [TestMethod]
    public void NewFile_WithFolder_CreatesUntitledTextFileAndOpensItInATab()
    {
        using var temp = TempWorkspace.Create();
        WithShell(async (shell, _, engine) =>
        {
            engine.Workspaces.Open(temp.Root, watch: false);

            await Run(engine, ShellWindow.NewFileCommand);

            Assert.IsTrue(File.Exists(temp.PathOf("untitled.txt")));
            Assert.AreEqual("untitled.txt", shell.Tabs.Active!.Title);
        });
    }

    [TestMethod]
    public void NewFile_UntitledNameTaken_UsesTheNextNumberedName()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("untitled.txt", "existing");
        WithShell(async (shell, _, engine) =>
        {
            engine.Workspaces.Open(temp.Root, watch: false);

            await Run(engine, ShellWindow.NewFileCommand);

            Assert.AreEqual("existing", File.ReadAllText(temp.PathOf("untitled.txt")), "an existing file is never overwritten");
            Assert.AreEqual("untitled-2.txt", shell.Tabs.Active!.Title);
        });
    }

    [TestMethod]
    public void Find_WithSelection_FillsQueryInDocumentScope()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(async (shell, _, engine) =>
        {
            engine.Workspaces.Open(temp.Root, watch: false);
            shell.Tabs.Open("a.txt");
            shell.Editor.Session!.SelectAll();

            await Run(engine, ShellWindow.FindCommand);
            UiSession.Pump();

            Assert.AreEqual("alpha", shell.Search.Query.Text);
            Assert.AreEqual((int)SearchScope.Document, shell.Search.Scope.SelectedIndex);
            Assert.IsTrue(shell.BottomPanel.IsVisible);
        });
    }

    private static async Task Run(GerrisEngine engine, string commandId)
    {
        await engine.Commands.InvokeAsync(commandId, null, CommandContext.Desktop, CancellationToken.None);
        UiSession.Pump();
    }

    private static void MakeDirty(EditorTab tab)
    {
        var (version, _) = tab.Document.Current;
        Assert.IsTrue(tab.Document.ApplyEdits(version, [TextEdit.Insert(0, "x")]).IsSuccess);
        UiSession.Pump();
    }

    private static void WithShell(Func<ShellWindow, FakeShellDialogs, GerrisEngine, Task> body) =>
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var dialogs = new FakeShellDialogs();
            var shell = app.CreateMainWindow(dialogs);
            shell.Show();
            ShellTesting.Settle(shell);
            await body(shell, dialogs, engine);
            shell.Close();
        });
}
