using System.Text;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-225: status of real temporary repositories, read from Git's porcelain v2 output.</summary>
[TestClass]
public sealed class GitStatusIntegrationTests
{
    /// <summary>Isolates the runs from the user's and the machine's Git configuration and from an enclosing Git process.</summary>
    private static readonly Dictionary<string, string?> GitEnvironment = new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_DIR"] = null,
        ["GIT_WORK_TREE"] = null,
        ["GIT_INDEX_FILE"] = null,
    };

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Status_StagedUnstagedUntrackedAndRenamedFiles_AreReported()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("staged.txt", "one\n");
        workspace.WriteText("unstaged.txt", "one\n");
        workspace.WriteText("both.txt", "one\n");
        workspace.WriteText("gone.txt", "x\n");
        workspace.WriteText("old/name.txt", "line1\nline2\nline3\n");
        workspace.WriteText("with space.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        var head = (await GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();

        workspace.WriteText("staged.txt", "one\ntwo\n");
        await GitAsync(workspace.Root, "add", "staged.txt");
        workspace.WriteText("unstaged.txt", "one\ntwo\n");
        workspace.WriteText("both.txt", "one\ntwo\n");
        await GitAsync(workspace.Root, "add", "both.txt");
        workspace.WriteText("both.txt", "one\ntwo\nthree\n");
        File.Delete(workspace.PathOf("gone.txt"));
        workspace.CreateDirectory("new dir");
        await GitAsync(workspace.Root, "mv", "old/name.txt", "new dir/renamed name.txt");
        workspace.WriteText("with space.txt", "a\nb\n");
        workspace.WriteText("日本語 メモ.txt", "u\n");
        await GitAsync(workspace.Root, "add", "日本語 メモ.txt");
        workspace.WriteText("🦀.txt", "c\n");
        workspace.WriteText("notes/new file.txt", "n\n");

        var status = await StatusAsync(workspace.Root);

        Assert.AreEqual(new GitBranchStatus(head, "main", null, null, null), status.Branch);
        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitStatusEntry(GitStatusEntryKind.Changed, "staged.txt", GitFileState.Modified, GitFileState.Unmodified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "unstaged.txt", GitFileState.Unmodified, GitFileState.Modified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "both.txt", GitFileState.Modified, GitFileState.Modified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "gone.txt", GitFileState.Unmodified, GitFileState.Deleted),
                new GitStatusEntry(
                    GitStatusEntryKind.RenamedOrCopied, "new dir/renamed name.txt", GitFileState.Renamed, GitFileState.Unmodified,
                    "old/name.txt", 100),
                new GitStatusEntry(GitStatusEntryKind.Changed, "with space.txt", GitFileState.Unmodified, GitFileState.Modified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "日本語 メモ.txt", GitFileState.Added, GitFileState.Unmodified),
                new GitStatusEntry(GitStatusEntryKind.Untracked, "🦀.txt"),
                new GitStatusEntry(GitStatusEntryKind.Untracked, "notes/new file.txt"),
            },
            status.Entries.ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "staged.txt", "both.txt", "new dir/renamed name.txt", "日本語 メモ.txt" },
            status.Entries.Where(e => e.IsStaged).Select(e => e.Path).ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "unstaged.txt", "both.txt", "gone.txt", "with space.txt" },
            status.Entries.Where(e => e.IsUnstaged).Select(e => e.Path).ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Status_NewRepositoryThenDetachedHead_ReportsInitialAndDetachedBranchStates()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "trunk");

        var initial = await StatusAsync(workspace.Root);

        Assert.AreEqual(new GitBranchStatus(null, "trunk", null, null, null), initial.Branch);
        Assert.IsEmpty(initial.Entries);

        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "checkout", "-q", "--detach");
        var head = (await GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();

        var detached = await StatusAsync(workspace.Root);

        Assert.AreEqual(new GitBranchStatus(head, null, null, null, null), detached.Branch);
        Assert.IsEmpty(detached.Entries);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Status_CloneAheadOfUpstream_ReportsUpstreamAndCounts()
    {
        using var workspace = TempWorkspace.Create();
        var origin = workspace.CreateDirectory("origin");
        await GitAsync(origin, "init", "-q", "-b", "main");
        workspace.WriteText("origin/a.txt", "a\n");
        await GitAsync(origin, "add", "-A");
        await GitAsync(origin, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "clone", "-q", origin, "clone");
        var clone = workspace.PathOf("clone");
        workspace.WriteText("clone/a.txt", "a\nb\n");
        await GitAsync(clone, "commit", "-q", "-am", "local");
        workspace.WriteText("origin/b.txt", "b\n");
        await GitAsync(origin, "add", "-A");
        await GitAsync(origin, "commit", "-q", "-m", "remote");
        await GitAsync(clone, "fetch", "-q");

        var status = await StatusAsync(clone);

        Assert.AreEqual("main", status.Branch.Head);
        Assert.AreEqual("origin/main", status.Branch.Upstream);
        Assert.AreEqual(1, status.Branch.Ahead);
        Assert.AreEqual(1, status.Branch.Behind);
        Assert.IsEmpty(status.Entries);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Status_MergeConflict_ReportsUnmergedEntry()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("shared file.txt", "base\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "base");
        await GitAsync(workspace.Root, "checkout", "-q", "-b", "other");
        workspace.WriteText("shared file.txt", "theirs\n");
        await GitAsync(workspace.Root, "commit", "-q", "-am", "theirs");
        await GitAsync(workspace.Root, "checkout", "-q", "main");
        workspace.WriteText("shared file.txt", "ours\n");
        await GitAsync(workspace.Root, "commit", "-q", "-am", "ours");
        await RunGitAsync(workspace.Root, expectedExitCode: 1, "merge", "other");

        var status = await StatusAsync(workspace.Root);

        CollectionAssert.AreEqual(
            new[] { new GitStatusEntry(GitStatusEntryKind.Unmerged, "shared file.txt", GitFileState.Unmerged, GitFileState.Unmerged) },
            status.Entries.ToArray());
    }

    private static async Task<GitStatus> StatusAsync(string repository)
    {
        var parsed = GitStatusParser.Parse(await GitAsync(repository, [.. GitStatusParser.StatusArguments]));
        Assert.IsTrue(parsed.IsSuccess, parsed.ToString());
        return parsed.Value;
    }

    private static Task<string> GitAsync(string workingDirectory, params string[] arguments) =>
        RunGitAsync(workingDirectory, expectedExitCode: 0, arguments);

    private static async Task<string> RunGitAsync(string workingDirectory, int expectedExitCode, params string[] arguments)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec("git", ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", .. arguments], workingDirectory, GitEnvironment),
            chunk => (chunk.Stream == OutputStream.Stdout ? stdout : stderr).Append(chunk.Text),
            cancellationToken: timeout.Token);

        var command = string.Join(' ', arguments);
        Assert.IsTrue(result.IsSuccess, $"git {command}: {result}");
        Assert.IsFalse(result.Value.Cancelled, $"git {command} timed out.");
        Assert.AreEqual(expectedExitCode, result.Value.ExitCode, $"git {command}: {stderr}");
        return stdout.ToString();
    }
}
