using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-253: unsaved documents and the changed lines of a document against its file on disk, through MCP.</summary>
[TestClass]
public sealed class McpDocumentDiffTests
{
    [TestMethod]
    public async Task GetDocumentDiff_EditedLine_ReturnsRemovedAndAddedLine()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\ntwo\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(4, 3, "TWO")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_diff", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        var diff = McpDocumentTestKit.Structured(result);
        Assert.AreEqual(2, diff.GetProperty("changedLines").GetInt32());
        var changes = diff.GetProperty("changes").EnumerateArray().ToArray();
        Assert.AreEqual("removed", changes[0].GetProperty("kind").GetString());
        Assert.AreEqual("two", changes[0].GetProperty("text").GetString());
        Assert.AreEqual("added", changes[1].GetProperty("kind").GetString());
        Assert.AreEqual("TWO", changes[1].GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task GetDocumentDiff_UnchangedDocument_ReturnsNoChanges()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_diff", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.AreEqual(0, McpDocumentTestKit.Structured(result).GetProperty("changedLines").GetInt32());
    }

    [TestMethod]
    public async Task GetDocumentDiff_OnlyFinalNewlineDiffers_ReportsNoLinesAndFinalNewlineChanged()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(3, 0, "\n")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_diff", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        var diff = McpDocumentTestKit.Structured(result);
        Assert.AreEqual(0, diff.GetProperty("changedLines").GetInt32());
        Assert.IsTrue(diff.GetProperty("finalNewlineChanged").GetBoolean());
    }

    [TestMethod]
    public async Task GetDocumentDiff_NotOpen_ReturnsNotFoundToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_diff", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetUnsavedChanges_OneDirtyOneClean_ListsOnlyTheDirtyDocument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        temp.WriteText("b.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var a = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("b.txt").IsSuccess);
        Assert.IsTrue(a.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 0, "x")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_unsaved_changes", McpDocumentTestKit.Args(workspaceId), cancellationToken: cts.Token);

        var documents = McpDocumentTestKit.Structured(result).GetProperty("documents").EnumerateArray().ToArray();
        Assert.AreEqual(1, documents.Length);
        Assert.AreEqual("a.txt", documents[0].GetProperty("path").GetString());
        Assert.IsTrue(documents[0].GetProperty("dirty").GetBoolean());
    }
}
