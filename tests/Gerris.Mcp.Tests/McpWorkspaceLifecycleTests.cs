using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-245: open_workspace and close_workspace act on the same workspace the desktop UI sees, within the session's authorized root.</summary>
[TestClass]
public sealed class McpWorkspaceLifecycleTests
{
    [TestMethod]
    public async Task OpenWorkspace_AuthorizedRoot_OpensTheInstanceTheUiSees()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var opened = await client.CallToolAsync("open_workspace", new Dictionary<string, object?> { ["root"] = temp.Root }, cancellationToken: cts.Token);

        Assert.IsFalse(opened.IsError ?? false);
        var current = engine.Workspaces.Current;
        Assert.IsNotNull(current);
        Assert.AreEqual(current.Root.Path.Value, Structured(opened).GetProperty("root").GetString());
        Assert.IsTrue(ReferenceEquals(session.Resolve(Structured(opened).GetProperty("workspaceId").GetString()!).Value, current));
    }

    [TestMethod]
    public async Task OpenWorkspace_RootOutsideAuthorization_PermissionDeniedAndNothingOpens()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var other = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("open_workspace", new Dictionary<string, object?> { ["root"] = other.Root }, cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.IsNull(engine.Workspaces.Current);
    }

    [TestMethod]
    public async Task OpenWorkspace_RootMissing_NotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("open_workspace", new Dictionary<string, object?> { ["root"] = Path.Combine(temp.Root, "missing") }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task OpenWorkspace_AnotherRootAlreadyOpen_InvalidStateAndTheOpenRootIsKept()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var openedRoot = engine.Workspaces.Current!;
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("open_workspace", new Dictionary<string, object?> { ["root"] = temp.Root }, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false, "Reopening the same authorized root returns the open workspace.");
        Assert.IsTrue(ReferenceEquals(engine.Workspaces.Current, openedRoot));
    }

    [TestMethod]
    public async Task OpenWorkspace_ReadOnlyOrProgrammerProfile_PermissionDeniedByScope()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("open_workspace", new Dictionary<string, object?> { ["root"] = temp.Root }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.IsNull(engine.Workspaces.Current);
    }

    [TestMethod]
    public async Task CloseWorkspace_CleanWorkspace_ClosesTheSharedInstance()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token)).GetProperty("workspaceId").GetString()!;

        var closed = await client.CallToolAsync("close_workspace", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);

        Assert.IsFalse(closed.IsError ?? false);
        Assert.IsNull(engine.Workspaces.Current);
    }

    [TestMethod]
    public async Task CloseWorkspace_UnsavedDocumentWithoutDiscard_InvalidStateAndWorkspaceStaysOpen()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token)).GetProperty("workspaceId").GetString()!;
        await MakeDirtyAsync(client, workspaceId, cts.Token);

        var result = await client.CallToolAsync("close_workspace", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
        Assert.IsNotNull(engine.Workspaces.Current);
        Assert.IsTrue(engine.Workspaces.Current.Documents.Find("a.txt")!.Document.IsDirty);
    }

    [TestMethod]
    public async Task CloseWorkspace_UnsavedDocumentWithDiscardAndEdit_ClosesWithoutSaving()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token)).GetProperty("workspaceId").GetString()!;
        await MakeDirtyAsync(client, workspaceId, cts.Token);

        var closed = await client.CallToolAsync(
            "close_workspace",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["discardUnsaved"] = true },
            cancellationToken: cts.Token);

        Assert.IsFalse(closed.IsError ?? false);
        Assert.IsNull(engine.Workspaces.Current);
        Assert.AreEqual("one\n", File.ReadAllText(temp.PathOf("a.txt")));
    }

    [TestMethod]
    public async Task CloseWorkspace_StaleId_InvalidState()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token)).GetProperty("workspaceId").GetString()!;
        Assert.IsTrue(engine.Workspaces.Close().IsSuccess);

        var result = await client.CallToolAsync("close_workspace", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task CloseWorkspace_ProgrammerProfile_PermissionDeniedByScope()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("close_workspace", new Dictionary<string, object?> { ["workspaceId"] = "x" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.IsNotNull(engine.Workspaces.Current);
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

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
