using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-078: one tab per open document above the one editor; the dirty marker follows the shared core document, and
/// closing goes through the core's close policy with the user's decision.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorTabsTests
{
    [TestMethod]
    public void Open_FileThatIsAlreadyOpen_SelectsItsOneTabUnderAnySpelling()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("src/app.cs", "class App;");
        temp.WriteText("notes.txt", "notes");
        WithShell(temp, (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            var app = tabs.Open("src/app.cs").Value;
            var notes = tabs.Open("notes.txt").Value;
            Assert.AreSame(notes, tabs.Active, "a newly opened document becomes the active tab");

            var relative = tabs.Open("./src/app.cs").Value;
            var absolute = tabs.Open(Path.Combine(workspace.Root.Path.Value, "src", "app.cs")).Value;
            ShellTesting.Settle(shell);

            Assert.AreSame(app, relative);
            Assert.AreSame(app, absolute);
            CollectionAssert.AreEqual(new[] { app, notes }, tabs.Tabs.ToList());
            Assert.HasCount(2, workspace.Documents.OpenDocuments);
            Assert.AreSame(app, tabs.Active);
            Assert.AreSame(app.Document, shell.Editor.Session!.Document);
            Assert.AreEqual("class App;", shell.Editor.TextArea.Document.Text);
            Assert.AreEqual("app.cs", app.Title);

            // What the strip shows is exactly the model: two headers in order, the active one selected.
            var headers = shell.Tabs.GetVisualDescendants().OfType<TabStripItem>().ToList();
            CollectionAssert.AreEqual(new[] { app.Header, notes.Header }, headers);
            Assert.IsTrue(app.Header.IsSelected);
            Assert.IsFalse(notes.Header.IsSelected);
        });
    }

    [TestMethod]
    public void Open_FileThatCannotBeOpened_AddsNoTabAndKeepsTheActiveOne()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        WithShell(temp, (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            var tab = tabs.Open("a.txt").Value;

            Assert.AreEqual(ErrorCodes.NotFound, tabs.Open("missing.txt").Error!.Code);
            Assert.AreEqual(ErrorCodes.OutsideWorkspace, tabs.Open("../outside.txt").Error!.Code);

            CollectionAssert.AreEqual(new[] { tab }, tabs.Tabs.ToList());
            Assert.AreSame(tab, tabs.Active);
            Assert.AreSame(tab.Document, shell.Editor.Session!.Document);
        });
    }

    [TestMethod]
    public void ClickOnATab_ShowsItsDocumentInTheOneEditorAndTypingGoesThere()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "beta");
        WithShell(temp, (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            var first = tabs.Open("a.txt").Value;
            var second = tabs.Open("b.txt").Value;
            shell.Editor.Session!.Select(TextSelection.At(2));

            ShellTesting.Click(shell, first.Header, fromLeft: 14);

            Assert.AreSame(first, tabs.Active);
            Assert.AreSame(first.Document, shell.Editor.Session!.Document);
            Assert.AreEqual("alpha", shell.Editor.TextArea.Document.Text);
            Assert.IsTrue(first.Header.IsSelected);

            // The click was about the document: the keyboard is in the editor, and only the shown document is edited.
            shell.KeyTextInput("!");
            Assert.AreEqual("!alpha", first.Document.Snapshot.GetText());
            Assert.AreEqual("beta", second.Document.Snapshot.GetText());

            tabs.Activate(second);
            Assert.AreSame(second.Document, shell.Editor.Session!.Document);
            Assert.AreEqual("beta", shell.Editor.TextArea.Document.Text);
            Assert.AreEqual(TextSelection.At(2), shell.Editor.Session!.Selection, "a tab comes back with the caret where it was left");
            Assert.AreSame(shell.Editor, shell.GetVisualDescendants().OfType<CodeEditor>().Single(), "tabs share the one editor");
        });
    }

    [TestMethod]
    public void DirtyMarker_FollowsTheSharedDocument_WhoeverChangesItOnWhateverThread()
    {
        using var temp = TempWorkspace.Create();
        var file = temp.WriteText("a.txt", "base");
        WithShell(temp, (shell, workspace) =>
        {
            var tab = shell.Tabs.Open("a.txt").Value;
            var document = tab.Document;
            AssertDirty(shell, tab, false);

            // Another client (MCP) edits the shared document on its own thread ...
            Assert.IsTrue(Task.Run(() => document.ApplyEdits(document.Version, [TextEdit.Insert(4, "+mcp")])).Result.IsSuccess);
            AssertDirty(shell, tab, true);

            // ... and saves it.
            Assert.IsTrue(Task.Run(() => workspace.Documents.Save(tab.Open.Id)).Result.IsSuccess);
            AssertDirty(shell, tab, false);
            Assert.AreEqual("base+mcp", File.ReadAllText(file));

            // The user types in the editor.
            shell.Editor.TextArea.Focus();
            shell.KeyTextInput("x");
            Assert.AreEqual("xbase+mcp", document.Snapshot.GetText());
            AssertDirty(shell, tab, true);

            // Undoing back to the saved content is clean again: the marker shows the core's state, not "was edited".
            Assert.IsTrue(document.Undo().IsSuccess);
            AssertDirty(shell, tab, false);
        });
    }

    [TestMethod]
    public void CloseAsync_CleanTabs_CloseTheirDocumentsUnaskedAndActivateTheNeighbor()
    {
        using var temp = TempWorkspace.Create();
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            temp.WriteText($"{name}.txt", name);
        }

        WithShell(temp, async (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            var asked = 0;
            tabs.ConfirmClose = _ =>
            {
                asked++;
                return Task.FromResult(CloseDecision.Discard);
            };
            var a = tabs.Open("a.txt").Value;
            var b = tabs.Open("b.txt").Value;
            var c = tabs.Open("c.txt").Value;
            var d = tabs.Open("d.txt").Value;
            var session = shell.Editor.Session;

            // A tab that is not the active one closes without touching what the editor shows.
            Assert.IsTrue((await tabs.CloseAsync(a)).IsSuccess);
            Assert.AreSame(d, tabs.Active);
            Assert.AreSame(session, shell.Editor.Session);
            Assert.IsTrue(a.Document.IsClosed);
            Assert.IsNull(workspace.Documents.Find("a.txt"));

            // The active tab hands over to the tab on its right ...
            tabs.Activate(b);
            Assert.IsTrue((await tabs.CloseAsync(b)).IsSuccess);
            CollectionAssert.AreEqual(new[] { c, d }, tabs.Tabs.ToList());
            Assert.AreSame(c, tabs.Active);
            Assert.AreSame(c.Document, shell.Editor.Session!.Document);

            // ... or, when it was the last one, to the tab on its left.
            tabs.Activate(d);
            Assert.IsTrue((await tabs.CloseAsync(d)).IsSuccess);
            CollectionAssert.AreEqual(new[] { c }, tabs.Tabs.ToList());
            Assert.AreSame(c, tabs.Active);
            Assert.AreEqual("c", shell.Editor.TextArea.Document.Text);

            Assert.IsTrue((await tabs.CloseAsync(c)).IsSuccess);
            ShellTesting.Settle(shell);
            Assert.IsEmpty(tabs.Tabs);
            Assert.IsNull(tabs.Active);
            Assert.IsNull(shell.Editor.Session, "no tab, no document in the editor");
            Assert.IsEmpty(shell.Tabs.GetVisualDescendants().OfType<TabStripItem>().ToList());
            Assert.IsEmpty(workspace.Documents.OpenDocuments);
            Assert.AreEqual(0, asked, "clean documents close without a question");
        });
    }

    [TestMethod]
    public void CloseAsync_DirtyTabAndCancel_KeepsTabDocumentAndChanges()
    {
        using var temp = TempWorkspace.Create();
        var file = temp.WriteText("a.txt", "base");
        WithShell(temp, async (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            var tab = tabs.Open("a.txt").Value;
            shell.Editor.TextArea.Focus();
            shell.KeyTextInput("x");

            // Nobody to ask yet (the dialog is G-080): the safe answer is to keep the tab.
            Assert.AreEqual(ErrorCodes.Cancelled, (await tabs.CloseAsync(tab)).Error!.Code);

            var asked = new List<Document>();
            tabs.ConfirmClose = document =>
            {
                asked.Add(document);
                return Task.FromResult(CloseDecision.Cancel);
            };
            var result = await tabs.CloseAsync(tab);

            Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
            Assert.HasCount(1, asked);
            Assert.AreSame(tab.Document, asked[0]);
            CollectionAssert.AreEqual(new[] { tab }, tabs.Tabs.ToList());
            Assert.AreSame(tab, tabs.Active);
            Assert.AreSame(tab.Open, workspace.Documents.Find("a.txt"));
            Assert.IsFalse(tab.Document.IsClosed);
            AssertDirty(shell, tab, true);
            Assert.AreEqual("xbase", tab.Document.Snapshot.GetText());
            Assert.AreEqual("xbase", shell.Editor.TextArea.Document.Text);
            Assert.AreEqual("base", File.ReadAllText(file));

            // The tab is as usable as before the question.
            shell.KeyTextInput("y");
            Assert.AreEqual("xybase", tab.Document.Snapshot.GetText());
        });
    }

    [TestMethod]
    [DataRow(true, "xbase")]
    [DataRow(false, "base")]
    public void CloseAsync_DirtyTab_SavesOrDiscardsAsDecided_AndReopeningStartsFromTheFile(bool save, string onDisk)
    {
        using var temp = TempWorkspace.Create();
        var file = temp.WriteText("a.txt", "base");
        WithShell(temp, async (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            tabs.ConfirmClose = _ => Task.FromResult(save ? CloseDecision.Save : CloseDecision.Discard);
            var tab = tabs.Open("a.txt").Value;
            shell.Editor.TextArea.Focus();
            shell.KeyTextInput("x");

            Assert.IsTrue((await tabs.CloseAsync(tab)).IsSuccess);

            Assert.IsEmpty(tabs.Tabs);
            Assert.IsNull(shell.Editor.Session);
            Assert.IsTrue(tab.Document.IsClosed);
            Assert.IsNull(workspace.Documents.Find("a.txt"));
            Assert.AreEqual(onDisk, File.ReadAllText(file));

            // Opened again, the file gets a new tab on a freshly loaded document; the closed one is not revived.
            var reopened = tabs.Open("a.txt").Value;
            Assert.AreNotSame(tab, reopened);
            Assert.AreNotSame(tab.Document, reopened.Document);
            CollectionAssert.AreEqual(new[] { reopened }, tabs.Tabs.ToList());
            Assert.AreSame(reopened.Document, shell.Editor.Session!.Document);
            Assert.AreEqual(onDisk, shell.Editor.TextArea.Document.Text);
            AssertDirty(shell, reopened, false);
        });
    }

    [TestMethod]
    public void ClickOnCloseButton_OfADirtyTab_WaitsForTheDecisionAndThenCloses()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "beta");
        WithShell(temp, (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            var keep = tabs.Open("a.txt").Value;
            var tab = tabs.Open("b.txt").Value;
            Assert.IsTrue(tab.Document.ApplyEdits(tab.Document.Version, [TextEdit.Insert(0, "edited ")]).IsSuccess);
            var asked = 0;
            var decision = new TaskCompletionSource<CloseDecision>();
            tabs.ConfirmClose = _ =>
            {
                asked++;
                return decision.Task;
            };

            ShellTesting.Click(shell, tab.CloseButton);
            ShellTesting.Click(shell, tab.CloseButton);

            Assert.AreEqual(1, asked, "one question per close, however often the button is clicked meanwhile");
            CollectionAssert.AreEqual(new[] { keep, tab }, tabs.Tabs.ToList(), "nothing closes before the decision");
            Assert.IsFalse(tab.Document.IsClosed);

            decision.SetResult(CloseDecision.Discard);
            ShellTesting.Settle(shell);

            CollectionAssert.AreEqual(new[] { keep }, tabs.Tabs.ToList());
            Assert.AreSame(keep, tabs.Active);
            Assert.AreEqual("alpha", shell.Editor.TextArea.Document.Text);
            Assert.IsTrue(tab.Document.IsClosed);
            CollectionAssert.AreEqual(new[] { keep.Header }, shell.Tabs.GetVisualDescendants().OfType<TabStripItem>().ToList());
        });
    }

    [TestMethod]
    public void DocumentClosedByAnotherClient_LosesItsTab_AndReopeningGivesExactlyOneNewTab()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "beta");
        WithShell(temp, (shell, workspace) =>
        {
            var tabs = shell.Tabs;
            var a = tabs.Open("a.txt").Value;
            var b = tabs.Open("b.txt").Value;

            Assert.IsTrue(Task.Run(() => workspace.Documents.Close(b.Open.Id)).Result.IsSuccess);
            ShellTesting.Settle(shell);

            CollectionAssert.AreEqual(new[] { a }, tabs.Tabs.ToList());
            Assert.AreSame(a, tabs.Active, "the neighbor of the closed active tab takes over");
            Assert.AreSame(a.Document, shell.Editor.Session!.Document);
            Assert.AreEqual("alpha", shell.Editor.TextArea.Document.Text);
            CollectionAssert.AreEqual(new[] { a.Header }, shell.Tabs.GetVisualDescendants().OfType<TabStripItem>().ToList());

            // Closed by the other client and opened again by the user before the UI thread has heard of the close.
            Assert.IsTrue(Task.Run(() => workspace.Documents.Close(a.Open.Id)).Result.IsSuccess);
            var reopened = tabs.Open("a.txt").Value;

            Assert.AreNotSame(a, reopened);
            CollectionAssert.AreEqual(new[] { reopened }, tabs.Tabs.ToList());
            ShellTesting.Settle(shell);
            CollectionAssert.AreEqual(new[] { reopened }, tabs.Tabs.ToList(), "the late notification of the old close removes nothing");
            Assert.AreSame(reopened, tabs.Active);
            Assert.IsFalse(reopened.Document.IsClosed);
            Assert.AreSame(reopened.Document, shell.Editor.Session!.Document);
        });
    }

    [TestMethod]
    public void WorkspaceClosedByAnotherClient_DropsEveryTabAndEmptiesTheEditor()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        temp.WriteText("b.txt", "beta");
        WithShell(temp, (shell, workspace) =>
        {
            var engine = ((App)Application.Current!).Engine;
            var tabs = shell.Tabs;
            tabs.Open("a.txt");
            var b = tabs.Open("b.txt").Value;
            Assert.IsTrue(b.Document.ApplyEdits(b.Document.Version, [TextEdit.Insert(0, "edited ")]).IsSuccess);

            Assert.IsTrue(Task.Run(() => engine.Workspaces.Close(DirtyClosePolicy.Discard)).Result.IsSuccess);
            ShellTesting.Settle(shell);

            Assert.IsEmpty(tabs.Tabs);
            Assert.IsNull(tabs.Active);
            Assert.IsNull(shell.Editor.Session);
            Assert.IsEmpty(shell.Tabs.GetVisualDescendants().OfType<TabStripItem>().ToList());
            Assert.AreEqual(ErrorCodes.InvalidState, tabs.Open("a.txt").Error!.Code, "without a workspace there is nothing to open");
        });
    }

    /// <summary>The tab's own flag and the marker on screen, after the UI thread has caught up with the core.</summary>
    private static void AssertDirty(ShellWindow shell, EditorTab tab, bool expected)
    {
        ShellTesting.Settle(shell);
        Assert.AreEqual(expected, tab.Document.IsDirty);
        Assert.AreEqual(expected, tab.IsDirty);
        Assert.AreEqual(expected, tab.DirtyMarker.IsEffectivelyVisible);
    }

    private static void WithShell(TempWorkspace temp, Action<ShellWindow, Workspace> body) =>
        WithShell(temp, (shell, workspace) =>
        {
            body(shell, workspace);
            return Task.CompletedTask;
        });

    /// <summary>Runs <paramref name="body"/> on the UI thread with the main window shown in front of a workspace on <paramref name="temp"/>.</summary>
    private static void WithShell(TempWorkspace temp, Func<ShellWindow, Workspace, Task> body) =>
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
            await body(shell, workspace);
            shell.Close();
        });
}

