using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-251: whole-text replace, undo and redo through MCP, on the document the editor shares.</summary>
[TestClass]
public sealed class McpDocumentEditTests
{
    [TestMethod]
    public async Task ReplaceDocument_CurrentVersion_ReplacesTextAndUiSeesIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\ntwo\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "replace_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("expectedVersion", 1), ("text", "fresh\n")),
            cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(2L, McpDocumentTestKit.Structured(result).GetProperty("version").GetInt64());
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("fresh\n", document.Current.Snapshot.GetText());
    }

    [TestMethod]
    public async Task ReplaceDocument_StaleExpectedVersion_ReturnsStaleVersionAndLeavesTextUnchanged()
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
            "replace_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("expectedVersion", 7), ("text", "fresh\n")),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("one\n", document.Current.Snapshot.GetText());
    }

    [TestMethod]
    public async Task ReplaceDocument_ExpectedVersionBelowOne_ReturnsInvalidArgumentToolError()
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
            "replace_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("expectedVersion", 0), ("text", "fresh\n")),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task UndoEdit_AfterReplace_RestoresPreviousTextInTheSharedDocument()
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
        await client.CallToolAsync(
            "replace_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("expectedVersion", 1), ("text", "fresh\n")),
            cancellationToken: cts.Token);

        var result = await client.CallToolAsync("undo_edit", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(3L, McpDocumentTestKit.Structured(result).GetProperty("version").GetInt64());
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("one\n", document.Current.Snapshot.GetText());
    }

    [TestMethod]
    public async Task UndoEdit_NothingToUndo_ReturnsInvalidStateToolError()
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

        var result = await client.CallToolAsync("undo_edit", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task RedoEdit_AfterUndo_ReappliesTheReplacement()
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
        await client.CallToolAsync(
            "replace_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("expectedVersion", 1), ("text", "fresh\n")),
            cancellationToken: cts.Token);
        await client.CallToolAsync("undo_edit", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        var result = await client.CallToolAsync("redo_edit", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("fresh\n", document.Current.Snapshot.GetText());
    }

    [TestMethod]
    public async Task ApplyEdits_CurrentVersion_AppliesBatchVisibleInUi()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\ntwo\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
        var edits = new List<Dictionary<string, object?>>
        {
            new() { ["offset"] = 0, ["length"] = 3, ["text"] = "ONE" },
            new() { ["offset"] = 4, ["length"] = 3, ["text"] = "TWO" },
        };

        var result = await client.CallToolAsync(
            "apply_edits",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("expectedVersion", 1), ("edits", edits)),
            cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("ONE\nTWO\n", document.Current.Snapshot.GetText(0, document.Current.Snapshot.Length));
    }

    [TestMethod]
    public async Task ApplyEdits_StaleVersion_ReturnsStaleVersionAndLeavesTextUnchanged()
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
        var edits = new List<Dictionary<string, object?>>
        {
            new() { ["offset"] = 0, ["length"] = 0, ["text"] = "y" },
        };

        var result = await client.CallToolAsync(
            "apply_edits",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("expectedVersion", 1), ("edits", edits)),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        Assert.AreEqual("xone\n", open.Document.Current.Snapshot.GetText(0, open.Document.Current.Snapshot.Length));
    }

    [TestMethod]
    [DataRow("replace_document")]
    [DataRow("undo_edit")]
    [DataRow("redo_edit")]
    public async Task EditTool_ReadOnlyProfile_ReturnsPermissionDeniedToolError(string tool)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync(tool, new Dictionary<string, object?>(), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }
}
