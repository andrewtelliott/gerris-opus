using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Commands;
using Gerris.Desktop.Search;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-090: the search panel finds text in the workspace, opens a result at its exact match, stops pending pages on
/// cancel, and replaces only from a preview that still matches the query and replacement shown.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class SearchPanelTests
{
    [TestMethod]
    public void ResultSelection_NavigatesToExactMatch_SelectsOnlyThatMatch()
    {
        using var temp = TempWorkspace.Create();
        const string text = "x needle y\nneedle again\n";
        temp.WriteText("a.txt", "alpha\n");
        temp.WriteText("b.txt", text);
        WithShell(temp, async (shell, _) =>
        {
            shell.Search.Query.Text = "needle";
            await shell.Search.SearchAsync();

            var start = text.LastIndexOf("needle", StringComparison.Ordinal);
            var row = shell.Search.Rows.Single(r => r.Path == "b.txt" && r.Range?.Start == start);
            shell.Search.Results.SelectedItem = row;

            var session = shell.Editor.Session!;
            Assert.AreEqual(text, DocumentText(session.Document), "the result opens its own file");
            Assert.AreEqual(start, session.Selection.Start);
            Assert.AreEqual(start + "needle".Length, session.Selection.End);
        });
    }

    [TestMethod]
    public void CancelSearch_BeforeFirstPage_AddsNoResults()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle\n");
        WithShell(temp, async (shell, _) =>
        {
            shell.Search.Query.Text = "needle";
            var pending = shell.Search.SearchAsync();
            shell.Search.Cancel();
            await pending;

            Assert.AreEqual(SearchState.Cancelled, shell.Search.State);
            Assert.AreEqual(0, shell.Search.Rows.Count);
        });
    }

    [TestMethod]
    public void CancelSearch_DuringShowMore_StopsLoadingPages()
    {
        using var temp = TempWorkspace.Create();
        for (var i = 0; i < SearchPanel.FilesPerPage + 10; i++)
        {
            temp.WriteText($"f{i:D3}.txt", "needle\n");
        }

        WithShell(temp, async (shell, _) =>
        {
            shell.Search.Query.Text = "needle";
            await shell.Search.SearchAsync();
            Assert.IsTrue(shell.Search.HasMore, "the first page leaves files to search");
            var shown = shell.Search.Rows.Count;

            var more = shell.Search.ShowMoreAsync();
            shell.Search.Cancel();
            await more;

            Assert.AreEqual(SearchState.Cancelled, shell.Search.State);
            Assert.AreEqual(shown, shell.Search.Rows.Count, "no rows arrive after the cancel");
        });
    }

    [TestMethod]
    public void Apply_WithoutCurrentPreview_ReplacesNothing()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle one\n");
        WithShell(temp, async (shell, workspace) =>
        {
            shell.Search.Query.Text = "needle";
            shell.Search.Replacement.Text = "pin";
            Assert.IsFalse(shell.Search.ApplyButton.IsEnabled);

            await shell.Search.ApplyAsync();

            Assert.AreEqual("needle one\n", DocumentText(OpenFile(workspace, "a.txt")));
        });
    }

    [TestMethod]
    public void Apply_AfterReplacementChanged_RequiresNewPreview()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle one\n");
        WithShell(temp, async (shell, workspace) =>
        {
            shell.Search.Query.Text = "needle";
            shell.Search.Replacement.Text = "pin";
            await shell.Search.PreviewAsync();
            Assert.IsTrue(shell.Search.ApplyButton.IsEnabled, shell.Search.Message.Text);

            shell.Search.Replacement.Text = "other";
            Assert.IsFalse(shell.Search.CanApply, "a changed replacement makes the preview stale");
            Assert.IsFalse(shell.Search.ApplyButton.IsEnabled, "a changed replacement drops the preview");
            await shell.Search.ApplyAsync();
            Assert.AreEqual("needle one\n", DocumentText(OpenFile(workspace, "a.txt")));

            shell.Search.Replacement.Text = "pin";
            await shell.Search.PreviewAsync();
            await shell.Search.ApplyAsync();
            Assert.AreEqual("pin one\n", DocumentText(OpenFile(workspace, "a.txt")));
        });
    }

    [TestMethod]
    public void Apply_AfterPreviewedTextEdited_ConflictsAndReplacesNothing()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle one\n");
        WithShell(temp, async (shell, workspace) =>
        {
            shell.Search.Query.Text = "needle";
            shell.Search.Replacement.Text = "pin";
            await shell.Search.PreviewAsync();

            var document = OpenFile(workspace, "a.txt");
            Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "edit ")]).IsSuccess);
            await shell.Search.ApplyAsync();

            Assert.AreEqual("edit needle one\n", DocumentText(document));
            Assert.IsFalse(shell.Search.ApplyButton.IsEnabled, "a conflicting preview is discarded");
            Assert.IsTrue(shell.Search.Message.Text!.StartsWith("The text changed", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public void DocumentResult_EditAboveMatch_SelectsMovedMatch()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle here\n");
        WithShell(temp, async (shell, workspace) =>
        {
            shell.Tabs.Open("a.txt");
            shell.Search.Scope.SelectedIndex = (int)SearchScope.Document;
            shell.Search.Query.Text = "needle";
            await shell.Search.SearchAsync();

            var document = OpenFile(workspace, "a.txt");
            Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "edit ")]).IsSuccess);
            shell.Search.Results.SelectedItem = shell.Search.Rows.Single(r => r.Range is not null);

            var session = shell.Editor.Session!;
            Assert.AreEqual(5, session.Selection.Start, "the match moved five units and is selected where it now is");
            Assert.AreEqual(11, session.Selection.End);
        });
    }

    [TestMethod]
    public void DocumentResult_TextReplacedAfterSearch_ReportsChangedFileAndSelectsNothing()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle here\n");
        WithShell(temp, async (shell, workspace) =>
        {
            shell.Tabs.Open("a.txt");
            shell.Search.Scope.SelectedIndex = (int)SearchScope.Document;
            shell.Search.Query.Text = "needle";
            await shell.Search.SearchAsync();

            var document = OpenFile(workspace, "a.txt");
            var length = DocumentText(document).Length;
            Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, length), "nothing here\n")]).IsSuccess);
            shell.Search.Results.SelectedItem = shell.Search.Rows.Single(r => r.Range is not null);

            var session = shell.Editor.Session!;
            Assert.AreEqual("The file changed; search again.", shell.Search.Message.Text);
            Assert.AreEqual((0, 0), (session.Selection.Start, session.Selection.End), "nothing is selected when the match is gone");
        });
    }

    [TestMethod]
    public void DocumentResult_OtherTabActive_ActivatesRowDocument()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle\n");
        temp.WriteText("b.txt", "other\n");
        WithShell(temp, async (shell, _) =>
        {
            shell.Tabs.Open("a.txt");
            shell.Search.Scope.SelectedIndex = (int)SearchScope.Document;
            shell.Search.Query.Text = "needle";
            await shell.Search.SearchAsync();

            shell.Tabs.Open("b.txt");
            shell.Search.Results.SelectedItem = shell.Search.Rows.Single(r => r.Range is not null);

            var session = shell.Editor.Session!;
            Assert.AreEqual("a.txt", shell.Tabs.Active!.Open.Location.Relative.Value);
            Assert.AreEqual("needle\n", DocumentText(session.Document));
            Assert.AreEqual((0, 6), (session.Selection.Start, session.Selection.End));
        });
    }

    [TestMethod]
    public void Preview_ListsEachReplacement_RowsMatchStagedEdits()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "needle one\nneedle two\n");
        temp.WriteText("b.txt", "needle\n");
        WithShell(temp, async (shell, _) =>
        {
            shell.Search.Query.Text = "needle";
            shell.Search.Replacement.Text = "pin";
            await shell.Search.PreviewAsync();

            var items = shell.Search.Rows.Where(r => r.Range is not null).ToList();
            CollectionAssert.AreEqual(new[] { "1: needle -> pin", "2: needle -> pin", "1: needle -> pin" }, items.Select(r => r.Text).ToArray());
            CollectionAssert.AreEqual(new[] { "a.txt", "a.txt", "b.txt" }, items.Select(r => r.Path).ToArray());
            Assert.IsTrue(items.All(r => r.MatchText == "needle"), "each row carries the text it replaces");
            Assert.AreEqual(2, shell.Search.Rows.Count(r => r.Range is null), "one header per file");

            shell.Search.Results.SelectedItem = items[1];
            var session = shell.Editor.Session!;
            Assert.AreEqual("a.txt", shell.Tabs.Active!.Open.Location.Relative.Value);
            Assert.AreEqual((11, 17), (session.Selection.Start, session.Selection.End), "a preview row opens at its replacement");
        });
    }

    [TestMethod]
    public void Preview_ManyReplacements_ListsBoundedRowsAndCountsTheRest()
    {
        using var temp = TempWorkspace.Create();
        const int extra = 5;
        temp.WriteText("a.txt", string.Concat(Enumerable.Repeat("needle\n", SearchPanel.MaxPreviewRows + extra)));
        WithShell(temp, async (shell, _) =>
        {
            shell.Search.Query.Text = "needle";
            shell.Search.Replacement.Text = "pin";
            await shell.Search.PreviewAsync();

            Assert.AreEqual(SearchPanel.MaxPreviewRows, shell.Search.Rows.Count(r => r.Range is not null));
            Assert.AreEqual($"… {extra} more replacements not listed", shell.Search.Rows[^1].Text);
            Assert.AreEqual($"Showing {SearchPanel.MaxPreviewRows} of {SearchPanel.MaxPreviewRows + extra} replacements.", shell.Search.Status.Text);
        });
    }

    [TestMethod]
    public void ShortcutCommandShiftF_OpensSearchTabAndFocusesQuery()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            var modifiers = (RawInputModifiers)(int)(app.PlatformSettings!.HotkeyConfiguration.CommandModifiers | KeyModifiers.Shift);

            shell.KeyPress(Key.F, modifiers, PhysicalKey.None, null);
            ShellTesting.Settle(shell);

            Assert.IsTrue(shell.BottomPanel.IsVisible);
            Assert.AreEqual("search", shell.BottomPanel.SelectedId);
            Assert.IsTrue(shell.Search.Query.IsFocused, "typing goes to the query");
        });
    }

    [TestMethod]
    public void ShortcutMap_CommandShiftF_BindsFindInFiles()
    {
        var map = ShortcutMap.Defaults(KeyModifiers.Meta);

        Assert.AreEqual(ShellWindow.FindInFilesCommand, map.CommandFor(Key.F, KeyModifiers.Meta | KeyModifiers.Shift));
    }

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

    private static Document OpenFile(Workspace workspace, string path) => workspace.Documents.Open(path).Value.Document;

    private static string DocumentText(Document document)
    {
        using var snapshot = document.CaptureSnapshot();
        return snapshot.Text.GetText();
    }
}