/// <summary>What the shell's UI tests share: showing the main window, settling its layout and clicking into it.</summary>
internal static class ShellTesting
{
    /// <summary>Shows the main window the desktop entry point creates.</summary>
    public static ShellWindow Launch(App app)
    {
        var shell = app.CreateMainWindow(new FakeShellDialogs());
        shell.Show();
        Settle(shell);
        return shell;
    }

    /// <summary>Runs what is queued on the UI thread and lays the window out, so bounds and visibility are current.</summary>
    public static void Settle(ShellWindow shell)
    {
        UiSession.Pump();
        shell.UpdateLayout();
        UiSession.Pump();
    }

    /// <summary>The texts below <paramref name="root"/> that are laid out but have no brush to be drawn with.</summary>
    public static IEnumerable<string> UnpaintedText(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text) && text.Foreground is null)
            .Select(text => text.Text!);

    /// <summary>A point of <paramref name="control"/> in window coordinates: its centre, or <paramref name="fromLeft"/> pixels from its left edge.</summary>
    public static Point PointIn(ShellWindow shell, Control control, double? fromLeft = null) =>
        control.TranslatePoint(new Point(fromLeft ?? control.Bounds.Width / 2, control.Bounds.Height / 2), shell)!.Value;

    public static void Click(ShellWindow shell, Control control, double? fromLeft = null)
    {
        Settle(shell);
        var point = PointIn(shell, control, fromLeft);
        shell.MouseDown(point, MouseButton.Left);
        shell.MouseUp(point, MouseButton.Left);
        Settle(shell);
    }
}
