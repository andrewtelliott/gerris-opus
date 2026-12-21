using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Core.Commands;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Navigation;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-082: the back and forward history of caret positions. Going back or forward restores the file and the line and
/// column, files that no longer exist are skipped and named, and restoring a position records nothing.
/// </summary>
[TestClass]
public sealed class NavigationHistoryTests
{
    [TestMethod]
    public void Back_AfterRecord_ReturnsTheRecordedPositionAndKeepsTheCurrentOneForward()
    {
        var history = new NavigationHistory();
        history.Record(At("a.txt", 3, 4));

        var back = history.Back(At("b.txt", 10, 2), Exists);

        Assert.IsTrue(back.IsSuccess);
        Assert.AreEqual("a.txt:3:4", Describe(back.Value.Target));
        Assert.AreEqual(0, history.BackCount);
        Assert.AreEqual(1, history.ForwardCount);

        var forward = history.Forward(back.Value.Target, Exists);
        Assert.AreEqual("b.txt:10:2", Describe(forward.Value.Target));
    }

    [TestMethod]
    public void Record_AfterGoingBack_ClearsTheForwardHistory()
    {
        var history = new NavigationHistory();
        history.Record(At("a.txt"));
        history.Back(At("b.txt"), Exists);

        history.Record(At("c.txt"));

        Assert.AreEqual(0, history.ForwardCount);
    }

    [TestMethod]
    public void Record_BeyondCapacity_DropsTheOldestPosition()
    {
        var history = new NavigationHistory(capacity: 3);
        for (var line = 1; line <= 5; line++)
        {
            history.Record(At("a.txt", line));
        }

        Assert.AreEqual(3, history.BackCount);
        Assert.AreEqual("a.txt:5:1", Describe(history.Back(At("a.txt", 6), Exists).Value.Target));
        Assert.AreEqual("a.txt:4:1", Describe(history.Back(At("a.txt", 5), Exists).Value.Target));
        Assert.AreEqual("a.txt:3:1", Describe(history.Back(At("a.txt", 4), Exists).Value.Target));
        Assert.IsFalse(history.Back(At("a.txt", 3), Exists).IsSuccess, "line 1 and line 2 were dropped");
    }

    [TestMethod]
    public void Record_SameFileAndLineAsTheNewest_CollapsesToTheNewestColumn()
    {
        var history = new NavigationHistory();
        history.Record(At("a.txt", 3, 1));
        history.Record(At("a.txt", 3, 5));

        Assert.AreEqual(1, history.BackCount);
        Assert.AreEqual("a.txt:3:5", Describe(history.Back(At("b.txt"), Exists).Value.Target));
    }

    [TestMethod]
    public void Back_EntriesForMissingFiles_AreSkippedAndReportedAndTheEarlierPositionIsUsed()
    {
        var history = new NavigationHistory();
        history.Record(At("a.txt"));
        history.Record(At("b.txt"));
        history.Record(At("c.txt"));

        var back = history.Back(At("d.txt"), path => path.Value == "a.txt");

        Assert.IsTrue(back.IsSuccess);
        Assert.AreEqual("a.txt:1:1", Describe(back.Value.Target));
        CollectionAssert.AreEqual(new[] { "c.txt", "b.txt" }, back.Value.Skipped.Select(path => path.Value).ToList());
    }

    [TestMethod]
    public void Back_OnlyMissingFilesLeft_FailsNamingThemAndMovesNothing()
    {
        var history = new NavigationHistory();
        history.Record(At("b.txt"));

        var back = history.Back(At("d.txt"), _ => false);

        Assert.IsFalse(back.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, back.Error?.Code);
        StringAssert.Contains(back.Error?.Message, "b.txt");
        Assert.AreEqual(0, history.BackCount, "the missing entry is dropped from the history");
    }

    [TestMethod]
    public void Back_NothingRecorded_FailsWithNotFound()
    {
        var back = new NavigationHistory().Back(At("a.txt"), Exists);

        Assert.IsFalse(back.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, back.Error?.Code);
    }

    private static bool Exists(WorkspacePath _) => true;

    private static NavigationPosition At(string path, int line = 1, int column = 1) =>
        new(WorkspacePath.Parse(path, PathRules.Default), line, column);

