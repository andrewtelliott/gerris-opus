using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-228/G-229: branch listing, current branch, creation and switching in real temporary repositories.</summary>
[TestClass]
public sealed class GitBranchesIntegrationTests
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

    private static readonly GitCli Git = new(environment: GitEnvironment);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Current_NormalHead_ReportsBranchAndCommitAndListsIt()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        var head = (await GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();
        await GitAsync(workspace.Root, "branch", "feature/x");

        var current = await GitBranches.CurrentAsync(Git, workspace.Root);
        var listed = await GitBranches.ListAsync(Git, workspace.Root);

        Assert.AreEqual(new GitHead("main", head), Success(current));
        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitBranch("main", false, true, head, null, null, null),
                new GitBranch("feature/x", false, false, head, null, null, null),
            },
            Success(listed).ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Current_DetachedHead_ReportsNoBranchAndNoBranchIsCurrent()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "checkout", "-q", "--detach");
        var head = (await GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();

        var current = await GitBranches.CurrentAsync(Git, workspace.Root);
        var listed = await GitBranches.ListAsync(Git, workspace.Root);

        Assert.AreEqual(new GitHead(null, head), Success(current));
        Assert.AreEqual(new GitBranch("main", false, false, head, null, null, null), Success(listed).Single());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Current_UnbornBranch_ReportsNameWithoutCommitAndListsNothing()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "trunk");

        var current = await GitBranches.CurrentAsync(Git, workspace.Root);
        var listed = await GitBranches.ListAsync(Git, workspace.Root);

        Assert.AreEqual(new GitHead("trunk", null), Success(current));
        Assert.IsEmpty(Success(listed));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task List_CloneAheadBehindAndDeletedUpstream_ReportsRemoteBranchesAndTrackingCounts()
    {
        using var workspace = TempWorkspace.Create();
        var origin = workspace.CreateDirectory("origin");
        await GitAsync(origin, "init", "-q", "-b", "main");
        workspace.WriteText("origin/a.txt", "a\n");
        await GitAsync(origin, "add", "-A");
        await GitAsync(origin, "commit", "-q", "-m", "init");
        await GitAsync(origin, "branch", "topic");
        await GitAsync(workspace.Root, "clone", "-q", origin, "clone");
        var clone = workspace.PathOf("clone");
        workspace.WriteText("clone/a.txt", "a\nb\n");
        await GitAsync(clone, "commit", "-q", "-am", "local");
        workspace.WriteText("origin/b.txt", "b\n");
        await GitAsync(origin, "add", "-A");
        await GitAsync(origin, "commit", "-q", "-m", "remote");
        await GitAsync(clone, "fetch", "-q");
        await GitAsync(clone, "branch", "--track", "topic", "origin/topic");
        await GitAsync(origin, "branch", "-D", "topic");
        await GitAsync(clone, "fetch", "-q", "--prune");
        var remoteHead = (await GitAsync(clone, "rev-parse", "origin/main")).Trim();
        var localHead = (await GitAsync(clone, "rev-parse", "main")).Trim();
        var topicHead = (await GitAsync(clone, "rev-parse", "topic")).Trim();

        var listed = Success(await GitBranches.ListAsync(Git, clone));

        CollectionAssert.AreEquivalent(
            new[]
            {
                new GitBranch("main", false, true, localHead, "origin/main", 1, 1),
                new GitBranch("topic", false, false, topicHead, "origin/topic", null, null),
                new GitBranch("origin/main", true, false, remoteHead, null, null, null),
            },
            listed.ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Create_NewName_ListsBranchAndKeepsHeadOnCurrentBranch()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        var head = (await GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();

        var created = await GitBranches.CreateAsync(Git, workspace.Root, "feature/new");

        Assert.IsTrue(created.IsSuccess, created.ToString());
        Assert.AreEqual(new GitHead("main", head), Success(await GitBranches.CurrentAsync(Git, workspace.Root)));
        CollectionAssert.Contains(
            Success(await GitBranches.ListAsync(Git, workspace.Root)).ToArray(),
            new GitBranch("feature/new", false, false, head, null, null, null));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Create_ExistingLocalName_FailsWithDuplicateReason()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        var before = await StateAsync(workspace.Root);

        var created = await GitBranches.CreateAsync(Git, workspace.Root, "main");

        AssertFailure(created, ErrorCodes.AlreadyExists, GitBranchReasons.Duplicate);
        Assert.AreEqual(before, await StateAsync(workspace.Root));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("-f")]
    [DataRow("--discard-changes")]
    [DataRow("")]
    [DataRow("has space")]
    [DataRow("a..b")]
    [DataRow("trailing.lock")]
    [DataRow("@{-1}")]
    public async Task Create_InvalidName_IsRejectedAndNothingChanges(string name)
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        var before = await StateAsync(workspace.Root);

        var created = await GitBranches.CreateAsync(Git, workspace.Root, name);

        AssertFailure(created, ErrorCodes.InvalidArgument, GitBranchReasons.InvalidName);
        Assert.AreEqual(before, await StateAsync(workspace.Root));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Switch_ExistingBranch_MovesHeadAndWorkingTree()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "main\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "checkout", "-q", "-b", "feature");
        workspace.WriteText("a.txt", "feature\n");
        await GitAsync(workspace.Root, "commit", "-q", "-am", "feature");
        var featureHead = (await GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim();
        await GitAsync(workspace.Root, "checkout", "-q", "main");

        var switched = await GitBranches.SwitchAsync(Git, workspace.Root, "feature");

        Assert.IsTrue(switched.IsSuccess, switched.ToString());
        Assert.AreEqual(new GitHead("feature", featureHead), Success(await GitBranches.CurrentAsync(Git, workspace.Root)));
        Assert.AreEqual("feature\n", File.ReadAllText(workspace.PathOf("a.txt")));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Switch_MissingLocalBranch_FailsWithMissingReasonAndChangesNothing()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        var before = await StateAsync(workspace.Root);

        var switched = await GitBranches.SwitchAsync(Git, workspace.Root, "nope");

        AssertFailure(switched, ErrorCodes.NotFound, GitBranchReasons.Missing);
        Assert.AreEqual(before, await StateAsync(workspace.Root));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Switch_RemoteOnlyBranch_FailsWithMissingReasonAndCreatesNoTrackingBranch()
    {
        using var workspace = TempWorkspace.Create();
        var origin = workspace.CreateDirectory("origin");
        await GitAsync(origin, "init", "-q", "-b", "main");
        workspace.WriteText("origin/a.txt", "a\n");
        await GitAsync(origin, "add", "-A");
        await GitAsync(origin, "commit", "-q", "-m", "init");
        await GitAsync(origin, "branch", "topic");
        await GitAsync(workspace.Root, "clone", "-q", origin, "clone");
        var before = await StateAsync(workspace.PathOf("clone"));

        var switched = await GitBranches.SwitchAsync(Git, workspace.PathOf("clone"), "topic");

        AssertFailure(switched, ErrorCodes.NotFound, GitBranchReasons.Missing);
        Assert.AreEqual(before, await StateAsync(workspace.PathOf("clone")));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Switch_UnstagedChangeConflictingWithTarget_IsRefusedWithoutForce()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "main\n");
        workspace.WriteText("b.txt", "b\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "checkout", "-q", "-b", "feature");
        workspace.WriteText("a.txt", "feature\n");
        await GitAsync(workspace.Root, "commit", "-q", "-am", "feature");
        await GitAsync(workspace.Root, "checkout", "-q", "main");
        workspace.WriteText("a.txt", "local edit\n");
        workspace.WriteText("staged.txt", "staged\n");
        await GitAsync(workspace.Root, "add", "staged.txt");
        var before = await StateAsync(workspace.Root);

        var switched = await GitBranches.SwitchAsync(Git, workspace.Root, "feature");

        AssertFailure(switched, ErrorCodes.Conflict, GitBranchReasons.DirtyConflict);
        Assert.AreEqual(before, await StateAsync(workspace.Root));
        Assert.AreEqual(new GitHead("main", (await GitAsync(workspace.Root, "rev-parse", "HEAD")).Trim()), Success(await GitBranches.CurrentAsync(Git, workspace.Root)));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Switch_UnrelatedLocalChange_CarriesChangeAcrossSwitch()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "main\n");
        workspace.WriteText("b.txt", "b\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        await GitAsync(workspace.Root, "checkout", "-q", "-b", "feature");
        workspace.WriteText("a.txt", "feature\n");
        await GitAsync(workspace.Root, "commit", "-q", "-am", "feature");
        await GitAsync(workspace.Root, "checkout", "-q", "main");
        workspace.WriteText("b.txt", "b edited\n");

        var switched = await GitBranches.SwitchAsync(Git, workspace.Root, "feature");

        Assert.IsTrue(switched.IsSuccess, switched.ToString());
        Assert.AreEqual("feature", Success(await GitBranches.CurrentAsync(Git, workspace.Root)).Branch);
        Assert.AreEqual("b edited\n", File.ReadAllText(workspace.PathOf("b.txt")));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("-f")]
    [DataRow("--force")]
    [DataRow("--discard-changes")]
    public async Task Switch_NameReadAsOption_IsRejectedAndChangesNothing(string name)
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        workspace.WriteText("a.txt", "edited\n");
        var before = await StateAsync(workspace.Root);

        var switched = await GitBranches.SwitchAsync(Git, workspace.Root, name);

        AssertFailure(switched, ErrorCodes.InvalidArgument, GitBranchReasons.InvalidName);
        Assert.AreEqual(before, await StateAsync(workspace.Root));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task List_OutputBeyondCap_FailsWithLimitExceededInsteadOfShortList()
    {
        using var workspace = TempWorkspace.Create();
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        workspace.WriteText("a.txt", "a\n");
        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "init");
        for (var i = 0; i < 20; i++)
        {
            await GitAsync(workspace.Root, "branch", $"topic-{i:D2}");
        }

        var listed = await GitBranches.ListAsync(Git, workspace.Root, 200, CancellationToken.None);

        Assert.IsFalse(listed.IsSuccess, listed.ToString());
        Assert.AreEqual(ErrorCodes.LimitExceeded, listed.Error?.Code);
        Assert.AreEqual("200", listed.Error?.Details?["limit"]);
    }

    private static T Success<T>(OperationResult<T> result)
    {
        Assert.IsTrue(result.IsSuccess, result.ToString());
        return result.Value;
    }

    private static void AssertFailure<T>(OperationResult<T> result, string code, string reason)
    {
        Assert.IsFalse(result.IsSuccess, result.ToString());
        Assert.AreEqual(code, result.Error?.Code);
        Assert.AreEqual(reason, result.Error?.Details?["reason"]);
    }

    /// <summary>HEAD, index, status and the bytes of the tracked files: everything a refused switch must leave alone.</summary>
    private static async Task<string> StateAsync(string root)
    {
        var head = (await GitAsync(root, "symbolic-ref", "HEAD")).Trim() + " " + (await GitAsync(root, "rev-parse", "HEAD")).Trim();
        var index = await GitAsync(root, "ls-files", "--stage");
        var status = await GitAsync(root, "status", "--porcelain=v2", "--untracked-files=all");
        var files = new StringBuilder();
        foreach (var file in new[] { "a.txt", "b.txt", "staged.txt" }.Where(f => File.Exists(Path.Combine(root, f))))
        {
            files.Append(file).Append('=').Append(File.ReadAllText(Path.Combine(root, file))).Append('\n');
        }

        return $"{head}\n{index}\n{status}\n{files}";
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
