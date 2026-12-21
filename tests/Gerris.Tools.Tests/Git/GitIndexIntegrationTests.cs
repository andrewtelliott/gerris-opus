using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-230: staging and unstaging selected paths of real temporary repositories.</summary>
[TestClass]
public sealed class GitIndexIntegrationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stage_SelectedPath_UpdatesIndexOnly_OtherChangesStayUntouched()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"), ("b.txt", "one\n"), ("c.txt", "one\n"));
        workspace.WriteText("a.txt", "two\n");
        workspace.WriteText("b.txt", "two\n");
        workspace.WriteText("d.txt", "new\n");
        File.Delete(workspace.PathOf("c.txt"));

        var result = await GitIndex.StageAsync(GitTestRepositories.Cli(), workspace.Root, ["a.txt"]);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        var status = await GitTestRepositories.StatusAsync(workspace.Root);
        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitStatusEntry(GitStatusEntryKind.Changed, "a.txt", GitFileState.Modified, GitFileState.Unmodified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "b.txt", GitFileState.Unmodified, GitFileState.Modified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "c.txt", GitFileState.Unmodified, GitFileState.Deleted),
                new GitStatusEntry(GitStatusEntryKind.Untracked, "d.txt"),
            },
            status.Entries.ToArray());
        Assert.AreEqual("two\n", File.ReadAllText(workspace.PathOf("b.txt")));
        Assert.IsFalse(File.Exists(workspace.PathOf("c.txt")));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stage_DeletedFile_StagesTheRemoval()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("gone.txt", "x\n"));
        File.Delete(workspace.PathOf("gone.txt"));

        var result = await GitIndex.StageAsync(GitTestRepositories.Cli(), workspace.Root, ["gone.txt"]);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        var status = await GitTestRepositories.StatusAsync(workspace.Root);
        CollectionAssert.AreEqual(
            new[] { new GitStatusEntry(GitStatusEntryKind.Changed, "gone.txt", GitFileState.Deleted, GitFileState.Unmodified) },
            status.Entries.ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stage_NamesWithGlobCharactersSpacesAndUnicode_StageOnlyTheLiteralPath()
    {
        using var workspace = TempWorkspace.Create();
        var names = new[] { "a*.txt", "ab.txt", "a [1].txt", "a 1.txt", "sp ü 日.txt" };
        await GitTestRepositories.InitWithCommitAsync(workspace, names.Select(name => (name, "one\n")).ToArray());
        foreach (var name in names)
        {
            workspace.WriteText(name, "two\n");
        }

        var result = await GitIndex.StageAsync(GitTestRepositories.Cli(), workspace.Root, ["a*.txt", "a [1].txt", "sp ü 日.txt"]);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        var staged = await GitTestRepositories.GitAsync(workspace.Root, "diff", "--cached", "--name-only", "-z");
        CollectionAssert.AreEquivalent(
            new[] { "a*.txt", "a [1].txt", "sp ü 日.txt" },
            staged.Split('\0', StringSplitOptions.RemoveEmptyEntries));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Unstage_SelectedPath_KeepsOtherStagedChangesAndTheWorkingTree()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"), ("b.txt", "one\n"));
        workspace.WriteText("a.txt", "two\n");
        workspace.WriteText("b.txt", "two\n");
        await GitTestRepositories.GitAsync(workspace.Root, "add", "-A");

        var result = await GitIndex.UnstageAsync(GitTestRepositories.Cli(), workspace.Root, ["a.txt"]);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        var status = await GitTestRepositories.StatusAsync(workspace.Root);
        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitStatusEntry(GitStatusEntryKind.Changed, "a.txt", GitFileState.Unmodified, GitFileState.Modified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "b.txt", GitFileState.Modified, GitFileState.Unmodified),
            },
            status.Entries.ToArray());
        Assert.AreEqual("two\n", File.ReadAllText(workspace.PathOf("a.txt")));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Unstage_InRepositoryWithoutCommits_RemovesThePathFromTheIndex()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("first.txt", "1\n");
        workspace.WriteText("second.txt", "2\n");
        await GitTestRepositories.GitAsync(workspace.Root, "add", "-A");

        var result = await GitIndex.UnstageAsync(GitTestRepositories.Cli(), workspace.Root, ["first.txt"]);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        var status = await GitTestRepositories.StatusAsync(workspace.Root);
        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitStatusEntry(GitStatusEntryKind.Changed, "second.txt", GitFileState.Added, GitFileState.Unmodified),
                new GitStatusEntry(GitStatusEntryKind.Untracked, "first.txt"),
            },
            status.Entries.ToArray());
        Assert.AreEqual("1\n", File.ReadAllText(workspace.PathOf("first.txt")));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stage_PathGitDoesNotKnow_ReturnsNotFound()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));

        var result = await GitIndex.StageAsync(GitTestRepositories.Cli(), workspace.Root, ["missing.txt"]);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, result.Error!.Code);
        Assert.AreEqual("path_not_found", result.Error.Details!["reason"]);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("")]
    [DataRow("a\0b")]
    public async Task Stage_EmptyOrNulPath_ReturnsInvalidArgument(string path)
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitIndex.StageAsync(GitTestRepositories.Cli(), workspace.Root, [path]);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stage_EmptySelection_ReturnsInvalidArgument()
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitIndex.StageAsync(GitTestRepositories.Cli(), workspace.Root, []);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }
}
