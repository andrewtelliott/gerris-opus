using System.Diagnostics;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>
/// G-224: what Git reports for a workspace root (repository, no repository, no git, git failing) and how
/// <see cref="GitCli"/> bounds and cancels a run. Every run is isolated from the user's and the machine's Git
/// configuration and cannot discover a repository above the test's temporary directory.
/// </summary>
[TestClass]
public sealed class GitRepositoryTests
{
    private const string UnicodeRepositoryName = "repo with space \u00FCn\u00EF \u65E5\u672C";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Detect_InitializedRepository_ReportsTopLevelGitDirectoryAndVersion()
    {
        using var workspace = TempWorkspace.Create();
        var git = Git(workspace);
        await InitAsync(git, workspace.Root);

        var repository = await GitRepository.DetectAsync(git, workspace.Root);

        var root = Canonical(workspace.Root);
        Assert.AreEqual(GitRepositoryState.Repository, repository.State);
        Assert.IsNull(repository.Error);
        Assert.AreEqual(root, repository.TopLevel);
        Assert.AreEqual(Path.Combine(root, ".git"), repository.GitDirectory);
        Assert.AreEqual(string.Empty, repository.WorkspacePrefix);
        Assert.IsFalse(repository.IsBare);
        Assert.IsTrue(char.IsAsciiDigit(repository.GitVersion![0]), repository.GitVersion);
    }

    [TestMethod]
    public async Task Detect_WorkspaceInSubdirectoryOfRepositoryWithSpacesAndUnicode_ReportsEnclosingTopLevelAndPrefix()
    {
        using var workspace = TempWorkspace.Create();
        var git = Git(workspace);
        var top = workspace.CreateDirectory(UnicodeRepositoryName);
        var nested = workspace.CreateDirectory(UnicodeRepositoryName + "/sub dir/\u00E9");
        await InitAsync(git, top);

        var repository = await GitRepository.DetectAsync(git, nested);

        Assert.AreEqual(GitRepositoryState.Repository, repository.State);
        Assert.AreEqual(Canonical(top), repository.TopLevel);
        Assert.AreEqual(Path.Combine(Canonical(top), ".git"), repository.GitDirectory);
        Assert.AreEqual("sub dir/\u00E9/", repository.WorkspacePrefix);
    }

    [TestMethod]
    public async Task Detect_BareRepository_IsARepositoryWithoutTopLevel()
    {
        using var workspace = TempWorkspace.Create();
        var git = Git(workspace);
        await InitAsync(git, workspace.Root, "--bare");

        var repository = await GitRepository.DetectAsync(git, workspace.Root);

        Assert.AreEqual(GitRepositoryState.Repository, repository.State);
        Assert.IsTrue(repository.IsBare);
        Assert.IsNull(repository.TopLevel);
        Assert.IsNull(repository.WorkspacePrefix);
        Assert.AreEqual(Canonical(workspace.Root), repository.GitDirectory);
        Assert.IsNull(repository.Error);
    }

    [TestMethod]
    public async Task Detect_PlainDirectory_ReportsNotARepositoryAndWritesNothing()
    {
        using var workspace = TempWorkspace.Create();

        var repository = await GitRepository.DetectAsync(Git(workspace), workspace.Root);

        Assert.AreEqual(GitRepositoryState.NotARepository, repository.State);
        Assert.AreEqual(ErrorCodes.NotFound, repository.Error!.Code);
        Assert.AreEqual(GitRepository.NotARepositoryReason, repository.Error.Details!["reason"]);
        Assert.IsNull(repository.TopLevel);
        Assert.IsNull(repository.GitDirectory);
        Assert.IsNotNull(repository.GitVersion);
        Assert.IsEmpty(Directory.GetFileSystemEntries(workspace.Root));
    }

    [TestMethod]
    public async Task Detect_GitExecutableMissing_ReportsGitMissingAsProviderUnavailable()
    {
        using var workspace = TempWorkspace.Create();
        var emptySearchPath = Isolated(workspace);
        emptySearchPath["PATH"] = workspace.CreateDirectory("empty-bin");
        GitCli[] unavailable =
        [
            new GitCli("git", emptySearchPath),
            new GitCli(workspace.PathOf("absent/git"), Isolated(workspace)),
        ];

        foreach (var git in unavailable)
        {
            var repository = await GitRepository.DetectAsync(git, workspace.Root);
            var run = await git.RunAsync(["status"], workspace.Root);

            Assert.AreEqual(GitRepositoryState.GitMissing, repository.State);
            Assert.AreEqual(ErrorCodes.ProviderUnavailable, repository.Error!.Code);
            Assert.AreEqual(GitCli.GitMissingReason, repository.Error.Details!["reason"]);
            Assert.IsNull(repository.GitVersion);
            Assert.IsNull(repository.TopLevel);
            Assert.AreEqual(ErrorCodes.ProviderUnavailable, run.Error!.Code);
            Assert.AreEqual(GitCli.GitMissingReason, run.Error.Details!["reason"]);
        }
    }

