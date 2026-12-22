using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Gerris.Core.Commands;
using Gerris.Core.Documents;
using Gerris.Desktop.Commands;
using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-297: Edit commands act on the focused control; a text box keeps its own clipboard and undo keys.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditCommandsTests
{
    [TestMethod]
    public void Cut_WithCommitMessageFocused_LeavesEditorTextAlone()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = app.CreateMainWindow(new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);
            var document = shell.Tabs.Open("a.txt").Value.Document;
            shell.Editor.Session!.SelectAll();
            var commitBox = ShowGitTabAndFindCommitBox(shell);
            commitBox.Focus();
            UiSession.Pump();
            Assert.AreSame(commitBox, TopLevel.GetTopLevel(shell)!.FocusManager!.GetFocusedElement(), "the commit box has the focus");

            var result = await engine.Commands.InvokeAsync(EditCommands.CutCommand, null, CommandContext.Desktop, CancellationToken.None);
            UiSession.Pump();

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("alpha", document.Current.Snapshot.GetText(), "cut went to the commit box, not the editor");
            shell.Close();
        });
    }

    [TestMethod]
    public void Undo_WithEditorFocusedAfterEdit_RevertsTheEdit()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = app.CreateMainWindow(new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);
            var document = shell.Tabs.Open("a.txt").Value.Document;
            shell.Editor.TextArea.Focus();
            UiSession.Pump();
            MakeDirty(document);
            Assert.IsTrue(shell.IsMenuEnabled(EditCommands.UndoCommand), "undo is enabled after an edit");

            var result = await engine.Commands.InvokeAsync(EditCommands.UndoCommand, null, CommandContext.Desktop, CancellationToken.None);
            UiSession.Pump();

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("alpha", document.Current.Snapshot.GetText());
            Assert.IsFalse(shell.IsMenuEnabled(EditCommands.UndoCommand), "undo is disabled when there is no more history");
            shell.Close();
        });
    }

    private static TextBox ShowGitTabAndFindCommitBox(ShellWindow shell)
    {
        var strip = shell.GetVisualDescendants().OfType<TabStrip>().Single(s => s.Items.OfType<TabStripItem>().Any(item => item.Name == "BottomTab-git"));
        strip.SelectedItem = strip.Items.OfType<TabStripItem>().Single(item => item.Name == "BottomTab-git");
        UiSession.Pump();
        return shell.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Commit message");
    }

    private static void MakeDirty(Document document)
    {
        var (version, _) = document.Current;
        Assert.IsTrue(document.ApplyEdits(version, [TextEdit.Insert(0, "x")]).IsSuccess);
        UiSession.Pump();
    }
}
