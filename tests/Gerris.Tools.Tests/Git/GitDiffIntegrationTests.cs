using System.Text;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>
/// G-226/G-227: staged, unstaged and commit diffs, and changed-file lists with per-path filters, read from real
/// temporary repositories. Output caps are reported explicitly.
/// </summary>
[TestClass]
public sealed class GitDiffIntegrationTests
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
    public async Task Patch_StagedAndUnstagedChanges_ReturnOnlyTheirOwnHunks()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("staged.txt", "one\n");
        workspace.WriteText("unstaged.txt", "one\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        workspace.WriteText("staged.txt", "one\ntwo\n");
        await GitAsync(workspace.Root, "add", "staged.txt");
        workspace.WriteText("unstaged.txt", "one\nthree\n");

        var staged = await PatchAsync(workspace.Root, GitDiffScope.Staged);
        var unstaged = await PatchAsync(workspace.Root, GitDiffScope.Unstaged);

        Assert.IsFalse(staged.Truncated);
        StringAssert.StartsWith(staged.Text, "diff --git a/staged.txt b/staged.txt\n");
        StringAssert.EndsWith(staged.Text, "@@ -1 +1,2 @@\n one\n+two\n");
        Assert.IsFalse(staged.Text.Contains("unstaged.txt", StringComparison.Ordinal));
        Assert.IsFalse(unstaged.Truncated);
        StringAssert.StartsWith(unstaged.Text, "diff --git a/unstaged.txt b/unstaged.txt\n");
        StringAssert.EndsWith(unstaged.Text, "@@ -1 +1,2 @@\n one\n+three\n");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Patch_CommitRevision_MatchesGitsOwnDiffBetweenParentAndCommit()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "one\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "first");
        workspace.WriteText("a.txt", "one\nfour\n");
        workspace.WriteText("b.txt", "b\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "second");
        var expected = await GitAsync(workspace.Root, "diff", "--no-color", "--no-ext-diff", "--no-textconv", "-M", "HEAD~1", "HEAD");

        var patch = await PatchAsync(workspace.Root, GitDiffScope.Commit, "HEAD");

        Assert.IsFalse(patch.Truncated);
        Assert.AreEqual(expected, patch.Text);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Patch_RootCommit_ShowsEveryFileAsNew()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("first.txt", "first\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "root");

        var patch = await PatchAsync(workspace.Root, GitDiffScope.Commit, "HEAD");

        StringAssert.StartsWith(patch.Text, "diff --git a/first.txt b/first.txt\nnew file mode 100644\n");
        StringAssert.EndsWith(patch.Text, "@@ -0,0 +1 @@\n+first\n");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Patch_OutputBeyondCap_IsTruncatedAndFlagged()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        var original = string.Concat(Enumerable.Range(0, 100).Select(i => $"line {i}\n"));
        workspace.WriteText("big.txt", original);
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        workspace.WriteText("big.txt", string.Concat(Enumerable.Range(0, 100).Select(i => $"changed {i}\n")));
        var full = await PatchAsync(workspace.Root, GitDiffScope.Unstaged);

        var capped = await PatchAsync(workspace.Root, GitDiffScope.Unstaged, maxOutputChars: 120);

        Assert.IsFalse(full.Truncated);
        Assert.IsTrue(capped.Truncated);
        Assert.AreEqual(120, capped.Text.Length);
        Assert.IsTrue(full.Text.StartsWith(capped.Text, StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Patch_OutputExactlyAtCap_IsNotTruncated()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "one\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        workspace.WriteText("a.txt", "one\ntwo\n");
        var full = await PatchAsync(workspace.Root, GitDiffScope.Unstaged);

        var exact = await PatchAsync(workspace.Root, GitDiffScope.Unstaged, maxOutputChars: full.Text.Length);

        Assert.IsFalse(exact.Truncated);
        Assert.AreEqual(full.Text, exact.Text);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task ChangedFiles_StagedUnstagedAndCommitWithRenameAndUnicode_ReportStatesAndOriginals()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("shared.txt", "one\n");
        workspace.WriteText("old name.txt", "line1\nline2\nline3\nline4\n");
        workspace.WriteText("日本語 メモ.txt", "u\n");
        workspace.WriteText("gone.txt", "x\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "mv", "old name.txt", "new 名前.txt");
        workspace.WriteText("shared.txt", "one\ntwo\n");
        await GitAsync(workspace.Root, "add", "shared.txt");
        workspace.WriteText("日本語 メモ.txt", "u\nv\n");
        File.Delete(workspace.PathOf("gone.txt"));

        var staged = await ChangedFilesAsync(workspace.Root, GitDiffScope.Staged);
        var unstaged = await ChangedFilesAsync(workspace.Root, GitDiffScope.Unstaged);

        Assert.IsFalse(staged.Truncated);
        CollectionAssert.AreEqual(
            new[]
            {
                new GitChangedFile(GitFileState.Renamed, "new 名前.txt", "old name.txt", 100),
                new GitChangedFile(GitFileState.Modified, "shared.txt"),
            },
            staged.Files.ToArray());
        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitChangedFile(GitFileState.Modified, "日本語 メモ.txt"),
                new GitChangedFile(GitFileState.Deleted, "gone.txt"),
            },
            unstaged.Files.ToArray());

        await GitAsync(workspace.Root, "commit", "-q", "-m", "rename");
        var commit = await ChangedFilesAsync(workspace.Root, GitDiffScope.Commit, "HEAD");

        CollectionAssert.AreEqual(
            new[]
            {
                new GitChangedFile(GitFileState.Renamed, "new 名前.txt", "old name.txt", 100),
                new GitChangedFile(GitFileState.Modified, "shared.txt"),
            },
            commit.Files.ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task ChangedFiles_PathFilters_SelectExactNamesWithSpacesAndUnicode()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("with space.txt", "a\n");
        workspace.WriteText("日本語 メモ.txt", "u\n");
        workspace.WriteText("plain.txt", "p\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        workspace.WriteText("with space.txt", "a\nb\n");
        workspace.WriteText("日本語 メモ.txt", "u\nv\n");
        workspace.WriteText("plain.txt", "p\nq\n");

        var selected = await ChangedFilesAsync(
            workspace.Root, GitDiffScope.Unstaged, paths: ["日本語 メモ.txt", "with space.txt"]);
        var glob = await ChangedFilesAsync(workspace.Root, GitDiffScope.Unstaged, paths: ["*.txt"]);

        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitChangedFile(GitFileState.Modified, "with space.txt"),
                new GitChangedFile(GitFileState.Modified, "日本語 メモ.txt"),
            },
            selected.Files.ToArray());
        Assert.IsEmpty(glob.Files);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Patch_PathFilter_ReturnsOnlyThatFilesPatch()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("with space.txt", "a\n");
        workspace.WriteText("日本語 メモ.txt", "u\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        workspace.WriteText("with space.txt", "a\nb\n");
        workspace.WriteText("日本語 メモ.txt", "u\nv\n");

        var patch = await PatchAsync(workspace.Root, GitDiffScope.Unstaged, paths: ["日本語 メモ.txt"]);

        StringAssert.StartsWith(patch.Text, "diff --git a/日本語 メモ.txt b/日本語 メモ.txt\n");
        StringAssert.EndsWith(patch.Text, "@@ -1 +1,2 @@\n u\n+v\n");
        Assert.IsFalse(patch.Text.Contains("with space.txt", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task ChangedFiles_OutputBeyondCap_KeepsWholeRecordsAndFlagsTruncation()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        var names = Enumerable.Range(0, 50).Select(i => $"f{i:00}.txt").ToArray();
        foreach (var name in names)
        {
            workspace.WriteText(name, "a\n");
        }

        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        foreach (var name in names)
        {
            workspace.WriteText(name, "a\nb\n");
        }

        var capped = await ChangedFilesAsync(workspace.Root, GitDiffScope.Unstaged, maxOutputChars: 100);

        Assert.IsTrue(capped.Truncated);
        Assert.IsTrue(capped.Files.Count is > 0 and < 50);
        CollectionAssert.AreEqual(
            names.Take(capped.Files.Count).Select(name => new GitChangedFile(GitFileState.Modified, name)).ToArray(),
            capped.Files.ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task ChangedFiles_EveryCapOnRenameFixture_ReturnsWholeRecordsOnly()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("old name.txt", "line1\nline2\nline3\nline4\n");
        workspace.WriteText("日本語 メモ.txt", "u\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "mv", "old name.txt", "new 名前.txt");
        workspace.WriteText("日本語 メモ.txt", "u\nv\n");
        await GitAsync(workspace.Root, "add", "-A");

        var full = await ChangedFilesAsync(workspace.Root, GitDiffScope.Staged);
        Assert.IsFalse(full.Truncated);

        // The full name-status output is about 60 characters, so this covers every cut point.
        for (var cap = 1; cap <= 64; cap++)
        {
            var capped = await ChangedFilesAsync(workspace.Root, GitDiffScope.Staged, maxOutputChars: cap);

            // A cut anywhere must leave a prefix of whole entries, never a half-read rename.
            CollectionAssert.AreEqual(full.Files.Take(capped.Files.Count).ToArray(), capped.Files.ToArray(), $"cap {cap}");
            Assert.IsTrue(capped.Truncated || capped.Files.Count == full.Files.Count, $"cap {cap}");
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task ChangedFiles_UnbornRepositoryAndRootCommit_ListEveryFileAsAdded()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a b.txt", "a\n");
        workspace.WriteText("c.txt", "c\n");
        await GitAsync(workspace.Root, "add", "-A");

        var staged = await ChangedFilesAsync(workspace.Root, GitDiffScope.Staged);

        CollectionAssert.AreEqual(
            new[] { new GitChangedFile(GitFileState.Added, "a b.txt"), new GitChangedFile(GitFileState.Added, "c.txt") },
            staged.Files.ToArray());

        await GitAsync(workspace.Root, "commit", "-q", "-m", "root");
        var commit = await ChangedFilesAsync(workspace.Root, GitDiffScope.Commit, "HEAD");

        CollectionAssert.AreEqual(
            new[] { new GitChangedFile(GitFileState.Added, "a b.txt"), new GitChangedFile(GitFileState.Added, "c.txt") },
            commit.Files.ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task ChangedFiles_MergeCommit_ComparesWithFirstParent()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("base.txt", "base\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "base");
        await GitAsync(workspace.Root, "checkout", "-q", "-b", "side");
        workspace.WriteText("side.txt", "s\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "side");
        await GitAsync(workspace.Root, "checkout", "-q", "main");
        workspace.WriteText("m.txt", "m\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "main");
        await GitAsync(workspace.Root, "merge", "-q", "--no-edit", "side");

        var files = await ChangedFilesAsync(workspace.Root, GitDiffScope.Commit, "HEAD");

        CollectionAssert.AreEqual(
            new[] { new GitChangedFile(GitFileState.Added, "side.txt") },
            files.Files.ToArray());
    }

    private static async Task<GitPatch> PatchAsync(
        string repository,
        GitDiffScope scope,
        string? revision = null,
        IReadOnlyList<string>? paths = null,
        int maxOutputChars = GitCli.DefaultMaxOutputChars)
    {
        var result = await GitDiff.PatchAsync(Git(), repository, scope, revision, paths, maxOutputChars);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        return result.Value;
    }

    private static async Task<GitChangedFiles> ChangedFilesAsync(
        string repository,
        GitDiffScope scope,
        string? revision = null,
        IReadOnlyList<string>? paths = null,
        int maxOutputChars = GitCli.DefaultMaxOutputChars)
    {
        var result = await GitDiff.ChangedFilesAsync(Git(), repository, scope, revision, paths, maxOutputChars);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        return result.Value;
    }

    private static GitCli Git() => new(environment: GitEnvironment);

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
