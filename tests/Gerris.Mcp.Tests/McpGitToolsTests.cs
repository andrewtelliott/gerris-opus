using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using Gerris.Tools.Git;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-273 and G-274: the Git tools work through the official MCP client on a workspace that is a subdirectory of the
/// repository. Paths are workspace-relative, nothing outside the workspace is exposed or staged, and each stable error
/// code has a test.
/// </summary>
[TestClass]
public sealed class McpGitToolsTests
{
    /// <summary>Entries and files that need more than one page of 64 KiB.</summary>
    private const int ManyEntries = 1200;

    /// <summary>Local branches beyond <c>main</c> that need more than one page.</summary>
    private const int ManyBranches = 1200;
    private static readonly GitCli Git = new(environment: new Dictionary<string, string?>
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_AUTHOR_NAME"] = "Tester",
        ["GIT_AUTHOR_EMAIL"] = "tester@example.invalid",
        ["GIT_COMMITTER_NAME"] = "Tester",
        ["GIT_COMMITTER_EMAIL"] = "tester@example.invalid",
    });

    [TestMethod]
    public async Task GetGitStatus_WorkspaceInSubdirectory_ListsOnlyWorkspaceEntriesRelativeToIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("outside.txt", "changed\n");
        temp.WriteText("ws/new.txt", "new\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync("get_git_status", Args(await WorkspaceIdAsync(client, cts.Token)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var entries = Structured(result).GetProperty("entries");
        Assert.HasCount(1, entries.EnumerateArray().ToArray());
        Assert.AreEqual("new.txt", entries[0].GetProperty("path").GetString());
    }

    [TestMethod]
    public async Task GetGitStatus_ReadOnlyProfile_IsAllowed()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync("get_git_status", Args(await WorkspaceIdAsync(client, cts.Token)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
    }

    [TestMethod]
    public async Task GetChangedFiles_UnstagedEdit_ReportsWorkspaceRelativePath()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "get_changed_files", Args(await WorkspaceIdAsync(client, cts.Token), ("staged", false)), cancellationToken: cts.Token);

        var files = Structured(result).GetProperty("files");
        Assert.HasCount(1, files.EnumerateArray().ToArray());
        Assert.AreEqual("tracked.txt", files[0].GetProperty("path").GetString());
    }

    [TestMethod]
    public async Task GetGitDiff_UnstagedEdit_ReturnsPatchText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync("get_git_diff", Args(await WorkspaceIdAsync(client, cts.Token)), cancellationToken: cts.Token);

        Assert.IsTrue(Structured(result).GetProperty("text").GetString()!.Contains("+two", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GetFileDiff_PathOutsideWorkspace_ReturnsOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "get_file_diff", Args(await WorkspaceIdAsync(client, cts.Token), ("path", "../outside.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetCommit_RangeRevision_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "get_commit", Args(await WorkspaceIdAsync(client, cts.Token), ("revision", "HEAD~1..HEAD")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetCommit_UnknownRevision_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "get_commit", Args(await WorkspaceIdAsync(client, cts.Token), ("revision", "no-such-revision")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetCommitHistory_PageSizeAndSkip_ReturnsBoundedPages()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        await GitAsync(temp.Root, "commit", "--allow-empty", "-m", "second");
        await GitAsync(temp.Root, "commit", "--allow-empty", "-m", "third");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);

        var first = Structured(await client.CallToolAsync(
            "get_commit_history", Args(id, ("limit", 2)), cancellationToken: cts.Token));
        var last = Structured(await client.CallToolAsync(
            "get_commit_history", Args(id, ("skip", 2), ("limit", 2)), cancellationToken: cts.Token));

        Assert.HasCount(2, first.GetProperty("commits").EnumerateArray().ToArray());
        Assert.IsTrue(first.GetProperty("hasMore").GetBoolean());
        Assert.AreEqual("initial", last.GetProperty("commits")[0].GetProperty("subject").GetString());
        Assert.IsFalse(last.GetProperty("hasMore").GetBoolean());
    }

    [TestMethod]
    public async Task GetCommitHistory_LimitZero_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "get_commit_history", Args(await WorkspaceIdAsync(client, cts.Token), ("limit", 0)), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetCommitDiff_RootCommit_ReturnsItsAddedLines()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "get_commit_diff", Args(await WorkspaceIdAsync(client, cts.Token), ("revision", "HEAD")), cancellationToken: cts.Token);

        Assert.IsTrue(Structured(result).GetProperty("text").GetString()!.Contains("+one", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task StageThenCommit_WorkspaceEdit_CreatesCommitVisibleInHistory()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);

        var staged = await client.CallToolAsync("stage_files", Args(id, ("paths", new[] { "tracked.txt" })), cancellationToken: cts.Token);
        AssertSucceeded(staged);
        var committed = await client.CallToolAsync("commit_changes", Args(id, ("message", "second")), cancellationToken: cts.Token);
        AssertSucceeded(committed);
        var history = await client.CallToolAsync("get_commit_history", Args(id), cancellationToken: cts.Token);
        AssertSucceeded(history);
        Assert.AreEqual(40, Structured(committed).GetProperty("hash").GetString()!.Length);
        Assert.AreEqual("second", Structured(history).GetProperty("commits")[0].GetProperty("subject").GetString());
    }

    [TestMethod]
    public async Task StagePaths_PathOutsideWorkspace_ReturnsOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("outside.txt", "changed\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "stage_files", Args(await WorkspaceIdAsync(client, cts.Token), ("paths", new[] { "../outside.txt" })), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task StagePaths_PathspecMagic_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "stage_files", Args(await WorkspaceIdAsync(client, cts.Token), ("paths", new[] { ":(top)tracked.txt" })), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task CommitChanges_OutsideWorkspaceStaged_ReturnsInvalidStateAndCommitsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("outside.txt", "changed\n");
        await GitAsync(temp.Root, "add", "outside.txt");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "commit_changes", Args(await WorkspaceIdAsync(client, cts.Token), ("message", "leak")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
        Assert.AreEqual("initial", (await GitOutputAsync(temp.Root, "log", "-1", "--format=%s")).Trim());
    }

    [TestMethod]
    public async Task CommitChanges_NothingStaged_ReturnsInvalidState()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "commit_changes", Args(await WorkspaceIdAsync(client, cts.Token), ("message", "empty")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task CreateSwitchAndListBranches_WorkspaceRepository_MovesHead()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);

        var created = await client.CallToolAsync("create_branch", Args(id, ("name", "feature")), cancellationToken: cts.Token);
        var switched = await client.CallToolAsync("switch_branch", Args(id, ("name", "feature")), cancellationToken: cts.Token);
        var branches = await client.CallToolAsync("list_branches", Args(id), cancellationToken: cts.Token);
        var head = await client.CallToolAsync("get_current_branch", Args(id), cancellationToken: cts.Token);

        Assert.IsFalse(created.IsError ?? false);
        Assert.IsFalse(switched.IsError ?? false);
        var names = Structured(branches).GetProperty("branches").EnumerateArray().Select(b => b.GetProperty("name").GetString()).ToArray();
        CollectionAssert.AreEquivalent(new[] { "main", "feature" }, names);
        Assert.AreEqual("feature", Structured(head).GetProperty("branch").GetString());
    }

    [TestMethod]
    public async Task CreateBranch_InvalidName_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "create_branch", Args(await WorkspaceIdAsync(client, cts.Token), ("name", "bad..name")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SwitchBranch_MissingBranch_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "switch_branch", Args(await WorkspaceIdAsync(client, cts.Token), ("name", "missing")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SwitchBranch_DirtyConflict_RefusesAndKeepsWorkingTreeAndHead()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        await GitAsync(temp.Root, "checkout", "-b", "feature");
        temp.WriteText("ws/tracked.txt", "feature\n");
        await GitAsync(temp.Root, "commit", "-am", "feature change");
        await GitAsync(temp.Root, "checkout", "main");
        temp.WriteText("ws/tracked.txt", "dirty\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "switch_branch", Args(await WorkspaceIdAsync(client, cts.Token), ("name", "feature")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.Conflict, McpTestHost.CodeOf(result));
        Assert.AreEqual("dirty\n", File.ReadAllText(temp.PathOf("ws/tracked.txt")));
        Assert.AreEqual("main", (await GitOutputAsync(temp.Root, "rev-parse", "--abbrev-ref", "HEAD")).Trim());
    }

    [TestMethod]
    public async Task GetGitStatus_NotARepository_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        temp.WriteText("plain.txt", "plain\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp.Root, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync("get_git_status", Args(await WorkspaceIdAsync(client, cts.Token)), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task StagePaths_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync(
            "stage_files", Args(await WorkspaceIdAsync(client, cts.Token), ("paths", new[] { "tracked.txt" })), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task CreateBranch_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync(
            "create_branch", Args(await WorkspaceIdAsync(client, cts.Token), ("name", "feature")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task CommitChanges_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync(
            "commit_changes", Args(await WorkspaceIdAsync(client, cts.Token), ("message", "x")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetGitStatus_ManyEntries_PagesThroughEveryEntry()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        AddUntrackedFiles(temp, ManyEntries);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var pages = await CollectPagesAsync(client, "get_git_status", await WorkspaceIdAsync(client, cts.Token), cts.Token);

        Assert.IsGreaterThan(1, pages.Count);
        var paths = pages.SelectMany(p => p.GetProperty("entries").EnumerateArray()).Select(e => e.GetProperty("path").GetString()).ToArray();
        Assert.AreEqual(ManyEntries, paths.Length);
        Assert.AreEqual(ManyEntries, paths.Distinct().Count());
    }

    [TestMethod]
    public async Task GetGitStatus_CursorFromBeforeAChange_ReturnsStaleVersion()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        AddUntrackedFiles(temp, ManyEntries);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);
        var first = await client.CallToolAsync("get_git_status", Args(id), cancellationToken: cts.Token);
        var cursor = Structured(first).GetProperty("nextCursor").GetString();
        Assert.IsNotNull(cursor);
        temp.WriteText("ws/late.txt", "late\n");

        var stale = await client.CallToolAsync("get_git_status", Args(id, ("cursor", cursor)), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(stale));
    }

    [TestMethod]
    public async Task GetGitDiff_LargePatch_PagesConcatenateToDirectDiff()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", string.Join('\n', Enumerable.Range(0, 20_000).Select(i => $"line {i}")) + "\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var pages = await CollectPagesAsync(client, "get_git_diff", await WorkspaceIdAsync(client, cts.Token), cts.Token);

        Assert.IsGreaterThan(1, pages.Count);
        var text = string.Concat(pages.Select(p => p.GetProperty("text").GetString()));
        Assert.AreEqual(await GitOutputAsync(workspace, "diff", "--", "."), text);
    }

    [TestMethod]
    public async Task GetChangedFiles_ManyStagedFiles_PagesThroughEveryFile()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        AddUntrackedFiles(temp, ManyEntries);
        await GitAsync(temp.Root, "add", "-A", "--", "ws");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var pages = await CollectPagesAsync(client, "get_changed_files", await WorkspaceIdAsync(client, cts.Token), cts.Token, ("staged", true));

        Assert.IsGreaterThan(1, pages.Count);
        var paths = pages.SelectMany(p => p.GetProperty("files").EnumerateArray()).Select(f => f.GetProperty("path").GetString()).ToArray();
        Assert.AreEqual(ManyEntries, paths.Length);
        Assert.AreEqual(ManyEntries, paths.Distinct().Count());
    }

    [TestMethod]
    public async Task ListBranches_ManyBranches_PagesThroughEveryBranch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        var head = (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim();
        for (var i = 0; i < ManyBranches; i++)
        {
            temp.WriteText($".git/refs/heads/b{i:D4}", head + "\n");
        }

        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var pages = await CollectPagesAsync(client, "list_branches", await WorkspaceIdAsync(client, cts.Token), cts.Token);

        Assert.IsGreaterThan(1, pages.Count);
        var names = pages.SelectMany(p => p.GetProperty("branches").EnumerateArray()).Select(b => b.GetProperty("name").GetString()).ToArray();
        Assert.AreEqual(ManyBranches + 1, names.Length);
        Assert.AreEqual(ManyBranches + 1, names.Distinct().Count());
    }

    [TestMethod]
    public async Task GetCommit_LongMessage_PagesConcatenateToFullMessage()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        var message = string.Join('\n', Enumerable.Range(0, 5_000).Select(i => $"line {i:D5} {new string('x', 20)}"));
        temp.WriteText("message.txt", message + "\n");
        await GitAsync(temp.Root, "commit", "--allow-empty", "-F", temp.PathOf("message.txt"));
        var head = (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var pages = await CollectPagesAsync(client, "get_commit", await WorkspaceIdAsync(client, cts.Token), cts.Token, ("revision", head));

        Assert.IsGreaterThan(1, pages.Count);
        var text = string.Concat(pages.Select(p => p.GetProperty("message").GetString()));
        var expected = (await GitOutputAsync(temp.Root, "log", "-1", "--format=%B")).TrimEnd('\n');
        Assert.AreEqual(expected, text.TrimEnd('\n'));
    }

    [TestMethod]
    public async Task UnstageFiles_StagedFile_LeavesIndex()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);
        AssertSucceeded(await client.CallToolAsync("stage_files", Args(id, ("paths", new[] { "tracked.txt" })), cancellationToken: cts.Token));

        var unstaged = await client.CallToolAsync("unstage_files", Args(id, ("paths", new[] { "tracked.txt" })), cancellationToken: cts.Token);

        AssertSucceeded(unstaged);
        Assert.AreEqual(string.Empty, await GitOutputAsync(temp.Root, "diff", "--cached", "--name-only"));
    }

    [TestMethod]
    public async Task GetGitStatus_MixedState_MatchesGitStatusService()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("ws/tracked.txt", "two\n");
        temp.WriteText("ws/new.txt", "new\n");
        temp.WriteText("ws/staged.txt", "s\n");
        await GitAsync(temp.Root, "add", "--", "ws/staged.txt");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var repository = await GitRepository.DetectAsync(Git, workspace, cts.Token);
        var direct = await GitWorkspaceView.StatusAsync(Git, workspace, repository.WorkspacePrefix, trusted: true, cts.Token);
        Assert.IsTrue(direct.IsSuccess);
        var expected = direct.Value.Entries.Select(e => $"{e.Path}|{e.Index}|{e.Worktree}").ToArray();
        var pages = await CollectPagesAsync(client, "get_git_status", await WorkspaceIdAsync(client, cts.Token), cts.Token);
        var actual = pages.SelectMany(p => p.GetProperty("entries").EnumerateArray())
            .Select(e => $"{e.GetProperty("path").GetString()}|{e.GetProperty("index").GetString()}|{e.GetProperty("worktree").GetString()}")
            .ToArray();

        Assert.HasCount(3, expected);
        CollectionAssert.AreEqual(expected, actual);
    }

    [TestMethod]
    public async Task StagePaths_SymlinkInWorkspace_StagesTheLinkItself()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        File.CreateSymbolicLink(temp.PathOf("ws/link.txt"), "tracked.txt");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "stage_files", Args(await WorkspaceIdAsync(client, cts.Token), ("paths", new[] { "link.txt" })), cancellationToken: cts.Token);

        AssertSucceeded(result);
        Assert.IsTrue((await GitOutputAsync(temp.Root, "ls-files", "-s", "--", "ws/link.txt")).StartsWith("120000 ", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task StagePaths_EmptyOrNullPath_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);

        var empty = await client.CallToolAsync("stage_files", Args(id, ("paths", new[] { "" })), cancellationToken: cts.Token);
        var nul = await client.CallToolAsync("stage_files", Args(id, ("paths", new string?[] { null })), cancellationToken: cts.Token);
        var emptyDiff = await client.CallToolAsync("get_file_diff", Args(id, ("path", "")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(empty));
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(nul));
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(emptyDiff));
    }

    [TestMethod]
    public async Task CommitChanges_StagedRenameFromOutsideWorkspace_ReturnsInvalidStateAndCommitsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        await GitAsync(temp.Root, "mv", "outside.txt", "ws/moved.txt");
        var head = (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "commit_changes", Args(await WorkspaceIdAsync(client, cts.Token), ("message", "move")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
        Assert.AreEqual(head, (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim());
    }

    [TestMethod]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task CommitChanges_FailingGpgSigner_FailsAndCommitsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        temp.WriteText("fake-gpg.sh", "#!/bin/sh\necho refused >&2\nexit 1\n");
        var fakeGpg = temp.PathOf("fake-gpg.sh");
        File.SetUnixFileMode(fakeGpg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await GitAsync(temp.Root, "config", "gpg.program", fakeGpg);
        await GitAsync(temp.Root, "config", "commit.gpgsign", "true");
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = CreateEngine(data.Root, workspace, trusted: true);
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);
        AssertSucceeded(await client.CallToolAsync("stage_files", Args(id, ("paths", new[] { "tracked.txt" })), cancellationToken: cts.Token));
        var head = (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim();

        var result = await client.CallToolAsync("commit_changes", Args(id, ("message", "signed")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(head, (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim());
    }

    [TestMethod]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task CommitChanges_ExecutablePreCommitHook_RunsBeforeCommit()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        var marker = temp.PathOf("hook-ran.txt");
        temp.WriteText(".git/hooks/pre-commit", $"#!/bin/sh\ntouch \"{marker}\"\n");
        File.SetUnixFileMode(temp.PathOf(".git/hooks/pre-commit"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = CreateEngine(data.Root, workspace, trusted: true);
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);
        AssertSucceeded(await client.CallToolAsync("stage_files", Args(id, ("paths", new[] { "tracked.txt" })), cancellationToken: cts.Token));

        var result = await client.CallToolAsync("commit_changes", Args(id, ("message", "hooked")), cancellationToken: cts.Token);

        AssertSucceeded(result);
        Assert.IsTrue(File.Exists(marker));
    }

    [TestMethod]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task CommitChanges_ExecutablePreCommitHookUntrusted_RefusesWithPermissionDeniedAndRunsNoHook()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        var marker = temp.PathOf("hook-ran.txt");
        temp.WriteText(".git/hooks/pre-commit", $"#!/bin/sh\ntouch \"{marker}\"\n");
        File.SetUnixFileMode(temp.PathOf(".git/hooks/pre-commit"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        temp.WriteText("ws/tracked.txt", "two\n");
        using var engine = CreateEngine(data.Root, workspace, trusted: false);
        await using var client = await ConnectAsync(engine, workspace, McpProfile.Programmer, cts.Token);
        var id = await WorkspaceIdAsync(client, cts.Token);
        AssertSucceeded(await client.CallToolAsync("stage_files", Args(id, ("paths", new[] { "tracked.txt" })), cancellationToken: cts.Token));
        var head = (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim();

        var result = await client.CallToolAsync("commit_changes", Args(id, ("message", "hooked")), cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.IsFalse(File.Exists(marker));
        Assert.AreEqual(head, (await GitOutputAsync(temp.Root, "rev-parse", "HEAD")).Trim());
    }

    [TestMethod]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task GetGitStatus_UntrustedCleanFilterDefined_RefusesAndRunsNoFilter()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        var workspace = await CreateRepositoryAsync(temp);
        var marker = temp.PathOf("filter-ran.txt");
        await GitAsync(temp.Root, "config", "filter.marker.clean", $"sh -c 'touch \"{marker}\"; cat'");
        temp.WriteText(".gitattributes", "ws/tracked.txt filter=marker\n");
        // Same size as the committed "one\n": git can only see the change by hashing, which runs the clean filter.
        temp.WriteText("ws/tracked.txt", "two\n");

        using (var untrusted = CreateEngine(data.Root, workspace, trusted: false))
        {
            await using var client = await ConnectAsync(untrusted, workspace, McpProfile.Programmer, cts.Token);
            var result = await client.CallToolAsync("get_git_status", Args(await WorkspaceIdAsync(client, cts.Token)), cancellationToken: cts.Token);

            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
            Assert.IsFalse(File.Exists(marker));
        }

        // Control: the same filter runs once the workspace is trusted, so the absence above is the gate's doing.
        using var trusted = CreateEngine(data.Root, workspace, trusted: true);
        await using var trustedClient = await ConnectAsync(trusted, workspace, McpProfile.Programmer, cts.Token);
        AssertSucceeded(await trustedClient.CallToolAsync("get_git_status", Args(await WorkspaceIdAsync(trustedClient, cts.Token)), cancellationToken: cts.Token));
        Assert.IsTrue(File.Exists(marker));
    }

    /// <summary>An engine with a trust store in <paramref name="dataDirectory"/>; the workspace is granted trust when <paramref name="trusted"/>.</summary>
    private static GerrisEngine CreateEngine(string dataDirectory, string workspace, bool trusted)
    {
        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: dataDirectory));
        if (trusted)
        {
            var root = engine.Workspaces.Open(workspace, watch: false).Value.Root;
            Assert.IsTrue(engine.Trust!.Grant(root).IsSuccess);
        }

        return engine;
    }

    /// <summary>Creates a repository at <c>temp.Root</c> whose first commit holds <c>outside.txt</c> at the root and <c>ws/tracked.txt</c>; returns the workspace directory <c>ws</c>.</summary>
    private static async Task<string> CreateRepositoryAsync(TempWorkspace temp)
    {
        await GitAsync(temp.Root, "init", "-b", "main");
        await GitAsync(temp.Root, "config", "user.name", "Tester");
        await GitAsync(temp.Root, "config", "user.email", "tester@example.invalid");
        temp.WriteText("outside.txt", "outside\n");
        temp.WriteText("ws/tracked.txt", "one\n");
        await GitAsync(temp.Root, "add", "-A");
        await GitAsync(temp.Root, "commit", "-m", "initial");
        return temp.PathOf("ws");
    }

    private static void AddUntrackedFiles(TempWorkspace temp, int count)
    {
        for (var i = 0; i < count; i++)
        {
            temp.WriteText($"ws/f{i:D4}.txt", "x\n");
        }
    }

    /// <summary>Follows <c>nextCursor</c> until the tool stops returning one; returns every page's structured content.</summary>
    private static async Task<List<JsonElement>> CollectPagesAsync(
        McpClient client, string tool, string workspaceId, CancellationToken ct, params (string Key, object? Value)[] pairs)
    {
        var pages = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var all = cursor is null ? pairs : [.. pairs, ("cursor", (object?)cursor)];
            var result = await client.CallToolAsync(tool, Args(workspaceId, all), cancellationToken: ct);
            AssertSucceeded(result);
            var page = Structured(result).Clone();
            pages.Add(page);
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);
        return pages;
    }

    private static async Task<McpClient> ConnectAsync(
        GerrisEngine engine, string workspace, McpProfile profile, CancellationToken ct)
    {
        engine.Workspaces.Open(workspace, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(workspace, profile));
        return await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), ct);
    }

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken ct)
    {
        var result = await client.CallToolAsync("get_workspace", null, cancellationToken: ct);
        Assert.IsFalse(result.IsError ?? false);
        return Structured(result).GetProperty("workspaceId").GetString()!;
    }

    private static Dictionary<string, object?> Args(string workspaceId, params (string Key, object? Value)[] pairs)
    {
        var args = new Dictionary<string, object?> { ["workspaceId"] = workspaceId };
        foreach (var (key, value) in pairs)
        {
            args[key] = value;
        }

        return args;
    }

    private static void AssertSucceeded(CallToolResult result)
    {
        if (result.IsError ?? false)
        {
            Assert.Fail(McpTestHost.CodeOf(result));
        }
    }

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");

    private static async Task GitAsync(string workingDirectory, params string[] arguments) =>
        await GitOutputAsync(workingDirectory, arguments);

    private static async Task<string> GitOutputAsync(string workingDirectory, params string[] arguments)
    {
        var run = await Git.RunAsync(arguments, workingDirectory);
        Assert.IsTrue(run.IsSuccess, $"git {string.Join(' ', arguments)}: {run.Error?.Message}");
        Assert.AreEqual(0, run.Value.ExitCode, $"git {string.Join(' ', arguments)}");
        return run.Value.StandardOutput;
    }
}
