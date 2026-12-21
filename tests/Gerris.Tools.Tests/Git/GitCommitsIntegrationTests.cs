using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-231: commit creation from the index of real temporary repositories.</summary>
[TestClass]
public sealed class GitCommitsIntegrationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Create_SelectedStagedChanges_CommitsThemWithTheMessageAndLeavesTheRestUnstaged()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"), ("b.txt", "one\n"));
        workspace.WriteText("a.txt", "two\n");
        workspace.WriteText("b.txt", "two\n");
        var git = GitTestRepositories.Cli();
        Assert.IsTrue((await GitIndex.StageAsync(git, workspace.Root, ["a.txt"])).IsSuccess);
        const string message = "Update a\n\nThe body explains it.";

        var result = await GitCommits.CreateAsync(git, workspace.Root, message);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual((await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim(), result.Value);
        Assert.AreEqual("a.txt", (await GitTestRepositories.GitAsync(workspace.Root, "show", "--name-only", "--format=", "HEAD")).Trim());
        Assert.AreEqual(message, (await GitTestRepositories.GitAsync(workspace.Root, "log", "-1", "--format=%B", "HEAD")).TrimEnd('\n'));
        var status = await GitTestRepositories.StatusAsync(workspace.Root);
        var unstaged = status.Entries.Single();
        Assert.AreEqual(new GitStatusEntry(GitStatusEntryKind.Changed, "b.txt", GitFileState.Unmodified, GitFileState.Modified), unstaged);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("-n --amend\n")]
    [DataRow("# not a comment\n\nbody line")]
    public async Task Create_MessageStartingWithDashOrHash_ReachesGitVerbatimAndAddsACommit(string message)
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        var previous = (await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();
        workspace.WriteText("a.txt", "two\n");
        var git = GitTestRepositories.Cli();
        Assert.IsTrue((await GitIndex.StageAsync(git, workspace.Root, ["a.txt"])).IsSuccess);

        var result = await GitCommits.CreateAsync(git, workspace.Root, message);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(message.TrimEnd('\n'), (await GitTestRepositories.GitAsync(workspace.Root, "log", "-1", "--format=%B", "HEAD")).TrimEnd('\n'));
        Assert.AreEqual(previous, (await GitTestRepositories.GitAsync(workspace.Root, "rev-parse", "HEAD^")).Trim());
        Assert.AreEqual("2", (await GitTestRepositories.GitAsync(workspace.Root, "rev-list", "--count", "HEAD")).Trim());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Create_NoIdentityConfigured_ReturnsActionableInvalidState()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        workspace.WriteText("a.txt", "two\n");
        Assert.IsTrue((await GitIndex.StageAsync(GitTestRepositories.Cli(), workspace.Root, ["a.txt"])).IsSuccess);
        // No user.name or user.email anywhere, and useConfigOnly forbids guessing them from the machine.
        var environment = GitTestRepositories.IsolatedEnvironment();
        environment["GIT_CONFIG_COUNT"] = "1";
        environment["GIT_CONFIG_KEY_0"] = "user.useConfigOnly";
        environment["GIT_CONFIG_VALUE_0"] = "true";
        var git = new GitCli(environment: environment);

        var result = await GitCommits.CreateAsync(git, workspace.Root, "Needs identity");

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual(GitCommits.IdentityMissingReason, result.Error.Details!["reason"]);
        StringAssert.Contains(result.Error.Message, "user.name");
        Assert.AreEqual("1", (await GitTestRepositories.GitAsync(workspace.Root, "rev-list", "--count", "HEAD")).Trim());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Create_NothingStagedBeforeOrAfterACommit_ReturnsNothingStagedWithoutCommitting()
    {
        using var workspace = TempWorkspace.Create();
        var git = GitTestRepositories.Cli();
        await GitTestRepositories.GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("untracked.txt", "u\n");

        var beforeFirstCommit = await GitCommits.CreateAsync(git, workspace.Root, "Nothing yet");

        Assert.IsFalse(beforeFirstCommit.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidState, beforeFirstCommit.Error!.Code);
        Assert.AreEqual(GitCommits.NothingStagedReason, beforeFirstCommit.Error.Details!["reason"]);

        await GitTestRepositories.GitAsync(workspace.Root, "add", "-A");
        Assert.IsTrue((await GitCommits.CreateAsync(git, workspace.Root, "First")).IsSuccess);
        var afterCommit = await GitCommits.CreateAsync(git, workspace.Root, "Second");

        Assert.IsFalse(afterCommit.IsSuccess);
        Assert.AreEqual(GitCommits.NothingStagedReason, afterCommit.Error!.Details!["reason"]);
        Assert.AreEqual("1", (await GitTestRepositories.GitAsync(workspace.Root, "rev-list", "--count", "HEAD")).Trim());
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("")]
    [DataRow("   \n\t")]
    public async Task Create_EmptyMessage_ReturnsInvalidArgument(string message)
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));

        var result = await GitCommits.CreateAsync(GitTestRepositories.Cli(), workspace.Root, message);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }
}
