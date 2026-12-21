using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>
/// G-226/G-227 argument validation. The git executable named here does not exist, so every rejection must happen
/// before git is started: a call that reached git would fail with <see cref="ErrorCodes.ProviderUnavailable"/>.
/// </summary>
[TestClass]
public sealed class GitDiffTests
{
    private static readonly GitCli MissingGit = new("gerris-git-that-does-not-exist");

    [TestMethod]
    public async Task Patch_RevisionStartingWithDash_IsRejectedAsInvalidArgument()
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitDiff.PatchAsync(MissingGit, workspace.Root, GitDiffScope.Commit, "--output=leak.patch");

        AssertInvalid(result);
    }

    [TestMethod]
    public async Task ChangedFiles_RevisionStartingWithDash_IsRejectedAsInvalidArgument()
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitDiff.ChangedFilesAsync(MissingGit, workspace.Root, GitDiffScope.Commit, "-p");

        AssertInvalid(result);
    }

    [TestMethod]
    public async Task Patch_CommitScopeWithoutRevision_IsRejectedAsInvalidArgument()
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitDiff.PatchAsync(MissingGit, workspace.Root, GitDiffScope.Commit);

        AssertInvalid(result);
    }

    [TestMethod]
    public async Task ChangedFiles_StagedScopeWithRevision_IsRejectedAsInvalidArgument()
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitDiff.ChangedFilesAsync(MissingGit, workspace.Root, GitDiffScope.Staged, "HEAD");

        AssertInvalid(result);
    }

    [TestMethod]
    public async Task Patch_EmptyPath_IsRejectedAsInvalidArgument()
    {
        using var workspace = TempWorkspace.Create();

        var result = await GitDiff.PatchAsync(MissingGit, workspace.Root, GitDiffScope.Unstaged, paths: [""]);

        AssertInvalid(result);
    }

    private static void AssertInvalid<T>(OperationResult<T> result)
    {
        Assert.IsFalse(result.IsSuccess, result.ToString());
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error.Code, result.ToString());
    }
}
