using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gerris.Core.Commands;
using Gerris.Desktop.Appearance;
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
    public void SelectUnstaged_UnchangedDiffLine_IsPainted()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("a.txt", "one\ntwo\n");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.UnstagedKeys.Count > 0);
            shell.Git.SelectUnstaged("a.txt");
            await WaitUntilAsync(shell.Git, () => shell.Git.DiffLines.Any(line => line == " one"));
            shell.BottomPanel.Select("git");
            ShellTesting.Settle(shell);

            CollectionAssert.AreEqual(Array.Empty<string>(), ShellTesting.UnpaintedText(shell.Git).ToArray());
        });
    }

    [TestMethod]
    public void SelectUnstaged_DarkTheme_AddedLinePaintsWithDiffPalette()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("a.txt", "one\ntwo\n");

        WithShell(temp.Root, async (shell, _) =>
        {
            shell.BottomPanel.Select("git");
            ShellTesting.Settle(shell);
            shell.RequestedThemeVariant = ThemeVariant.Dark;
            ShellTesting.Settle(shell);
            await WaitUntilAsync(shell.Git, () => shell.Git.UnstagedKeys.Count > 0);
            shell.Git.SelectUnstaged("a.txt");
            await WaitUntilAsync(shell.Git, () => shell.Git.DiffLines.Any(line => line == "+two"));
            shell.BottomPanel.Select("git");
            ShellTesting.Settle(shell);

            var lines = shell.Git.DiffLines.ToList();
            var diff = shell.Git.GetVisualDescendants().OfType<ListBox>().Single(list => list.ItemCount == lines.Count);
            diff.ScrollIntoView(lines.IndexOf("+two"));
            ShellTesting.Settle(shell);

            var added = shell.Git.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "+two");
            var expected = (ISolidColorBrush)DiffPalette.BrushOf(DiffRole.Added, ThemeVariant.Dark);
            Assert.AreEqual(expected.Color, ((ISolidColorBrush)added.Foreground!).Color);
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
    public void CommitButton_NothingStaged_IsDisabledAndKeepsMessage()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.SummaryText == "Branch: main");
            shell.Git.CommitMessage = "Nothing here";

            Assert.IsFalse(shell.Git.CommitButton.IsEnabled);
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

            StringAssert.Contains(shell.Git.MessageText, "Git repository");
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

    [TestMethod]
    public void Actions_NoRepository_AreDisabled()
    {
        using var temp = TempWorkspace.Create();

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StatusLoaded);

            Assert.IsFalse(shell.Git.StageButton.IsEnabled);
            Assert.IsFalse(shell.Git.UnstageButton.IsEnabled);
            Assert.IsFalse(shell.Git.CommitButton.IsEnabled);
            Assert.IsFalse(shell.Git.SwitchButton.IsEnabled);
            Assert.IsFalse(shell.Git.CreateButton.IsEnabled);
        });
    }

    [TestMethod]
    public void Actions_CleanRepository_AreDisabledUntilTheyCanAct()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StatusLoaded);

            Assert.IsFalse(shell.Git.StageButton.IsEnabled);
            Assert.IsFalse(shell.Git.UnstageButton.IsEnabled);
            Assert.IsFalse(shell.Git.CommitButton.IsEnabled);
            Assert.IsFalse(shell.Git.SwitchButton.IsEnabled);
            Assert.IsFalse(shell.Git.CreateButton.IsEnabled);

            shell.Git.NewBranchName = "feature";
            Assert.IsTrue(shell.Git.CreateButton.IsEnabled);
        });
    }

    [TestMethod]
    public void Refresh_CleanRepository_ShowsWorkingTreeClean()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StatusLoaded);

            Assert.AreEqual("Working tree clean.", shell.Git.MessageText);
        });
    }

    [TestMethod]
    public void Refresh_UntrustedRepoWithFilter_OffersTrustWithoutRunningFilter()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        Git(temp.Root, "config", "filter.mark.clean", "sh -c 'touch filter-ran; cat'");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.TrustButton.IsVisible);

            Assert.IsTrue(shell.Git.MessageText.Contains("not trusted", StringComparison.Ordinal));
            Assert.IsFalse(shell.Git.StageButton.IsEnabled);
            Assert.IsFalse(File.Exists(Path.Combine(temp.Root, "filter-ran")));
        });
    }

    [TestMethod]
    public void TrustButton_AfterClick_GrantsTrustAndLoadsStatus()
    {
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        InitRepo(temp.Root);
        Git(temp.Root, "config", "filter.mark.clean", "sh -c 'touch filter-ran; cat'");

        UiSession.RunAsync(async () =>
        {
            // Trust is persisted under the engine's data directory; the desktop app engine has none, so this test builds its own.
            using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: data.Root));
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);

            await WaitUntilAsync(shell.Git, () => shell.Git.TrustButton.IsVisible);
            shell.Git.TrustButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => !shell.Git.TrustButton.IsVisible);

            Assert.AreEqual("Branch: main", shell.Git.SummaryText);
            Assert.AreEqual("Working tree clean.", shell.Git.MessageText);
            Assert.IsTrue(engine.IsTrusted(engine.Workspaces.Current!.Root));
            shell.Close();
        });
    }

    [TestMethod]
    public void StageButton_UntrustedRepoWithHooks_IsRefusedAndHooksDoNotRun()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Hooks are shell scripts; the test runs on Unix.");
        }
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("c.txt", "untracked\n");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.UntrackedKeys.Count > 0);
            InstallHooks(temp.Root, "post-index-change");
            shell.Git.SelectUntracked("c.txt");
            shell.Git.StageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.MessageText.Contains("not trusted", StringComparison.Ordinal));

            Assert.AreEqual(0, shell.Git.StagedKeys.Count);
            Assert.IsFalse(File.Exists(Path.Combine(temp.Root, "hook-ran")));
        });
    }

    [TestMethod]
    public void CommitButton_UntrustedRepoWithHooks_IsRefusedAndHooksDoNotRun()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Hooks are shell scripts; the test runs on Unix.");
        }
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("b.txt", "new\n");
        Git(temp.Root, "add", "b.txt");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StagedKeys.Count > 0);
            InstallHooks(temp.Root, "pre-commit");
            shell.Git.CommitMessage = "Add b";
            shell.Git.CommitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.MessageText.Contains("not trusted", StringComparison.Ordinal));

            Assert.AreEqual("initial", GitText(temp.Root, "log", "-1", "--format=%s").Trim());
            Assert.IsFalse(File.Exists(Path.Combine(temp.Root, "hook-ran")));
        });
    }

    [TestMethod]
    public void CreateButton_UntrustedRepoWithHooks_IsRefusedAndHooksDoNotRun()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Hooks are shell scripts; the test runs on Unix.");
        }
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StatusLoaded);
            InstallHooks(temp.Root, "reference-transaction");
            shell.Git.NewBranchName = "feature";
            shell.Git.CreateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.MessageText.Contains("not trusted", StringComparison.Ordinal));

            CollectionAssert.AreEqual(new[] { "main" }, shell.Git.BranchKeys.ToArray());
            Assert.IsFalse(File.Exists(Path.Combine(temp.Root, "hook-ran")));
        });
    }

    [TestMethod]
    public void SwitchButton_UntrustedRepoWithHooks_IsRefusedAndHooksDoNotRun()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Hooks are shell scripts; the test runs on Unix.");
        }
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        Git(temp.Root, "branch", "other");

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.BranchKeys.Count > 1);
            InstallHooks(temp.Root, "post-checkout");
            shell.Git.SelectBranch("other");
            shell.Git.SwitchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(shell.Git, () => shell.Git.MessageText.Contains("not trusted", StringComparison.Ordinal));

            Assert.AreEqual("main", GitText(temp.Root, "branch", "--show-current").Trim());
            Assert.IsFalse(File.Exists(Path.Combine(temp.Root, "hook-ran")));
        });
    }

    [TestMethod]
    public void MetadataChangedBurst_RefreshesOnce()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, _) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.StatusLoaded);
            var before = shell.Git.RefreshCount;
            for (var i = 0; i < 5; i++)
            {
                shell.Git.OnGitMetadataChanged();
            }
            await WaitUntilAsync(shell.Git, () => shell.Git.RefreshCount > before);
            UiSession.Pump();

            Assert.AreEqual(before + 1, shell.Git.RefreshCount);
        });
    }

    [TestMethod]
    public void WorkspaceClose_DisposesMetadataWatch()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        WithShell(temp.Root, async (shell, engine) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.MetadataWatchActive);
            Assert.IsTrue(engine.Workspaces.Close().IsSuccess);
            await WaitUntilAsync(shell.Git, () => !shell.Git.MetadataWatchActive);
        });
    }

    [TestMethod]
    public void EngineStage_ShowsInPanelWithoutManualRefresh()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);
        temp.WriteText("c.txt", "untracked\n");

        WithShell(temp.Root, async (shell, engine) =>
        {
            await WaitUntilAsync(shell.Git, () => shell.Git.UntrackedKeys.Count > 0);
            Assert.IsTrue((await GitIndex.StageAsync(engine.Git, temp.Root, ["c.txt"])).IsSuccess);
            await WaitUntilAsync(shell.Git, () => shell.Git.StagedKeys.Count > 0);

            CollectionAssert.AreEqual(new[] { "c.txt" }, shell.Git.StagedKeys.ToArray());
        });
    }

    /// <summary>Installs hooks that create <c>hook-ran</c> in the worktree when Git runs them. They are shell scripts, so Unix only.</summary>
    private static void InstallHooks(string root, params string[] names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(root, ".git", "hooks", name);
            File.WriteAllText(path, "#!/bin/sh\ntouch hook-ran\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [TestMethod]
    [TestCategory("UI")]
    public void Refresh_ChangesKeepArrivingDuringSlowStatus_StillAppliesAView()
    {
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        InitRepo(temp.Root);
        File.WriteAllText(temp.PathOf(".gitattributes"), "*.txt filter=slow\n");
        Git(temp.Root, "config", "filter.slow.clean", "sh -c 'sleep 1; cat'");
        Git(temp.Root, "add", ".gitattributes");
        Git(temp.Root, "commit", "-q", "-m", "slow filter");
        // Status re-runs the clean filter only for a file whose stat changed; a newer mtime makes it run.
        File.SetLastWriteTimeUtc(temp.PathOf("a.txt"), DateTime.UtcNow.AddMinutes(1));

        UiSession.RunAsync(async () =>
        {
            using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: data.Root));
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);
            var git = shell.Git;
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);
            await WaitUntilAsync(git, () => git.TrustButton.IsVisible);

            Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            var applied = false;
            void OnApplied() => applied |= !git.TrustButton.IsVisible;
            git.Applied += OnApplied;
            git.RequestRefresh();
            var stop = DateTime.UtcNow + WaitLimit;
            while (!applied && DateTime.UtcNow < stop)
            {
                // A change arrives on every turn of the UI loop while the slow status runs.
                git.OnGitMetadataChanged();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            git.Applied -= OnApplied;

            Assert.IsTrue(applied, "a status that is still running when more changes arrive was never applied");
            shell.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void Command_AfterSecondWindowCloses_StillAnswersForTheFirstWindow()
    {
        using var temp = TempWorkspace.Create();
        InitRepo(temp.Root);

        UiSession.RunAsync(async () =>
        {
            using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop));
            var first = new ShellWindow(engine, new FakeShellDialogs());
            first.Show();
            ShellTesting.Settle(first);
            var second = new ShellWindow(engine, new FakeShellDialogs());
            second.Show();
            ShellTesting.Settle(second);
            Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);
            await WaitUntilAsync(first.Git, () => first.Git.StatusLoaded);

            second.Close();
            var before = first.Git.RefreshCount;
            var result = await engine.Commands.InvokeAsync(GitPanel.RefreshCommand, null, CommandContext.Desktop, CancellationToken.None);

            Assert.IsTrue(result.IsSuccess, result.IsSuccess ? null : result.Error.Message);
            Assert.AreEqual(before + 1, first.Git.RefreshCount);
            first.Close();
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
