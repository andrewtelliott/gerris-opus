using System.Text;
using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Security;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-281: read-only workspace and document resources through the official MCP client.</summary>
[TestClass]
public sealed class McpResourceTests
{
    [TestMethod]
    public async Task ReadResource_OpenDocumentWithUnsavedEdit_ReturnsLiveText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 3, "ONE")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.ReadResourceAsync(new Uri("gerris://workspace/a.txt"), cancellationToken: cts.Token);

        var text = Assert.IsInstanceOfType<TextResourceContents>(result.Contents.Single());
        Assert.AreEqual("ONE\n", text.Text);
    }

    [TestMethod]
    public async Task ReadResource_FileNotOpen_ReturnsDiskText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("notes/a.txt", "disk\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.ReadResourceAsync(new Uri("gerris://workspace/notes/a.txt"), cancellationToken: cts.Token);

        Assert.AreEqual("disk\n", Assert.IsInstanceOfType<TextResourceContents>(result.Contents.Single()).Text);
    }

    [TestMethod]
    public async Task ReadResource_PercentEncodedSegments_ReadsFileWithSpaces()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("my dir/a b.txt", "spaced\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.ReadResourceAsync(new Uri("gerris://workspace/my%20dir/a%20b.txt"), cancellationToken: cts.Token);

        Assert.AreEqual("spaced\n", Assert.IsInstanceOfType<TextResourceContents>(result.Contents.Single()).Text);
    }

    [TestMethod]
    [DataRow("gerris://workspace/%2E%2E/secret.txt")]
    [DataRow("gerris://workspace/..%2Fsecret.txt")]
    [DataRow("gerris://workspace/a%2Fb.txt")]
    [DataRow("gerris://workspace/../secret.txt")]
    [DataRow("file:///etc/passwd")]
    public void ReadResource_EscapedOrForeignPath_InvalidArgument(string uri)
    {
        // Called on the server directly: the SDK's Uri normalizes dot segments before a client could send them.
        using var temp = TempWorkspace.Create();
        temp.WriteText("secret.txt", "secret\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);

        var error = Assert.Throws<McpProtocolException>(() => McpResources.Read(session, uri));

        StringAssert.StartsWith(error.Message, "invalid_argument:");
    }

    [TestMethod]
    public async Task ReadResource_VersionBehindDocument_StaleVersion()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 3, "ONE")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var error = await Assert.ThrowsAsync<McpException>(async () => await client.ReadResourceAsync(new Uri("gerris://workspace/a.txt?version=1"), cancellationToken: cts.Token));

        StringAssert.Contains(error.Message, "stale_version:");
    }

    [TestMethod]
    public async Task ReadResource_CurrentVersion_ReturnsText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.ReadResourceAsync(new Uri("gerris://workspace/a.txt?version=1"), cancellationToken: cts.Token);

        Assert.AreEqual("one\n", Assert.IsInstanceOfType<TextResourceContents>(result.Contents.Single()).Text);
    }

    [TestMethod]
    public async Task ReadResource_BinaryFile_ClientDecodesBytes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        File.WriteAllBytes(Path.Combine(temp.Root, "image.bin"), [0, 1, 2, 255]);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.ReadResourceAsync(new Uri("gerris://workspace/image.bin"), cancellationToken: cts.Token);

        var blob = Assert.IsInstanceOfType<BlobResourceContents>(result.Contents.Single());
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 255 }, Convert.FromBase64String(Encoding.ASCII.GetString(blob.Blob.Span)));
    }

    [TestMethod]
    public void ReadResource_BinaryFile_WireCarriesBase64Bytes()
    {
        using var temp = TempWorkspace.Create();
        File.WriteAllBytes(Path.Combine(temp.Root, "image.bin"), [0, 1, 2, 255]);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);

        var result = McpResources.Read(session, "gerris://workspace/image.bin");

        var wire = JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ReadResourceResult)));
        StringAssert.Contains(wire, "\"blob\":\"AAEC/w==\"");
    }

    [TestMethod]
    public async Task ReadResource_BinaryFileOverCap_LimitExceeded()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var bytes = new byte[McpResources.MaxBlobBytes + 1];
        bytes[0] = 0;
        File.WriteAllBytes(Path.Combine(temp.Root, "big.bin"), bytes);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var error = await Assert.ThrowsAsync<McpException>(async () => await client.ReadResourceAsync(new Uri("gerris://workspace/big.bin"), cancellationToken: cts.Token));

        StringAssert.Contains(error.Message, "limit_exceeded:");
    }

    [TestMethod]
    public async Task ReadResource_TextOverPageBudget_LimitExceeded()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("long.txt", new string('x', McpPaging.MaxPageBytes + 1));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var error = await Assert.ThrowsAsync<McpException>(async () => await client.ReadResourceAsync(new Uri("gerris://workspace/long.txt"), cancellationToken: cts.Token));

        StringAssert.Contains(error.Message, "limit_exceeded:");
    }

    [TestMethod]
    public async Task ReadResource_MissingFile_NotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var error = await Assert.ThrowsAsync<McpException>(async () => await client.ReadResourceAsync(new Uri("gerris://workspace/absent.txt"), cancellationToken: cts.Token));

        StringAssert.Contains(error.Message, "not_found:");
    }

    [TestMethod]
    public async Task ReadResource_SecretInText_IsMasked()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        const string secret = "SECRETVALUE123";
        temp.WriteText("a.txt", $"token={secret}\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(new SecretRedactor([secret])), cts.Token);

        var result = await client.ReadResourceAsync(new Uri("gerris://workspace/a.txt"), cancellationToken: cts.Token);

        Assert.AreEqual($"token={new string('*', secret.Length)}\n", Assert.IsInstanceOfType<TextResourceContents>(result.Contents.Single()).Text);
    }

    [TestMethod]
    public async Task ReadResource_SecretInErrorMessage_IsMasked()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        const string secret = "SECRETVALUE123";
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(new SecretRedactor([secret])), cts.Token);

        var error = await Assert.ThrowsAsync<McpException>(async () => await client.ReadResourceAsync(new Uri($"gerris://workspace/{secret}.txt"), cancellationToken: cts.Token));

        StringAssert.Contains(error.Message, "not_found:");
        Assert.IsFalse(error.Message.Contains(secret, StringComparison.Ordinal), "The refused path leaked the registered secret.");
    }

    [TestMethod]
    public async Task ListResources_ManyOpenDocuments_PagesEveryDocumentOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        const int count = 400;
        var name = new string('n', 200);
        for (var i = 0; i < count; i++)
        {
            temp.WriteText($"{i:D4}-{name}.txt", "x\n");
        }

        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        for (var i = 0; i < count; i++)
        {
            Assert.IsTrue(engine.Workspaces.Current!.Documents.Open($"{i:D4}-{name}.txt").IsSuccess);
        }

        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        // 400 long URIs exceed one page, so the client gets every entry only by following nextCursor.
        var uris = (await client.ListResourcesAsync(cancellationToken: cts.Token)).Select(r => r.Uri).ToList();

        Assert.AreEqual(count, uris.Count);
        Assert.AreEqual(count, uris.Distinct().Count());
    }

    [TestMethod]
    public async Task ListResourceTemplates_Connected_AdvertisesWorkspaceTemplate()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var templates = await client.ListResourceTemplatesAsync(cancellationToken: cts.Token);

        Assert.AreEqual(McpResources.UriTemplate, templates.Single().UriTemplate);
    }
}
