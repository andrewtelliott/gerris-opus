using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-248: rename, move, copy and delete update the same registry the UI reads and protect dirty and non-empty entries.</summary>
[TestClass]
public sealed class McpFileMutationTests
{
    [TestMethod]
    public async Task RenamePath_FileInFolder_NewNameVisibleToUi()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("notes/a.txt", "x");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var renamed = await client.CallToolAsync("rename_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "notes/a.txt", ["newName"] = "b.txt" }, cancellationToken: cts.Token);

        Assert.IsFalse(renamed.IsError ?? false, Structured(renamed).GetRawText());
        Assert.AreEqual("notes/b.txt", Structured(renamed).GetProperty("path").GetString());
        Assert.IsFalse(File.Exists(temp.PathOf("notes/a.txt")));
        Assert.AreEqual("x", File.ReadAllText(temp.PathOf("notes/b.txt")));
        Assert.IsTrue(engine.Workspaces.Current!.Files.GetMetadata("notes/b.txt").IsSuccess);
    }

    [TestMethod]
    public async Task RenamePath_NewNameWithSeparatorOrCollision_InvalidArgumentOrAlreadyExists()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "A");
        temp.WriteText("b.txt", "B");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var withSeparator = await client.CallToolAsync("rename_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["newName"] = "sub/c.txt" }, cancellationToken: cts.Token);
        var collision = await client.CallToolAsync("rename_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["newName"] = "b.txt" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(withSeparator));
        Assert.AreEqual(ErrorCodes.AlreadyExists, McpTestHost.CodeOf(collision));
        Assert.AreEqual("A", File.ReadAllText(temp.PathOf("a.txt")));
        Assert.AreEqual("B", File.ReadAllText(temp.PathOf("b.txt")));
    }

    [TestMethod]
    public async Task MovePath_FileIntoNewFolder_MovesVisibleToUi()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "A");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var moved = await client.CallToolAsync("move_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["source"] = "a.txt", ["destination"] = "dir/a.txt" }, cancellationToken: cts.Token);

        Assert.IsFalse(moved.IsError ?? false, Structured(moved).GetRawText());
        Assert.IsFalse(File.Exists(temp.PathOf("a.txt")));
        Assert.AreEqual("A", File.ReadAllText(temp.PathOf("dir/a.txt")));
        Assert.IsTrue(engine.Workspaces.Current!.Files.GetMetadata("dir/a.txt").IsSuccess);
        Assert.IsFalse(engine.Workspaces.Current.Files.GetMetadata("a.txt").IsSuccess);
    }

    [TestMethod]
    public async Task MovePath_DestinationEscapingWorkspace_OutsideWorkspaceAndSourceKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "A");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var escaped = await client.CallToolAsync("move_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["source"] = "a.txt", ["destination"] = "../escaped.txt" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(escaped));
        Assert.AreEqual("A", File.ReadAllText(temp.PathOf("a.txt")));
    }

    [TestMethod]
    public async Task CopyPath_File_CopyCreatedAndSourceKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "A");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var copied = await client.CallToolAsync("copy_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["source"] = "a.txt", ["destination"] = "copy/a.txt" }, cancellationToken: cts.Token);

        Assert.IsFalse(copied.IsError ?? false, Structured(copied).GetRawText());
        Assert.AreEqual("A", File.ReadAllText(temp.PathOf("a.txt")));
        Assert.AreEqual("A", File.ReadAllText(temp.PathOf("copy/a.txt")));
        Assert.IsTrue(engine.Workspaces.Current!.Files.GetMetadata("copy/a.txt").IsSuccess);
    }

    [TestMethod]
    public async Task DeletePath_NonEmptyDirectoryWithoutRecursive_InvalidStateAndTreeKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("dir/inner.txt", "I");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var refused = await client.CallToolAsync("delete_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "dir" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(refused));
        Assert.AreEqual("I", File.ReadAllText(temp.PathOf("dir/inner.txt")));
    }

    [TestMethod]
    public async Task DeletePath_RecursiveDirectory_RemovesTreeVisibleToUi()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("dir/inner.txt", "I");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var deleted = await client.CallToolAsync("delete_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "dir", ["recursive"] = true }, cancellationToken: cts.Token);

        Assert.IsFalse(deleted.IsError ?? false, Structured(deleted).GetRawText());
        Assert.IsFalse(Directory.Exists(temp.PathOf("dir")));
        Assert.IsFalse(engine.Workspaces.Current!.Files.GetMetadata("dir").IsSuccess);
    }

    [TestMethod]
    public async Task DeletePath_RecursiveDirectoryContainingGit_PermissionDeniedAndTreeKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("dir/sub/.git/HEAD", "ref: refs/heads/main");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var refused = await client.CallToolAsync("delete_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "dir", ["recursive"] = true }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(refused));
        Assert.IsTrue(File.Exists(temp.PathOf("dir/sub/.git/HEAD")));
    }

    [TestMethod]
    public async Task DeletePath_WorkspaceRoot_PermissionDeniedAndWorkspaceKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "A");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var refused = await client.CallToolAsync("delete_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = ".", ["recursive"] = true }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(refused));
        Assert.IsTrue(File.Exists(temp.PathOf("a.txt")));
    }

    [TestMethod]
    public async Task MovePath_DirectoryContainingGit_PermissionDeniedAndSourceKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("repo/.git/HEAD", "ref: refs/heads/main");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var refused = await client.CallToolAsync("move_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["source"] = "repo", ["destination"] = "moved" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(refused));
        Assert.IsTrue(File.Exists(temp.PathOf("repo/.git/HEAD")));
        Assert.IsFalse(Directory.Exists(temp.PathOf("moved")));
    }

    [TestMethod]
    public async Task RenamePath_DirectoryContainingGit_PermissionDeniedAndSourceKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("repo/.git/HEAD", "ref: refs/heads/main");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var refused = await client.CallToolAsync("rename_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "repo", ["newName"] = "renamed" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(refused));
        Assert.IsTrue(File.Exists(temp.PathOf("repo/.git/HEAD")));
        Assert.IsFalse(Directory.Exists(temp.PathOf("renamed")));
    }

    [TestMethod]
    public async Task DeletePath_DirtyOpenDocument_UnsavedChangesAndFileKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one two");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        await MakeDirtyAsync(client, workspaceId, cts.Token);

        var refused = await client.CallToolAsync("delete_path", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(refused));
        Assert.AreEqual("one two", File.ReadAllText(temp.PathOf("a.txt")));
    }

    /// <summary>Opens a.txt through the document tools and applies an edit, leaving the document dirty.</summary>
    private static async Task MakeDirtyAsync(McpClient client, string workspaceId, CancellationToken cancellationToken)
    {
        var read = Structured(await client.CallToolAsync(
            "read_document",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt" },
            cancellationToken: cancellationToken));
        var version = read.GetProperty("version").GetInt64();
        var applied = await client.CallToolAsync(
            "apply_edits",
            new Dictionary<string, object?>
            {
                ["workspaceId"] = workspaceId,
                ["path"] = "a.txt",
                ["expectedVersion"] = version,
                ["edits"] = new[] { new Dictionary<string, object?> { ["offset"] = 0, ["length"] = 3, ["text"] = "ONE" } },
            },
            cancellationToken: cancellationToken);
        Assert.IsFalse(applied.IsError ?? false);
    }

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken) =>
        Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken))
            .GetProperty("workspaceId").GetString()!;

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
