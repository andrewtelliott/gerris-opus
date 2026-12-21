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
