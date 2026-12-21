using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp;
using Gerris.TestKit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Languages.Tests.Lsp;

[TestClass]
public sealed class LspDocumentSyncTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;

    [TestMethod]
    public async Task OpenAsync_SendsDidOpenWithCurrentUnsavedText()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":2}");
        var document = NewDocument("a");
        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(1, "bc")]).IsSuccess);
        var sync = new LspDocumentSync(lsp, document, AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt")));

        var open = await sync.OpenAsync("plaintext");

        Assert.IsTrue(open.IsSuccess);
        var message = await fake.ReceiveAsync();
        Assert.AreEqual("textDocument/didOpen", message.Method);
        var textDocument = message.Params.GetProperty("textDocument");
        Assert.AreEqual("plaintext", textDocument.GetProperty("languageId").GetString());
        Assert.AreEqual(2, textDocument.GetProperty("version").GetInt64());
        Assert.AreEqual("abc", textDocument.GetProperty("text").GetString());
        Assert.AreEqual(LspFileUri.ToUri(AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt"))).AbsoluteUri, textDocument.GetProperty("uri").GetString());
        await sync.CloseAsync();
    }

    [TestMethod]
    public async Task OpenAsync_CalledTwice_SecondFailsAndSendsNothing()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":2}");
        var sync = NewSync(lsp, workspace);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        Assert.AreEqual("textDocument/didOpen", (await fake.ReceiveAsync()).Method);

        var second = await sync.OpenAsync("plaintext");

        Assert.AreEqual("already_opened", second.Error!.Details!["reason"]);
        Assert.IsTrue((await sync.CloseAsync()).IsSuccess);
        Assert.AreEqual("textDocument/didClose", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task CloseAsync_SendsDidCloseOnceThenRefusesFurtherCloses()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":2}");
        var sync = NewSync(lsp, workspace);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        Assert.AreEqual("textDocument/didOpen", (await fake.ReceiveAsync()).Method);

        var close = await sync.CloseAsync();
        var second = await sync.CloseAsync();

        Assert.IsTrue(close.IsSuccess);
        Assert.AreEqual("textDocument/didClose", (await fake.ReceiveAsync()).Method);
        Assert.AreEqual("closed", second.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task CloseAsync_BeforeOpen_FailsWithNotOpen()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        await InitializeAsync(lsp, new FakeLanguageServer(server), root, "{\"openClose\":true,\"change\":2}");

        var result = await NewSync(lsp, workspace).CloseAsync();

        Assert.AreEqual("not_open", result.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task OpenAsync_BeforeInitialize_FailsWithoutSubscribing()
    {
        using var workspace = TempWorkspace.Create();
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var document = NewDocument("a");
        var sync = new LspDocumentSync(lsp, document, AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt")));

        var result = await sync.OpenAsync("plaintext");

        Assert.AreEqual("not_initialized", result.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task OpenAsync_SyncKindNone_SendsNothingForOpenOrClose()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "0");
        var sync = NewSync(lsp, workspace);

        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        Assert.IsTrue((await sync.CloseAsync()).IsSuccess);

        // Nothing was written before this sentinel, so it is the next frame the server reads.
        Assert.IsTrue((await lsp.NotifyAsync("sentinel")).IsSuccess);
        Assert.AreEqual("sentinel", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task OpenAsync_InvalidTextDocumentSync_FailsWithProviderFailure()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        await InitializeAsync(lsp, new FakeLanguageServer(server), root, "7");

        var result = await NewSync(lsp, workspace).OpenAsync("plaintext");

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }

    private static Document NewDocument(string text) =>
        new(TextBuffer.FromText(text), DocumentFormat.Default);

    private static LspDocumentSync NewSync(LspClient client, TempWorkspace workspace) =>
        new(client, NewDocument("a"), AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt")));

    /// <summary>Runs the initialize handshake, answering with <paramref name="textDocumentSyncJson"/> as the server's sync provider.</summary>
    private static async Task InitializeAsync(LspClient client, FakeLanguageServer server, WorkspaceRoot root, string textDocumentSyncJson)
    {
        var init = client.InitializeAsync(root);
        await server.RespondAsync(await server.ReceiveAsync(), $"{{\"capabilities\":{{\"textDocumentSync\":{textDocumentSyncJson}}}}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
        _ = await server.ReceiveAsync();
    }
}
