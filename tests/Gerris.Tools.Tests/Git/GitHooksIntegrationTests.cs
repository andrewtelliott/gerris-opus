using System.Runtime.Versioning;
using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-274: the trust gate refuses hook- and driver-running Git operations in an untrusted workspace.</summary>
[TestClass]
public sealed class GitHooksIntegrationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task RequireTrust_UntrustedExecutablePreCommit_RefusesCommitWithItsName()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        WriteExecutableHook(workspace, ".git/hooks/pre-commit");

        var result = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: false, GitTrustedOperation.Commit);

        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error?.Code);
        Assert.AreEqual(GitHooks.UntrustedReason, result.Error?.Details?["reason"]);
        Assert.AreEqual("pre-commit", result.Error?.Details?["hooks"]);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task RequireTrust_UntrustedHookWithoutExecuteBit_Succeeds()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        workspace.WriteText(".git/hooks/pre-commit", "#!/bin/sh\nexit 1\n");

        var result = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: false, GitTrustedOperation.Commit);

        Assert.IsTrue(result.IsSuccess, result.ToString());
    }

    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task RequireTrust_TrustedExecutablePreCommit_Succeeds()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        WriteExecutableHook(workspace, ".git/hooks/pre-commit");

        var result = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: true, GitTrustedOperation.Commit);

        Assert.IsTrue(result.IsSuccess, result.ToString());
    }

    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task RequireTrust_UntrustedHooksPathOverride_RefusesSwitchFromTheConfiguredDirectory()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        WriteExecutableHook(workspace, "shared-hooks/post-checkout");
        await GitTestRepositories.GitAsync(workspace.Root, "config", "core.hooksPath", "shared-hooks");

        var result = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: false, GitTrustedOperation.Switch);

        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error?.Code);
        Assert.AreEqual("post-checkout", result.Error?.Details?["hooks"]);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task RequireTrust_UntrustedReferenceTransactionHook_RefusesBranchCreation()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        WriteExecutableHook(workspace, ".git/hooks/reference-transaction");

        var result = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: false, GitTrustedOperation.CreateBranch);

        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error?.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task RequireTrust_UntrustedLocalCleanFilter_RefusesStageAndTrustedAllowsIt()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        await GitTestRepositories.GitAsync(workspace.Root, "config", "filter.f.clean", "cat");

        var untrusted = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: false, GitTrustedOperation.Stage);
        var trusted = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: true, GitTrustedOperation.Stage);

        Assert.AreEqual(ErrorCodes.PermissionDenied, untrusted.Error?.Code);
        Assert.AreEqual("filter.f.clean", untrusted.Error?.Details?["config"]);
        Assert.IsTrue(trusted.IsSuccess, trusted.ToString());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task RequireTrust_UntrustedLocalGpgProgram_RefusesCommitButNotUnstage()
    {
        using var workspace = TempWorkspace.Create();
        await GitTestRepositories.InitWithCommitAsync(workspace, ("a.txt", "one\n"));
        await GitTestRepositories.GitAsync(workspace.Root, "config", "gpg.program", "/bin/false");

        var commit = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: false, GitTrustedOperation.Commit);
        var unstage = await GitHooks.RequireTrustAsync(GitTestRepositories.Cli(), workspace.Root, trusted: false, GitTrustedOperation.Unstage);

        Assert.AreEqual(ErrorCodes.PermissionDenied, commit.Error?.Code);
        Assert.IsTrue(unstage.IsSuccess, unstage.ToString());
    }

    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    private static void WriteExecutableHook(TempWorkspace workspace, string relativePath)
    {
        workspace.WriteText(relativePath, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(workspace.PathOf(relativePath), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
