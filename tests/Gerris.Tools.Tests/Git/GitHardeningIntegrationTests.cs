using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>
/// GitCli runs with a user configuration that changes parsed output or runs programs. The same operations must give the
/// same results as with no user configuration, and the hook programs the configuration names must never run.
/// </summary>
[TestClass]
public sealed class GitHardeningIntegrationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Operations_HostileUserConfig_MatchCleanConfigAndRunNoHooks()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The hook is a POSIX shell script.");
            return;
        }

        using var repo = TempWorkspace.Create();
        using var home = TempWorkspace.Create();
        await GitTestRepositories.GitAsync(repo.Root, "init", "-q", "-b", "main");
        repo.WriteText("a.txt", "one\n");
        repo.WriteText("dir/b.txt", "x\n");
        await GitTestRepositories.GitAsync(repo.Root, "add", "-A");
        await GitTestRepositories.GitAsync(repo.Root, "commit", "-q", "-m", "first");
        repo.WriteText("a.txt", "two\n");

        var marker = Path.Combine(home.Root, "hook-ran");
        var hook = Path.Combine(home.Root, "hook.sh");
        home.WriteText("hook.sh", $"#!/bin/sh\ntouch \"{marker}\"\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        home.WriteText("hostile.gitconfig", $"""
            [user]
            	name = Hostile
            	email = hostile@example.invalid
            [log]
            	showSignature = true
            	mailmap = true
            	decorate = full
            [diff]
            	noprefix = true
            	mnemonicPrefix = true
            	relative = true
            	external = "{hook}"
            [color]
            	ui = always
            [status]
            	relativePaths = true
            	showStash = true
            	submoduleSummary = true
            [core]
            	fsmonitor = "{hook}"
            [commit]
            	gpgSign = true
            [gpg]
            	program = /nonexistent/gpg
            """);
        var hostileEnvironment = GitTestRepositories.IsolatedEnvironment();
        hostileEnvironment["GIT_CONFIG_GLOBAL"] = Path.Combine(home.Root, "hostile.gitconfig");
        var hostile = new GitCli(environment: hostileEnvironment);
        var clean = GitTestRepositories.Cli();

        var cleanPatch = (await GitDiff.PatchAsync(clean, repo.Root, GitDiffScope.Unstaged)).Value.Text;
        var hostilePatch = (await GitDiff.PatchAsync(hostile, repo.Root, GitDiffScope.Unstaged)).Value.Text;
        Assert.AreEqual(cleanPatch, hostilePatch);
        StringAssert.Contains(hostilePatch, "diff --git a/a.txt b/a.txt");

        var cleanFiles = (await GitDiff.ChangedFilesAsync(clean, repo.Root, GitDiffScope.Unstaged)).Value.Files;
        var hostileFiles = (await GitDiff.ChangedFilesAsync(hostile, repo.Root, GitDiffScope.Unstaged)).Value.Files;
        CollectionAssert.AreEqual(cleanFiles.ToArray(), hostileFiles.ToArray());

        var statusArguments = GitStatusParser.StatusArguments.ToArray();
        var cleanStatus = (await clean.RunAsync(statusArguments, repo.Root)).Value.StandardOutput;
        var hostileStatus = (await hostile.RunAsync(statusArguments, repo.Root)).Value.StandardOutput;
        Assert.AreEqual(cleanStatus, hostileStatus);

        var cleanHistory = (await GitHistory.ReadAsync(clean, repo.Root, null, 0, 10)).Value.Commits.Select(c => c.Hash).ToArray();
        var hostileHistory = (await GitHistory.ReadAsync(hostile, repo.Root, null, 0, 10)).Value.Commits.Select(c => c.Hash).ToArray();
        CollectionAssert.AreEqual(cleanHistory, hostileHistory);

        await GitIndex.StageAsync(hostile, repo.Root, ["a.txt"]);
        // The user's commit.gpgSign policy is honored, so the commit fails on the missing gpg program.
        var commit = await GitCommits.CreateAsync(hostile, repo.Root, "second");
        Assert.AreEqual(ErrorCodes.ProviderFailure, commit.Error!.Code);

        Assert.IsFalse(File.Exists(marker), "A hook named by the user configuration ran.");
    }
}
