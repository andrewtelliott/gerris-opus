using System.Text;
using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp;
using Gerris.Languages.Lsp.Results;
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

    [TestMethod]
    [DataRow("utf-8")]
    [DataRow("utf-16")]
    public async Task OnChanged_RandomEdits_ServerTextMatchesDocumentInNegotiatedEncoding(string encoding)
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":2}", encoding);
        var document = NewDocument("héllo 😀\r\nworld 😀x\r\n");
        var sync = new LspDocumentSync(lsp, document, AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt")));
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        var opened = await fake.ReceiveAsync();
        var serverText = opened.Params.GetProperty("textDocument").GetProperty("text").GetString()!;
        var random = new Random(7);

        for (var step = 0; step < 200; step++)
        {
            var edits = RandomEdits(random, document.Current.Snapshot.GetText());
            Assert.IsTrue(document.ApplyEdits(document.Current.Version, edits).IsSuccess);

            var message = await fake.ReceiveAsync();
            Assert.AreEqual("textDocument/didChange", message.Method);
            Assert.AreEqual(document.Current.Version.Value, message.Params.GetProperty("textDocument").GetProperty("version").GetInt64());
            serverText = ApplyReference(serverText, message.Params.GetProperty("contentChanges"), encoding == "utf-8");
            Assert.AreEqual(document.Current.Snapshot.GetText(), serverText, $"step {step}");
        }

        Assert.IsTrue((await sync.CloseAsync()).IsSuccess);
    }

    [TestMethod]
    public async Task OnChanged_FullSync_SendsWholeTextWithoutRange()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "1");
        var document = NewDocument("ab");
        var sync = NewSync(lsp, workspace, document);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        _ = await fake.ReceiveAsync();

        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(1, "🙂")]).IsSuccess);

        var message = await fake.ReceiveAsync();
        var change = message.Params.GetProperty("contentChanges");
        Assert.AreEqual(1, change.GetArrayLength());
        Assert.IsFalse(change[0].TryGetProperty("range", out _));
        Assert.AreEqual("a🙂b", change[0].GetProperty("text").GetString());
        Assert.AreEqual(2, message.Params.GetProperty("textDocument").GetProperty("version").GetInt64());
    }

    [TestMethod]
    public async Task OnChanged_SyncKindNone_SendsNoChange()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":0}");
        var document = NewDocument("ab");
        var sync = NewSync(lsp, workspace, document);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        _ = await fake.ReceiveAsync();

        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(1, "x")]).IsSuccess);

        // Nothing was written after the open, so the sentinel is the next frame the server reads.
        Assert.IsTrue((await lsp.NotifyAsync("sentinel")).IsSuccess);
        Assert.AreEqual("sentinel", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task OnChanged_OpenCloseNotOffered_SendsNoChange()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"change\":2}");
        var document = NewDocument("ab");
        var sync = NewSync(lsp, workspace, document);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);

        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(1, "x")]).IsSuccess);

        Assert.IsTrue((await lsp.NotifyAsync("sentinel")).IsSuccess);
        Assert.AreEqual("sentinel", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task OnChanged_EditSplittingCrlf_ResendsWholeDocumentWithNewVersion()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":2}", "utf-8");
        var document = NewDocument("a\r\nb");
        var sync = NewSync(lsp, workspace, document);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        _ = await fake.ReceiveAsync();

        // Offset 2 is between '\r' and '\n': no LSP position names it, so the document is resent.
        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(2, "x")]).IsSuccess);

        Assert.AreEqual("textDocument/didClose", (await fake.ReceiveAsync()).Method);
        var reopened = await fake.ReceiveAsync();
        Assert.AreEqual("textDocument/didOpen", reopened.Method);
        var textDocument = reopened.Params.GetProperty("textDocument");
        Assert.AreEqual(2, textDocument.GetProperty("version").GetInt64());
        Assert.AreEqual("a\rx\nb", textDocument.GetProperty("text").GetString());
        Assert.IsTrue((await sync.CloseAsync()).IsSuccess);
    }

    [TestMethod]
    public async Task NotifySavedAsync_IncludeTextRequested_SendsSavedText()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":0,\"save\":{\"includeText\":true}}");
        var document = NewDocument("a");
        var sync = NewSync(lsp, workspace, document);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        Assert.AreEqual("textDocument/didOpen", (await fake.ReceiveAsync()).Method);
        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(1, "bc")]).IsSuccess);

        var saved = await sync.NotifySavedAsync(document.CaptureSavePoint());

        Assert.IsTrue(saved.IsSuccess);
        var message = await fake.ReceiveAsync();
        Assert.AreEqual("textDocument/didSave", message.Method);
        Assert.AreEqual("abc", message.Params.GetProperty("text").GetString());
        var uri = LspFileUri.ToUri(AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt"))).AbsoluteUri;
        Assert.AreEqual(uri, message.Params.GetProperty("textDocument").GetProperty("uri").GetString());
    }

    [TestMethod]
    public async Task NotifySavedAsync_IncludeTextNotRequested_OmitsText()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":0,\"save\":true}");
        var sync = NewSync(lsp, workspace);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        Assert.AreEqual("textDocument/didOpen", (await fake.ReceiveAsync()).Method);

        Assert.IsTrue((await sync.NotifySavedAsync(NewDocument("a").CaptureSavePoint())).IsSuccess);

        var message = await fake.ReceiveAsync();
        Assert.AreEqual("textDocument/didSave", message.Method);
        Assert.IsFalse(message.Params.TryGetProperty("text", out _));
    }

    [TestMethod]
    public async Task NotifySavedAsync_SaveNotOffered_SendsNothing()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":0}");
        var sync = NewSync(lsp, workspace);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        Assert.AreEqual("textDocument/didOpen", (await fake.ReceiveAsync()).Method);

        Assert.IsTrue((await sync.NotifySavedAsync(NewDocument("a").CaptureSavePoint())).IsSuccess);
        await lsp.NotifyAsync("sentinel");

        Assert.AreEqual("sentinel", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task NotifySavedAsync_NotOpen_FailsWithInvalidState()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":0,\"save\":true}");
        var sync = NewSync(lsp, workspace);

        var result = await sync.NotifySavedAsync(NewDocument("a").CaptureSavePoint());

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual("not_open", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task OpenAsync_CancelledWhileQueuedBehindBlockedWrite_StillSendsOpenBeforeChange()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":2}");
        var document = NewDocument("a");
        var sync = NewSync(lsp, workspace, document);
        // The server does not read, so this write blocks the pump before the open is written.
        var filler = lsp.NotifyAsync("filler", FillerParameters());
        using var cancellation = new CancellationTokenSource();
        var open = sync.OpenAsync("plaintext", cancellation.Token);
        cancellation.Cancel();

        var opened = await open;
        Assert.AreEqual(ErrorCodes.Cancelled, opened.Error!.Code);
        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(1, "bc")]).IsSuccess);

        Assert.AreEqual("filler", (await fake.ReceiveAsync()).Method);
        Assert.IsTrue((await filler).IsSuccess);
        var didOpen = await fake.ReceiveAsync();
        Assert.AreEqual("textDocument/didOpen", didOpen.Method);
        var serverText = didOpen.Params.GetProperty("textDocument").GetProperty("text").GetString()!;
        var change = await fake.ReceiveAsync();
        Assert.AreEqual("textDocument/didChange", change.Method);
        serverText = ApplyReference(serverText, change.Params.GetProperty("contentChanges"), utf8: false);
        Assert.AreEqual("abc", serverText);
        Assert.IsTrue((await sync.CloseAsync()).IsSuccess);
    }

    [TestMethod]
    [DataRow("{\"openClose\":true,\"change\":1,\"save\":true}")]
    [DataRow("{\"openClose\":true,\"change\":2,\"save\":true}")]
    public async Task OnChanged_ServerNotReading_QueueStaysBoundedAndFinalTextMatches(string textDocumentSyncJson)
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, textDocumentSyncJson);
        var document = NewDocument("start\r\n");
        var sync = NewSync(lsp, workspace, document);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        var filler = lsp.NotifyAsync("filler", FillerParameters());
        var random = new Random(11);

        for (var step = 0; step < 1000; step++)
        {
            var edits = RandomEdits(random, document.Current.Snapshot.GetText());
            Assert.IsTrue(document.ApplyEdits(document.Current.Version, edits).IsSuccess);
            Assert.IsTrue(sync.PendingChanges <= LspDocumentSync.MaxPendingChanges, $"step {step}");
        }

        // The save is queued behind every change, so reading up to didSave reads the whole queue in order. A collapse
        // may queue a didClose and didOpen resync before it; the model applies them like any other frame.
        var sentinel = sync.NotifySavedAsync(document.CaptureSavePoint());
        string? serverText = null;
        while (true)
        {
            var message = await fake.ReceiveAsync();
            switch (message.Method)
            {
                case "filler":
                    continue;
                case "textDocument/didOpen":
                    serverText = message.Params.GetProperty("textDocument").GetProperty("text").GetString();
                    break;
                case "textDocument/didChange":
                    var contentChanges = message.Params.GetProperty("contentChanges");
                    serverText = contentChanges[0].TryGetProperty("range", out _)
                        ? ApplyReference(serverText!, contentChanges, utf8: false)
                        : contentChanges[0].GetProperty("text").GetString();
                    break;
                case "textDocument/didSave":
                    break;
            }

            if (message.Method == "textDocument/didSave")
            {
                break;
            }
        }

        Assert.IsTrue((await sentinel).IsSuccess);
        var closing = sync.CloseAsync();
        Assert.AreEqual("textDocument/didClose", (await fake.ReceiveAsync()).Method);
        Assert.IsTrue((await closing).IsSuccess);
        Assert.IsTrue((await filler).IsSuccess);
        Assert.AreEqual(document.Current.Snapshot.GetText(), serverText);
    }

    [TestMethod]
    public async Task OnChanged_EditOnly_ServerSeesDidChangeAndOnlyTheNewVersionsDiagnosticsAreKept()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root, "{\"openClose\":true,\"change\":2}");
        var document = NewDocument("a");
        var path = AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt"));
        var sync = new LspDocumentSync(lsp, document, path);
        Assert.IsTrue((await sync.OpenAsync("plaintext")).IsSuccess);
        _ = await fake.ReceiveAsync();

        // Edit only: nothing calls the sync or a request; the change must still reach the server.
        Assert.IsTrue(document.ApplyEdits(document.Current.Version, [TextEdit.Insert(1, "bc")]).IsSuccess);
        var change = await fake.ReceiveAsync();
        Assert.AreEqual("textDocument/didChange", change.Method);
        var newVersion = document.Current.Version.Value;
        Assert.AreEqual(newVersion, change.Params.GetProperty("textDocument").GetProperty("version").GetInt64());

        // The server answers the change with diagnostics; the store keeps the new version and refuses the old one.
        var uri = LspFileUri.ToUri(path).AbsoluteUri;
        var documentUri = new LspDocumentUri(LspFileUri.ToUri(path), path);
        var store = new LspDiagnosticsStore();
        var stale = DiagnosticResults.Normalize(Publication(uri, newVersion - 1, "stale")).Value!;
        var fresh = DiagnosticResults.Normalize(Publication(uri, newVersion, "fresh")).Value!;

        Assert.IsFalse(store.Publish(stale, sync.SeenVersion?.Value));
        Assert.AreEqual(0, store.For(documentUri).Count);
        Assert.IsTrue(store.Publish(fresh, sync.SeenVersion?.Value));
        Assert.AreEqual("fresh", store.For(documentUri).Single().Message);
        Assert.IsTrue((await sync.CloseAsync()).IsSuccess);
    }

    private static JsonElement Publication(string uri, long version, string message)
    {
        using var document = JsonDocument.Parse($$$"""{"uri":"{{{uri}}}","version":{{{version}}},"diagnostics":[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}},"message":"{{{message}}}"}]}""");
        return document.RootElement.Clone();
    }

    private static JsonElement FillerParameters()
    {
        // Larger than the pipe's 64 KiB writer threshold, so a write blocks until the server reads.
        using var document = JsonDocument.Parse($"{{\"data\":\"{new string('x', 1 << 18)}\"}}");
        return document.RootElement.Clone();
    }

    private static IReadOnlyList<TextEdit> RandomEdits(Random random, string text)
    {
        var boundaries = Enumerable.Range(0, text.Length + 1).Where(offset => IsBoundary(text, offset)).ToArray();
        var first = boundaries[random.Next(boundaries.Length)];
        var second = boundaries[random.Next(boundaries.Length)];
        var inserted = Inserts[random.Next(Inserts.Length)];
        if (first == second)
        {
            return [TextEdit.Insert(first, inserted)];
        }

        var (start, end) = first < second ? (first, second) : (second, first);
        var choice = random.Next(3);
        if (choice == 0)
        {
            return [TextEdit.Delete(start, end - start)];
        }

        if (choice == 1)
        {
            return [TextEdit.Insert(start, inserted), TextEdit.Insert(end, Inserts[random.Next(Inserts.Length)])];
        }

        return [TextEdit.Insert(start, inserted)];
    }

    private static readonly string[] Inserts = ["a", "é", "😀", "\r\n", "\n", "xyz"];

    /// <summary>True when <paramref name="offset"/> is not inside a surrogate pair or a CRLF, the two splits Gerris does not describe as LSP positions.</summary>
    private static bool IsBoundary(string text, int offset) =>
        !(offset > 0 && offset < text.Length
          && ((char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1]))
              || (text[offset - 1] == '\r' && text[offset] == '\n')));

    /// <summary>
    /// Reference applier for LSP content changes, independent of <see cref="TextCoordinates"/>: it maps each position
    /// by walking code points of its line and counting UTF-8 bytes or UTF-16 units, and fails the test on a position
    /// that does not land on a character boundary.
    /// </summary>
    private static string ApplyReference(string text, JsonElement contentChanges, bool utf8)
    {
        foreach (var change in contentChanges.EnumerateArray())
        {
            var inserted = change.GetProperty("text").GetString()!;
            if (!change.TryGetProperty("range", out var range))
            {
                text = inserted;
                continue;
            }

            var start = ReferenceOffset(text, range.GetProperty("start"), utf8);
            var end = ReferenceOffset(text, range.GetProperty("end"), utf8);
            text = text[..start] + inserted + text[end..];
        }

        return text;
    }

    private static int ReferenceOffset(string text, JsonElement position, bool utf8)
    {
        var line = position.GetProperty("line").GetInt32();
        var character = position.GetProperty("character").GetInt32();
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                lineStarts.Add(i + 1);
            }
            else if (text[i] == '\n')
            {
                lineStarts.Add(i + 1);
            }
        }

        Assert.IsTrue(line < lineStarts.Count, "line is past the end of the document");
        var offset = lineStarts[line];
        var units = 0;
        while (units < character)
        {
            Assert.IsTrue(offset < text.Length && text[offset] is not ('\r' or '\n'), "character is past the end of the line");
            var width = char.IsHighSurrogate(text[offset]) && offset + 1 < text.Length && char.IsLowSurrogate(text[offset + 1]) ? 2 : 1;
            units += utf8 ? Encoding.UTF8.GetByteCount(text.AsSpan(offset, width)) : width;
            offset += width;
        }

        Assert.AreEqual(character, units, "position splits a character");
        return offset;
    }

    private static LspDocumentSync NewSync(LspClient client, TempWorkspace workspace, Document document) =>
        new(client, document, AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt")));

    private static Document NewDocument(string text) =>
        new(TextBuffer.FromText(text), DocumentFormat.Default);

    private static LspDocumentSync NewSync(LspClient client, TempWorkspace workspace) =>
        new(client, NewDocument("a"), AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt")));

    /// <summary>Runs the initialize handshake, answering with <paramref name="textDocumentSyncJson"/> as the server's sync provider.</summary>
    private static async Task InitializeAsync(LspClient client, FakeLanguageServer server, WorkspaceRoot root, string textDocumentSyncJson, string positionEncoding = "utf-16")
    {
        var init = client.InitializeAsync(root);
        await server.RespondAsync(await server.ReceiveAsync(), $"{{\"capabilities\":{{\"positionEncoding\":\"{positionEncoding}\",\"textDocumentSync\":{textDocumentSyncJson}}}}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
        _ = await server.ReceiveAsync();
    }
}
