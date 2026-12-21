using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Gerris.Core.Commands;
using Gerris.Desktop.Git;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-233: the Git panel shows status, diffs and branches from real repositories, and its stage, unstage, commit and
/// branch actions invoke the shared Git commands. Refusals and missing repositories are shown as messages, never acted on.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class GitPanelTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    [TestMethod]
    public void Refresh_GroupsStagedUnstagedUntracked_FromRealRepository()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("a.txt", "two\n");
        temp.WriteText("b.txt", "new\n");
        Git(temp.Root, "add", "b.txt");
        temp.WriteText("c.txt", "untracked\n");

        WithShell(temp.Root, async (shell, engine) =>
        {
            await engine.Commands.InvokeAsync(GitPanel.RefreshCommand, null, CommandContext.Desktop, CancellationToken.None);
            await WaitUntilAsync(shell.Git, () => shell.Git.UntrackedKeys.Count > 0);

            CollectionAssert.AreEqual(new[] { "b.txt" }, shell.Git.StagedKeys.ToArray());
            CollectionAssert.AreEqual(new[] { "a.txt" }, shell.Git.UnstagedKeys.ToArray());
            CollectionAssert.AreEqual(new[] { "c.txt" }, shell.Git.UntrackedKeys.ToArray());
        });
    }

    [TestMethod]
    public void SelectUnstaged_ShowsChangedLines_InDiff()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("a.txt", "two\n");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.UnstagedKeys.Count > 0);
            shell.Git.SelectUnstaged("a.txt");
            await WaitUntilAsync(shell.Git, () => shell.Git.DiffLines.Count > 0);

            CollectionAssert.Contains(shell.Git.DiffLines.ToList(), "-one");
            CollectionAssert.Contains(shell.Git.DiffLines.ToList(), "+two");
        });
    }

    [TestMethod]
    public void StageButton_UntrackedSelected_StagesFile()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("c.txt", "untracked\n");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.UntrackedKeys.Count > 0);
            shell.Git.SelectUntracked("c.txt");
            shell.Git.StageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.StagedKeys.Count > 0);

            CollectionAssert.AreEqual(new[] { "c.txt" }, shell.Git.StagedKeys.ToArray());
        });
    }

    [TestMethod]
    public void UnstageButton_StagedSelected_RemovesFromIndex()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("b.txt", "new\n");
        Git(temp.Root, "add", "b.txt");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StagedKeys.Count > 0);
            shell.Git.SelectStaged("b.txt");
            shell.Git.UnstageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.StagedKeys.Count == 0);

            CollectionAssert.AreEqual(new[] { "b.txt" }, shell.Git.UntrackedKeys.ToArray());
        });
    }

    [TestMethod]
    public void CommitButton_StagedFileAndMessage_CreatesCommitAndClearsMessage()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("b.txt", "new\n");
        Git(temp.Root, "add", "b.txt");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StagedKeys.Count > 0);
            shell.Git.CommitMessage = "Add b";
            shell.Git.CommitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.CommitMessage.Length == 0);

            Assert.AreEqual("Add b", GitText(temp.Root, "log", "-1", "--format=%s").Trim());
            Assert.AreEqual(0, shell.Git.StagedKeys.Count);
        });
    }

    [TestMethod]
    public void CommitButton_NothingStaged_ShowsGitReasonAndKeepsMessage()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.SummaryText == "main");
            shell.Git.CommitMessage = "Nothing here";
            shell.Git.CommitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.MessageText.Length > 0);

            StringAssert.Contains(shell.Git.MessageText, "nothing", StringComparison.OrdinalIgnoreCase);
            Assert.AreEqual("Nothing here", shell.Git.CommitMessage);
        });
    }

    [TestMethod]
    public void CreateBranchThenSwitch_ChangesHead()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.BranchKeys.Count > 0);
            shell.Git.NewBranchName = "feature";
            shell.Git.CreateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.BranchKeys.Contains("feature"));

            shell.Git.SelectBranch("feature");
            shell.Git.SwitchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => GitText(temp.Root, "branch", "--show-current").Trim() == "feature");

            Assert.AreEqual("feature", GitText(temp.Root, "branch", "--show-current").Trim());
        });
    }

    [TestMethod]
    public void SwitchButton_DirtyConflict_ExplainsRefusalAndKeepsBranch()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        Git(temp.Root, "checkout", "-q", "-b", "other");
        temp.WriteText("a.txt", "other\n");
        Git(temp.Root, "commit", "-q", "-am", "other change");
        Git(temp.Root, "checkout", "-q", "main");
        temp.WriteText("a.txt", "dirty\n");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.BranchKeys.Contains("other"));
            shell.Git.SelectBranch("other");
            shell.Git.SwitchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.MessageText.Length > 0);

            StringAssert.Contains(shell.Git.MessageText, "would overwrite local changes");
            Assert.AreEqual("main", GitText(temp.Root, "branch", "--show-current").Trim());
        });
    }

    [TestMethod]
    public void Refresh_NotARepository_ShowsCalmStateWithoutError()
    {
        using var temp = TempWorkspace.Create();

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.SummaryText == "Not in a Git repository");

            Assert.AreEqual(string.Empty, shell.Git.MessageText);
            Assert.AreEqual(0, shell.Git.StagedKeys.Count);
        });
    }

    [TestMethod]
    public void Refresh_SubfolderWorkspace_ListsOnlyWorkspaceFiles()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("r.txt", "outside\n");
        temp.WriteText("sub/x.txt", "inside\n");

        WithShell(Path.Combine(temp.Root, "sub"), async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.UntrackedKeys.Count > 0);

            CollectionAssert.AreEqual(new[] { "x.txt" }, shell.Git.UntrackedKeys.ToArray());
        });
    }

    [TestMethod]
    public void ExternalIndexChange_RefreshesWithoutFilesChanged()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("b.txt", "new\n");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.UntrackedKeys.Contains("b.txt"));
            Git(temp.Root, "add", "b.txt");
            await WaitUntilAsync(shell.Git, () => shell.Git.StagedKeys.Contains("b.txt"));

            CollectionAssert.AreEqual(new[] { "b.txt" }, shell.Git.StagedKeys.ToArray());
        });
    }

    /// <summary>Creates a repository on <c>main</c> with one commit of <c>a.txt</c> and a local identity.</summary>
    private static void InitRepo(string root)
    {
        Git(root, "init", "-q", "-b", "main");
        Git(root, "config", "user.name", "Gerris Test");
        Git(root, "config", "user.email", "test@example.invalid");
        File.WriteAllText(Path.Combine(root, "a.txt"), "one\n");
        Git(root, "add", "a.txt");
        Git(root, "commit", "-q", "-m", "initial");
    }

    private static void Git(string workingDirectory, params string[] arguments) => GitText(workingDirectory, arguments);

    private static string GitText(string workingDirectory, params string[] arguments)
    {
        var result = new GitCli().RunAsync(arguments, workingDirectory, cancellationToken: CancellationToken.None).GetAwaiter().GetResult();
        Assert.IsTrue(result.IsSuccess, $"git {string.Join(' ', arguments)} could not run");
        Assert.AreEqual(0, result.Value.ExitCode, $"git {string.Join(' ', arguments)}: {result.Value.StandardError}");
        return result.Value.StandardOutput;
    }

    /// <summary>Waits until the panel applies a refresh and <paramref name="condition"/> holds, or fails at the bound.</summary>
    private static async Task WaitUntilAsync(GitPanel git, Func<bool> condition)
    {
        using var signal = new SemaphoreSlim(0);
        void OnApplied() => signal.Release();
        git.Applied += OnApplied;
        try
        {
            using var timeout = new CancellationTokenSource(WaitLimit);
            while (!condition())
            {
                await signal.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            git.Applied -= OnApplied;
        }
    }

    private static void WithShell(string workspaceRoot, Func<ShellWindow, GerrisEngine, Task> body) =>
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            Assert.IsTrue(engine.Workspaces.Open(workspaceRoot, watch: false).IsSuccess);
            await body(shell, engine);
            shell.Close();
        });
}
