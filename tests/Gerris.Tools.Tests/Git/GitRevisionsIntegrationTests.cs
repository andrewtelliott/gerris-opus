using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>Revisions given to diff and history must name exactly one commit, checked against real repositories.</summary>
[TestClass]
public sealed class GitRevisionsIntegrationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("HEAD~1..HEAD")]
    [DataRow("HEAD~1...HEAD")]
    [DataRow("^HEAD")]
    [DataRow("HEAD^@")]
    [DataRow("HEAD^!")]
    public async Task DiffAndHistory_RangeOrExclusion_IsRejectedAsInvalidArgument(string revision)
    {
        using var workspace = TempWorkspace.Create();
        await TwoCommitsAsync(workspace);

        var patch = await GitDiff.PatchAsync(GitTestRepositories.Cli(), workspace.Root, GitDiffScope.Commit, revision);
        var files = await GitDiff.ChangedFilesAsync(GitTestRepositories.Cli(), workspace.Root, GitDiffScope.Commit, revision);
        var history = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, revision, 0, 10);

        AssertRangeRejected(patch);
        AssertRangeRejected(files);
        AssertRangeRejected(history);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task DiffAndHistory_SingleCommitRevision_AreAccepted()
    {
        using var workspace = TempWorkspace.Create();
        await TwoCommitsAsync(workspace);
        var parent = (await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD~1")).Trim();

        var patch = await GitDiff.PatchAsync(GitTestRepositories.Cli(), workspace.Root, GitDiffScope.Commit, "HEAD");
        var history = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, "HEAD~1", 0, 10);

        Assert.IsTrue(patch.IsSuccess, patch.ToString());
        StringAssert.Contains(patch.Value.Text, "+two");
        Assert.IsTrue(history.IsSuccess, history.ToString());
        Assert.AreEqual(parent, history.Value.Commits.Single().Hash);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task History_UnknownRevision_IsNotFoundWithReason()
    {
        using var workspace = TempWorkspace.Create();
        await TwoCommitsAsync(workspace);

        var history = await GitHistory.ReadAsync(GitTestRepositories.Cli(), workspace.Root, "no-such-ref", 0, 10);

        Assert.IsFalse(history.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, history.Error.Code);
        Assert.AreEqual(GitRevisions.UnknownRevisionReason, history.Error.Details?.GetValueOrDefault("reason"));
    }

    private static async Task TwoCommitsAsync(TempWorkspace workspace)
    {
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "one\n");
        await GitTestRepositories.GitAsync(workspace.Root, "add", "-A");
        await GitTestRepositories.GitAsync(workspace.Root, "commit", "-q", "-m", "first");
        workspace.WriteText("a.txt", "two\n");
        await GitTestRepositories.GitAsync(workspace.Root, "commit", "-q", "-am", "second");
    }

    private static void AssertRangeRejected<T>(OperationResult<T> result)
    {
        Assert.IsFalse(result.IsSuccess, result.ToString());
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error.Code, result.ToString());
        Assert.AreEqual(GitRevisions.RangeNotAllowedReason, result.Error.Details?.GetValueOrDefault("reason"));
    }
}
