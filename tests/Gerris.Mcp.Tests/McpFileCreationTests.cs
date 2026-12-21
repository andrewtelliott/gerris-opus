using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-247: create_file and create_directory make new entries only and stay inside the workspace.</summary>
[TestClass]
public sealed class McpFileCreationTests
{
    [TestMethod]
    public async Task CreateFile_NewPath_WritesFileVisibleToUiAndListing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var created = await client.CallToolAsync("create_file", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "notes/new.txt", ["text"] = "hello" }, cancellationToken: cts.Token);

        Assert.IsFalse(created.IsError ?? false, Structured(created).GetRawText());
        Assert.IsTrue(Structured(created).TryGetProperty("path", out var createdPath) && createdPath.GetString() == "notes/new.txt", Structured(created).GetRawText());
        Assert.AreEqual("hello", File.ReadAllText(temp.PathOf("notes/new.txt")));
        Assert.IsTrue(engine.Workspaces.Current!.Files.GetMetadata("notes/new.txt").IsSuccess);
        var listed = Structured(await client.CallToolAsync("list_files", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "notes" }, cancellationToken: cts.Token));
        CollectionAssert.AreEqual(new[] { "notes/new.txt" }, Paths(listed));
    }

    [TestMethod]
    public async Task CreateFile_ExistingPath_AlreadyExistsAndKeepsContent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "original");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("create_file", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["text"] = "replaced" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.AlreadyExists, McpTestHost.CodeOf(result));
        Assert.AreEqual("original", File.ReadAllText(temp.PathOf("a.txt")));
    }

    [TestMethod]
    [DataRow(".git/hooks/pre-commit")]
    [DataRow(".GIT/hooks/pre-commit")]
    public async Task CreateFile_GitMetadataPath_PermissionDeniedAndWritesNothing(string path)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory(".git/hooks");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("create_file", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = path, ["text"] = "#!/bin/sh\n" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.IsFalse(File.Exists(temp.PathOf(".git/hooks/pre-commit")));
    }

    [TestMethod]
    public async Task CreateFile_PathEscapingWorkspace_OutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("create_file", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "../escape.txt" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
        Assert.IsFalse(File.Exists(Path.Combine(Path.GetDirectoryName(temp.Root)!, "escape.txt")));
    }

    [TestMethod]
    public async Task CreateDirectory_NewPath_CreatesDirectoryVisibleToUi()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var created = await client.CallToolAsync("create_directory", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "src/lib" }, cancellationToken: cts.Token);

        Assert.IsFalse(created.IsError ?? false, Structured(created).GetRawText());
        Assert.IsTrue(Structured(created).TryGetProperty("kind", out var createdKind) && createdKind.GetString() == "directory", Structured(created).GetRawText());
        Assert.IsTrue(Directory.Exists(temp.PathOf("src/lib")));
        Assert.IsTrue(engine.Workspaces.Current!.Files.GetMetadata("src/lib").IsSuccess);
    }

    [TestMethod]
    public async Task CreateDirectory_ExistingPathOrEscape_AlreadyExistsOrOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("taken");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var collision = await client.CallToolAsync("create_directory", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "taken" }, cancellationToken: cts.Token);
        var escape = await client.CallToolAsync("create_directory", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "../../up" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.AlreadyExists, McpTestHost.CodeOf(collision));
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(escape));
    }

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken) =>
        Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken))
            .GetProperty("workspaceId").GetString()!;

    private static string[] Paths(JsonElement page) =>
        page.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("path").GetString()!).ToArray();

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
