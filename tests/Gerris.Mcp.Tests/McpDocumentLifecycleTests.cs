using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-249: open, close, list and describe documents through MCP; the editor's workspace is the one changed.</summary>
[TestClass]
public sealed class McpDocumentLifecycleTests
{
    [TestMethod]
    public async Task Open_ExistingFile_OpensSharedDocumentAtVersionOne()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("open_document", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        var state = McpDocumentTestKit.Structured(result);
        Assert.AreEqual("a.txt", state.GetProperty("path").GetString());
        Assert.AreEqual(1L, state.GetProperty("version").GetInt64());
        Assert.IsFalse(state.GetProperty("dirty").GetBoolean());
        Assert.IsNotNull(engine.Workspaces.Current!.Documents.Find("a.txt"));
    }

    [TestMethod]
    public async Task Open_MissingFile_ReturnsNotFoundToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("open_document", McpDocumentTestKit.Args(workspaceId, ("path", "missing.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task Open_PathOutsideWorkspace_ReturnsOutsideWorkspaceToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("open_document", McpDocumentTestKit.Args(workspaceId, ("path", "../outside.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task Close_CleanDocument_RemovesItFromTheUi()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("close_document", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.IsNull(engine.Workspaces.Current!.Documents.Find("a.txt"));
    }

    [TestMethod]
    public async Task Close_DirtyDocumentWithDefaultPolicy_ReturnsInvalidStateAndKeepsDocument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 0, "x")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("close_document", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
        Assert.IsNotNull(engine.Workspaces.Current!.Documents.Find("a.txt"));
    }

    [TestMethod]
    public async Task Close_DirtyDocumentDiscardOnReadOnlyProfile_ReturnsPermissionDeniedAndKeepsDocument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 0, "x")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "close_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("unsavedPolicy", "discard")),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.IsNotNull(engine.Workspaces.Current!.Documents.Find("a.txt"));
    }

    [TestMethod]
    public async Task Close_UnknownPolicy_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "close_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("unsavedPolicy", "forget")),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ListOpenDocuments_TwoOpenDocuments_ListsBothWithoutCursor()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        temp.WriteText("b.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("b.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("list_open_documents", McpDocumentTestKit.Args(workspaceId), cancellationToken: cts.Token);

        var list = McpDocumentTestKit.Structured(result);
        Assert.AreEqual(2, list.GetProperty("documents").GetArrayLength());
        Assert.AreEqual(JsonValueKind.Null, list.GetProperty("nextCursor").ValueKind);
    }

    [TestMethod]
    public async Task GetDocumentInfo_OpenCSharpFile_ReturnsDetectedLanguage()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", "class A {}\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.cs").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_info", McpDocumentTestKit.Args(workspaceId, ("path", "a.cs")), cancellationToken: cts.Token);

        Assert.AreEqual("csharp", McpDocumentTestKit.Structured(result).GetProperty("language").GetString());
    }

    [TestMethod]
    public async Task GetDocumentInfo_NotOpen_ReturnsNotFoundToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_info", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }
}