    [TestMethod]
    public async Task Detect_GitFailsForAnotherReason_ReportsFailureWithGitsMessageNotNotARepository()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText(".git", "garbage\n");

        var repository = await GitRepository.DetectAsync(Git(workspace), workspace.Root);

        Assert.AreEqual(GitRepositoryState.Failed, repository.State);
        Assert.AreEqual(ErrorCodes.ProviderFailure, repository.Error!.Code);
        Assert.AreEqual(GitCli.GitFailedReason, repository.Error.Details!["reason"]);
        Assert.AreEqual("128", repository.Error.Details["exit_code"]);
        Assert.Contains("invalid gitfile format", repository.Error.Details["stderr"]);
        Assert.IsNotNull(repository.GitVersion);
    }

    [TestMethod]
    public async Task Detect_WorkspaceDirectoryMissing_IsAFailureNotGitMissing()
    {
        using var workspace = TempWorkspace.Create();

        var repository = await GitRepository.DetectAsync(Git(workspace), workspace.PathOf("gone"));

        Assert.AreEqual(GitRepositoryState.Failed, repository.State);
        Assert.AreEqual(ErrorCodes.NotFound, repository.Error!.Code);
        Assert.IsNotNull(repository.GitVersion);
    }

    [TestMethod]
    public async Task Detect_ConfiguredExecutableIsNotGit_ReportsFailureWithItsExitCode()
    {
        using var workspace = TempWorkspace.Create();
        var notGit = new GitCli(FakeProcess.ExecutablePath, Isolated(workspace));

        var repository = await GitRepository.DetectAsync(notGit, workspace.Root);

        Assert.AreEqual(GitRepositoryState.Failed, repository.State);
        Assert.AreEqual(ErrorCodes.ProviderFailure, repository.Error!.Code);
        Assert.AreEqual("64", repository.Error.Details!["exit_code"]);
        Assert.IsNull(repository.GitVersion);
    }

    [TestMethod]
    public async Task Run_OutputOverTheCap_KeepsTheBeginningAndFlagsTruncation()
    {
        using var workspace = TempWorkspace.Create();
        var git = Git(workspace);

        var capped = (await git.RunAsync(["--version"], maxOutputChars: 5)).Value;
        var whole = (await git.RunAsync(["--version"])).Value;

        Assert.AreEqual("git v", capped.StandardOutput);
        Assert.IsTrue(capped.OutputTruncated);
        Assert.IsFalse(capped.ErrorTruncated);
        Assert.AreEqual(0, capped.ExitCode);
        Assert.StartsWith("git version ", whole.StandardOutput);
        Assert.IsFalse(whole.OutputTruncated);
    }

    [TestMethod]
    public async Task Run_Cancelled_EndsGitAndTheProcessesItStarted()
    {
        using var workspace = TempWorkspace.Create();
        var marker = workspace.PathOf("started");
        var environment = Isolated(workspace);
        environment["GERRIS_TEST_MARKER"] = marker;
        var git = new GitCli("git", environment);
        using var cancellation = new CancellationTokenSource();

        // The alias makes git start a shell that inherits git's output pipes and then sleeps: the run can only
        // return once that child is gone too, not merely git itself.
        var run = git.RunAsync(
            ["-c", "alias.hang=!echo started > \"$GERRIS_TEST_MARKER\"; sleep 300", "hang"],
            workspace.Root,
            cancellationToken: cancellation.Token);
        try
        {
            var waited = Stopwatch.StartNew();
            while (!File.Exists(marker))
            {
                Assert.IsFalse(run.IsCompleted, "git ended before the alias started.");
                Assert.IsLessThan(Bound, waited.Elapsed, "The alias did not start.");
                await Task.Delay(20, CancellationToken.None);
            }
        }
        finally
        {
            await cancellation.CancelAsync();
        }

        var result = await run.WaitAsync(Bound, CancellationToken.None);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
    }

    private static GitCli Git(TempWorkspace workspace) => new("git", Isolated(workspace));

    private static Dictionary<string, string?> Isolated(TempWorkspace workspace) => new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(workspace.Root),
        ["GIT_DIR"] = null,
        ["GIT_WORK_TREE"] = null,
    };

    private static async Task InitAsync(GitCli git, string directory, params string[] options)
    {
        var init = (await git.RunAsync(["-c", "init.defaultBranch=main", "init", "--quiet", .. options], directory)).Value;
        Assert.AreEqual(0, init.ExitCode, init.StandardError);
    }

    /// <summary>The path with links resolved, as git reports paths (the macOS temp directory is behind a link).</summary>
    private static string Canonical(string directory) => WorkspaceRoot.Open(directory).Value.Path.Value;
}
