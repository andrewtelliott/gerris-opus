using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-232: commit metadata and paginated history of real temporary repositories.</summary>
[TestClass]
public sealed class GitHistoryIntegrationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Read_CommitMetadata_MatchesTheFixture()
    {
        using var workspace = TempWorkspace.Create();
        var first = GitTestRepositories.IdentityEnvironment();
        first["GIT_AUTHOR_NAME"] = "Ada Author";
        first["GIT_AUTHOR_EMAIL"] = "ada@example.invalid";
        first["GIT_AUTHOR_DATE"] = "2024-02-03T04:05:06+02:00";
        first["GIT_COMMITTER_NAME"] = "Grace Committer";
        first["GIT_COMMITTER_EMAIL"] = "grace@example.invalid";
        first["GIT_COMMITTER_DATE"] = "2024-02-04T10:11:12-05:00";
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "one\n");
        await GitTestRepositories.GitAsync(workspace.Root, "add", "-A");
        await GitTestRepositories.RunGitAsync(workspace.Root, first, "commit", "-q", "-m", "Subject line\n\nBody text");
        var firstHash = (await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();
        workspace.WriteText("a.txt", "two\n");
        await GitTestRepositories.GitAsync(workspace.Root, "commit", "-q", "-am", "Second");
        var secondHash = (await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();

        var page = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, null, 0, 10);

        Assert.IsTrue(page.IsSuccess, page.ToString());
        Assert.IsFalse(page.Value.HasMore);
        Assert.AreEqual(2, page.Value.Commits.Count);
        var second = page.Value.Commits[0];
        Assert.AreEqual(secondHash, second.Hash);
        CollectionAssert.AreEqual(new[] { firstHash }, second.Parents.ToArray());
        Assert.AreEqual("Second", second.Subject);

        var initial = page.Value.Commits[1];
        Assert.AreEqual(firstHash, initial.Hash);
        CollectionAssert.AreEqual(Array.Empty<string>(), initial.Parents.ToArray());
        Assert.AreEqual("Subject line", initial.Subject);
        Assert.AreEqual("Subject line\n\nBody text", initial.Message);
        Assert.AreEqual("Ada Author", initial.Author.Name);
        Assert.AreEqual("ada@example.invalid", initial.Author.Email);
        Assert.AreEqual(DateTimeOffset.Parse("2024-02-03T04:05:06+02:00"), initial.Author.Date);
        Assert.AreEqual(TimeSpan.FromHours(2), initial.Author.Date.Offset);
        Assert.AreEqual("Grace Committer", initial.Committer.Name);
        Assert.AreEqual("grace@example.invalid", initial.Committer.Email);
        Assert.AreEqual(DateTimeOffset.Parse("2024-02-04T10:11:12-05:00"), initial.Committer.Date);
        Assert.AreEqual(TimeSpan.FromHours(-5), initial.Committer.Date.Offset);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Read_Pages_CoverTheHistoryNewestFirstWithoutOverlap()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");
        var hashes = new List<string>();
        for (var number = 1; number <= 5; number++)
        {
            await GitTestRepositories.GitAsync(workspace.Root, "commit", "-q", "--allow-empty", "-m", $"c{number}");
            hashes.Add((await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim());
        }

        var git = GitTestRepositories.Cli();
        var first = await GitHistory.ReadAsync(git, workspace.Root, null, 0, 2);
        var second = await GitHistory.ReadAsync(git, workspace.Root, null, 2, 2);
        var third = await GitHistory.ReadAsync(git, workspace.Root, null, 4, 2);
        var beyond = await GitHistory.ReadAsync(git, workspace.Root, null, 6, 2);

        Assert.IsTrue(first.IsSuccess && second.IsSuccess && third.IsSuccess && beyond.IsSuccess);
        CollectionAssert.AreEqual(new[] { "c5", "c4" }, first.Value.Commits.Select(c => c.Subject).ToArray());
        Assert.IsTrue(first.Value.HasMore);
        CollectionAssert.AreEqual(new[] { "c3", "c2" }, second.Value.Commits.Select(c => c.Subject).ToArray());
        Assert.IsTrue(second.Value.HasMore);
        CollectionAssert.AreEqual(new[] { "c1" }, third.Value.Commits.Select(c => c.Subject).ToArray());
        Assert.IsFalse(third.Value.HasMore);
        Assert.IsEmpty(beyond.Value.Commits);
        Assert.IsFalse(beyond.Value.HasMore);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Read_RevisionArgument_StartsTheHistoryAtThatCommit()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");
        await GitTestRepositories.GitAsync(workspace.Root, "commit", "-q", "--allow-empty", "-m", "c1");
        var middle = (await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();
        await GitTestRepositories.GitAsync(workspace.Root, "commit", "-q", "--allow-empty", "-m", "c2");

        var page = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, middle, 0, 10);

        Assert.IsTrue(page.IsSuccess, page.ToString());
        CollectionAssert.AreEqual(new[] { "c1" }, page.Value.Commits.Select(c => c.Subject).ToArray());
        Assert.IsFalse(page.Value.HasMore);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Read_RepositoryWithoutCommits_ReturnsAnEmptyPage()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");

        var page = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, null, 0, 10);

        Assert.IsTrue(page.IsSuccess, page.ToString());
        Assert.IsEmpty(page.Value.Commits);
        Assert.IsFalse(page.Value.HasMore);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Read_RevisionStartingWithDash_IsRejectedBeforeGitRuns()
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, "--output=leak", 0, 10);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Read_UnknownRevision_ReturnsNotFound()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));

        var result = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, "no-such-revision", 0, 10);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, result.Error!.Code);
        Assert.AreEqual(GitHistory.InvalidRevisionReason, result.Error.Details!["reason"]);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow(0)]
    [DataRow(GitHistory.MaxPageSize + 1)]
    public async Task Read_PageSizeOutsideTheLimit_ReturnsInvalidArgument(int limit)
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));

        var result = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, null, 0, limit);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Read_OutputCutByTheCap_ReturnsLimitExceededNotAPartialPage()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");
        for (var number = 1; number <= 5; number++)
        {
            await GitTestRepositories.GitAsync(workspace.Root, "commit", "-q", "--allow-empty", "-m", $"commit number {number}");
        }

        var result = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, null, 0, 5, maxOutputChars: 64);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
    }
}