    private static string Describe(NavigationPosition position) => $"{position.Path.Value}:{position.Line}:{position.Column}";
}

/// <summary>
/// G-082: the navigation commands on the open shell: they restore the file and caret line, a restore records nothing, a
/// deleted file is skipped, and the commands are registered as view commands.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class NavigationCommandsTests
{
    [TestMethod]
    public void Back_AfterOpeningAnotherFile_RestoresTheFileAndCaretLine()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\ntwo\nthree\nfour");
        temp.WriteText("b.txt", "bee");
        WithShell(temp, (shell, _) =>
        {
            shell.Tabs.Open("a.txt");
            ShellTesting.Settle(shell);
            shell.Editor.Session!.GoTo(3, 2);
            ShellTesting.Settle(shell);

            Assert.IsTrue(shell.Navigation.OpenNewLocation(WorkspacePath.Parse("b.txt", PathRules.Default)).IsSuccess);
            ShellTesting.Settle(shell);

            Assert.IsTrue(shell.Navigation.Back().IsSuccess);
            ShellTesting.Settle(shell);
            Assert.AreEqual("a.txt", shell.Tabs.Active?.Title);
            Assert.AreEqual(9, shell.Editor.Session!.Selection.Caret, "line 3, column 2 is offset 9");

            Assert.IsTrue(shell.Navigation.Forward().IsSuccess);
            ShellTesting.Settle(shell);
            Assert.AreEqual("b.txt", shell.Tabs.Active?.Title);
        });
    }

    [TestMethod]
    public void Forward_AfterANewLocation_HasNothingToRestore()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "a");
        temp.WriteText("b.txt", "b");
        temp.WriteText("c.txt", "c");
        WithShell(temp, (shell, _) =>
        {
            shell.Tabs.Open("a.txt");
            shell.Navigation.OpenNewLocation(WorkspacePath.Parse("b.txt", PathRules.Default));
            shell.Navigation.Back();
            shell.Navigation.OpenNewLocation(WorkspacePath.Parse("c.txt", PathRules.Default));

            Assert.IsFalse(shell.Navigation.Forward().IsSuccess);
        });
    }

    [TestMethod]
    public void Back_EarlierFileDeletedFromDisk_SkipsItAndNamesIt()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "a");
        temp.WriteText("b.txt", "b");
        temp.WriteText("c.txt", "c");
        WithShell(temp, async (shell, _) =>
        {
            shell.Tabs.Open("a.txt");
            shell.Navigation.OpenNewLocation(WorkspacePath.Parse("b.txt", PathRules.Default));
            var cTab = shell.Navigation.OpenNewLocation(WorkspacePath.Parse("c.txt", PathRules.Default)).Value;
            File.Delete(Path.Combine(temp.Root, "b.txt"));
            await shell.Tabs.CloseAsync(shell.Tabs.Tabs.Single(tab => tab.Title == "b.txt"));
            shell.Tabs.Activate(cTab);
            ShellTesting.Settle(shell);

            var back = shell.Navigation.Back();

            Assert.IsTrue(back.IsSuccess);
            Assert.AreEqual("a.txt", back.Value.Target.Path.Value);
            CollectionAssert.AreEqual(new[] { "b.txt" }, back.Value.Skipped.Select(path => path.Value).ToList());
        });
    }

    [TestMethod]
    public void Back_AfterRestoringAPosition_HasNoFurtherEntry()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "a");
        temp.WriteText("b.txt", "b");
        WithShell(temp, (shell, _) =>
        {
            shell.Tabs.Open("a.txt");
            shell.Navigation.OpenNewLocation(WorkspacePath.Parse("b.txt", PathRules.Default));

            Assert.IsTrue(shell.Navigation.Back().IsSuccess);
            Assert.IsFalse(shell.Navigation.Back().IsSuccess, "restoring a.txt recorded nothing");
        });
    }

    [TestMethod]
    public void NavigationCommands_AreRegisteredAsUiOnlyViewCommands()
    {
        using var temp = TempWorkspace.Create();
        WithShell(temp, (_, _) =>
        {
            var engine = ((App)Application.Current!).Engine;

            var back = engine.Commands.Find(ShellWindow.NavigateBackCommand);
            var forward = engine.Commands.Find(ShellWindow.NavigateForwardCommand);

            Assert.AreEqual(new CommandDescriptor(ShellWindow.NavigateBackCommand, "Navigate Back", "View", UiOnly: true), back);
            Assert.AreEqual(new CommandDescriptor(ShellWindow.NavigateForwardCommand, "Navigate Forward", "View", UiOnly: true), forward);
        });
    }

    [TestMethod]
    public void UserActivatesAnotherTab_RecordsTheLeftCaret_AndBackRestoresIt()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\ntwo\nthree\nfour");
        temp.WriteText("b.txt", "bee");
        WithShell(temp, (shell, _) =>
        {
            shell.Tabs.Open("b.txt");
            shell.Tabs.Open("a.txt");
            ShellTesting.Settle(shell);
            shell.Editor.Session!.GoTo(3, 2);

            ShellTesting.Click(shell, shell.Tabs.Tabs.Single(tab => tab.Title == "b.txt").Header);
            ShellTesting.Settle(shell);
            Assert.AreEqual("b.txt", shell.Tabs.Active?.Title);

            Assert.IsTrue(shell.Navigation.Back().IsSuccess);
            ShellTesting.Settle(shell);
            Assert.AreEqual("a.txt", shell.Tabs.Active?.Title);
            Assert.AreEqual(9, shell.Editor.Session!.Selection.Caret, "line 3, column 2 is offset 9");
        });
    }

    [TestMethod]
    public void GoToLineJump_RecordsTheCaretBeforeTheJump_AndBackAndForwardRestoreIt()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\ntwo\nthree\nfour");
        WithShell(temp, (shell, _) =>
        {
            shell.Tabs.Open("a.txt");
            ShellTesting.Settle(shell);
            shell.Editor.Session!.GoTo(3, 2);
            shell.Editor.GoToLinePrompt.ShowPrompt();
            ShellTesting.Settle(shell);
            shell.Editor.GoToLinePrompt.Input.Text = "1";
            PressEnter(shell);
            Assert.AreEqual(0, shell.Editor.Session!.Selection.Caret);

            Assert.IsTrue(shell.Navigation.Back().IsSuccess);
            Assert.AreEqual(9, shell.Editor.Session!.Selection.Caret, "the jump's origin is restored");

            Assert.IsTrue(shell.Navigation.Forward().IsSuccess);
            Assert.AreEqual(0, shell.Editor.Session!.Selection.Caret, "Forward restores the jump's target and records nothing");
        });
    }

    [TestMethod]
    public void UserActivatesAnotherTabAfterBack_ClearsTheForwardHistory()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one");
        temp.WriteText("b.txt", "bee");
        WithShell(temp, (shell, _) =>
        {
            shell.Tabs.Open("a.txt");
            Assert.IsTrue(shell.Navigation.OpenNewLocation(WorkspacePath.Parse("b.txt", PathRules.Default)).IsSuccess);
            Assert.IsTrue(shell.Navigation.Back().IsSuccess);
            ShellTesting.Settle(shell);

            ShellTesting.Click(shell, shell.Tabs.Tabs.Single(tab => tab.Title == "b.txt").Header);
            ShellTesting.Settle(shell);
            Assert.AreEqual("b.txt", shell.Tabs.Active?.Title);

            Assert.IsFalse(shell.Navigation.Forward().IsSuccess, "the new location cleared the forward entry");
        });
    }

    [TestMethod]
    public void NavigateBackCommand_NothingToRestore_ReturnsTheFailureToTheCaller()
    {
        using var temp = TempWorkspace.Create();
        WithShell(temp, async (_, _) =>
        {
            var result = await ((App)Application.Current!).Engine.Commands.InvokeAsync(
                ShellWindow.NavigateBackCommand, null, CommandContext.Desktop, CancellationToken.None);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ErrorCodes.InvalidState, result.Error?.Code);
        });
    }

    private static void PressEnter(ShellWindow shell)
    {
        shell.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        shell.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
    }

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

    private static void WithShell(TempWorkspace temp, Action<ShellWindow, Workspace> body) =>
        WithShell(temp, (shell, workspace) =>
        {
            body(shell, workspace);
            return Task.CompletedTask;
        });
}
