using System.IO;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-252: save, save-all and reload through MCP; the file on disk and the shared document both change.</summary>
[TestClass]
public sealed class McpDocumentPersistenceTests
{
    [TestMethod]
    public async Task SaveDocument_DirtyDocument_WritesFileAndClearsDirtyState()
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

        var result = await client.CallToolAsync("save_document", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual("fresh\n", File.ReadAllText(temp.PathOf("a.txt")));
        var info = await client.CallToolAsync("get_document_info", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);
        Assert.IsFalse(McpDocumentTestKit.Structured(info).GetProperty("dirty").GetBoolean());
    }

    [TestMethod]
    public async Task SaveDocument_ChangedOnDiskWithoutForce_ReturnsConflictAndKeepsFile()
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
        File.WriteAllText(temp.PathOf("a.txt"), "external\n");

        var result = await client.CallToolAsync("save_document", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.Conflict, McpTestHost.CodeOf(result));
        Assert.AreEqual("external\n", File.ReadAllText(temp.PathOf("a.txt")));
    }

    [TestMethod]
    public async Task SaveAllDocuments_TwoDirtyDocuments_SavesBothAndReportsCounts()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        temp.WriteText("b.txt", "two\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var a = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        var b = engine.Workspaces.Current!.Documents.Open("b.txt").Value;
        Assert.IsTrue(a.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 0, "A")]).IsSuccess);
        Assert.IsTrue(b.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 0, "B")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("save_all_documents", McpDocumentTestKit.Args(workspaceId), cancellationToken: cts.Token);

        var summary = McpDocumentTestKit.Structured(result);
        Assert.AreEqual(2, summary.GetProperty("saved").GetInt32());
        Assert.AreEqual(0, summary.GetProperty("failedCount").GetInt32());
        Assert.AreEqual("Aone\n", File.ReadAllText(temp.PathOf("a.txt")));
        Assert.AreEqual("Btwo\n", File.ReadAllText(temp.PathOf("b.txt")));
    }

    [TestMethod]
    public async Task ReloadDocument_DirtyWithoutDiscard_ReturnsInvalidStateAndKeepsUnsavedText()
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

        var result = await client.CallToolAsync("reload_document", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("fresh\n", document.Current.Snapshot.GetText(0, document.Current.Snapshot.Length));
    }

    [TestMethod]
    public async Task ReloadDocument_DirtyWithDiscard_ReplacesTextWithFileContent()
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

        var result = await client.CallToolAsync(
            "reload_document",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("discardChanges", true)),
            cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("one\n", document.Current.Snapshot.GetText(0, document.Current.Snapshot.Length));
    }

    [TestMethod]
    [DataRow("save_document")]
    [DataRow("save_all_documents")]
    [DataRow("reload_document")]
    public async Task PersistenceTool_ReadOnlyProfile_ReturnsPermissionDeniedToolError(string tool)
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
