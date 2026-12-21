using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;
using Gerris.TestKit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Languages.Tests.Lsp;

[TestClass]
public sealed class LanguageServerSessionTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;

    [TestMethod]
    public async Task ReadyAsync_RealFakeProcessServer_InitializesThroughPublicConstructor()
    {
        using var workspace = TempWorkspace.Create();
        var root = new ProviderWorkspace(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: true);
        await using var host = new LanguageServerHost();
        var adapter = new LanguageServerAdapter(new ProviderCommand(FakeProcess.ExecutablePath, ["lsp:marker"]), DefinitionOrigin.User);
        await using var session = new LanguageServerSession(host, "fake", adapter, root);

        var ready = await session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None).WaitAsync(Patience);

        Assert.IsTrue(ready.IsSuccess, ready.ToString());
        Assert.IsTrue(session.IsRunning);
        Assert.IsNull(session.Failure);
    }

    [TestMethod]
    public async Task ReadyAsync_FirstUse_StartsInitializesAndOpensDocument()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        await using var session = harness.Session(root);
        var fake = harness.Servers[0];

        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        await Handshake(fake, opened: true);

        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);
        Assert.IsTrue(session.IsRunning);
        Assert.IsNull(session.Failure);
    }

    [TestMethod]
    public async Task ReadyAsync_SameDocumentTwice_OpensOnce()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        await using var session = harness.Session(root);
        var fake = harness.Servers[0];
        var document = NewDocument("a");
        var ready = session.ReadyAsync(document, PathOf(workspace), CancellationToken.None);
        await Handshake(fake, opened: true);
        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);

        var again = await session.ReadyAsync(document, PathOf(workspace), CancellationToken.None);

        Assert.IsTrue(again.IsSuccess);
        // The next message must be the close: a second didOpen would have arrived first.
        Assert.IsTrue((await session.CloseDocumentAsync(PathOf(workspace))).IsSuccess);
        Assert.AreEqual("textDocument/didClose", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task CloseDocumentAsync_DocumentNotOpen_ReturnsInvalidState()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        await using var session = harness.Session(root);

        var result = await session.CloseDocumentAsync(PathOf(workspace));

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.IsNull(session.Failure);
    }

    [TestMethod]
    public async Task ReadyAsync_StartRefused_ReturnsRefusalAndRecordsFailure()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = new LanguageServerSession(
            root,
            "plaintext",
            default,
            _ => Task.FromResult(OperationResult<LanguageServerSession.ServerConnection>.Failure(ErrorCodes.ProviderUnavailable, "The server is not installed.")));

        var result = await session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, session.Failure!.Code);
        Assert.IsFalse(session.IsRunning);
    }

    [TestMethod]
    public async Task ReadyAsync_ServerExitsThenUsedAgain_RestartsAndReopensDocument()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(2);
        await using var session = harness.Session(root);
        var document = NewDocument("a");
        var path = PathOf(workspace);
        var ready = session.ReadyAsync(document, path, CancellationToken.None);
        await Handshake(harness.Servers[0], opened: true);
        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);

        harness.Servers[0].Disconnect();
        await harness.Released[0].Task.WaitAsync(Patience);

        Assert.IsFalse(session.IsRunning);
        Assert.IsNotNull(session.Failure);
        var restarted = session.ReadyAsync(document, path, CancellationToken.None);
        // The restart reopens the tracked document before the caller's document is ready.
        await Handshake(harness.Servers[1], opened: true);
        Assert.IsTrue((await restarted.WaitAsync(Patience)).IsSuccess);
        Assert.IsTrue(session.IsRunning);
        Assert.IsNull(session.Failure);
    }

    [TestMethod]
    public async Task ReadyAsync_InitializationOptionsGiven_SentInInitialize()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        await using var session = harness.Session(root, "{\"checkOnSave\":false}");

        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        var init = await Handshake(harness.Servers[0], opened: true);
        await ready.WaitAsync(Patience);

        Assert.IsFalse(init.Params.GetProperty("initializationOptions").GetProperty("checkOnSave").GetBoolean());
    }

    [TestMethod]
    public async Task ReadyAsync_NoInitializationOptions_OmitsThemFromInitialize()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        await using var session = harness.Session(root);

        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        var init = await Handshake(harness.Servers[0], opened: true);
        await ready.WaitAsync(Patience);

        Assert.IsFalse(init.Params.TryGetProperty("initializationOptions", out _));
    }

    [TestMethod]
    public async Task DisposeAsync_RunningServer_ShutsDownAndReleasesIt()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        var session = harness.Session(root);
        var fake = harness.Servers[0];
        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        await Handshake(fake, opened: true);
        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);

        var disposing = session.DisposeAsync().AsTask();
        var shutdown = await fake.ReceiveAsync();
        Assert.AreEqual("shutdown", shutdown.Method);
        await fake.RespondAsync(shutdown, "null");
        await disposing.WaitAsync(Patience);

        await harness.Released[0].Task.WaitAsync(Patience);
        Assert.IsFalse(session.IsRunning);
    }

    [TestMethod]
    public async Task ReadyAsync_ServerExitsRightAfterInitialize_NextReadyRestarts()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(2);
        await using var session = harness.Session(root);
        var path = PathOf(workspace);
        var ready = session.ReadyAsync(NewDocument("a"), path, CancellationToken.None);
        var init = await harness.Servers[0].ReceiveAsync();
        await harness.Servers[0].RespondAsync(init, "{\"capabilities\":{\"textDocumentSync\":{\"openClose\":true,\"change\":2}}}");
        harness.Servers[0].Disconnect();
        await harness.Released[0].Task.WaitAsync(Patience);

        // The first attempt may fail on the dead connection or finish before the exit is seen; either way it is not running.
        _ = await ready.WaitAsync(Patience);
        Assert.IsFalse(session.IsRunning);
        var restarted = session.ReadyAsync(NewDocument("a"), path, CancellationToken.None);
        await Handshake(harness.Servers[1], opened: true);

        Assert.IsTrue((await restarted.WaitAsync(Patience)).IsSuccess);
        Assert.IsTrue(session.IsRunning);
    }

    [TestMethod]
    public async Task TryIdleShutdownAsync_IdleServer_ShutsDownAndNextUseRestarts()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(2);
        await using var session = harness.Session(root);
        var path = PathOf(workspace);
        var ready = session.ReadyAsync(NewDocument("a"), path, CancellationToken.None);
        await Handshake(harness.Servers[0], opened: true);
        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);

        var idle = session.TryIdleShutdownAsync(TimeSpan.Zero);
        var shutdown = await harness.Servers[0].ReceiveAsync();
        Assert.AreEqual("shutdown", shutdown.Method);
        await harness.Servers[0].RespondAsync(shutdown, "null");

        Assert.IsTrue(await idle.WaitAsync(Patience));
        await harness.Released[0].Task.WaitAsync(Patience);
        Assert.IsFalse(session.IsRunning);
        Assert.IsNull(session.Failure);

        var restarted = session.ReadyAsync(NewDocument("a"), path, CancellationToken.None);
        await Handshake(harness.Servers[1], opened: true);
        Assert.IsTrue((await restarted.WaitAsync(Patience)).IsSuccess);
        Assert.IsTrue(session.IsRunning);
    }

    [TestMethod]
    public async Task TryIdleShutdownAsync_RecentActivity_ReturnsFalseAndKeepsServer()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        await using var session = harness.Session(root);
        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        await Handshake(harness.Servers[0], opened: true);
        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);

        var idle = await session.TryIdleShutdownAsync(TimeSpan.MaxValue);

        Assert.IsFalse(idle);
        Assert.IsTrue(session.IsRunning);
    }

    [TestMethod]
    public async Task RestartAsync_RunningServer_StopsOldProcessAndReopensDocumentOnNewOne()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(2);
        await using var session = harness.Session(root);
        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        await Handshake(harness.Servers[0], opened: true);
        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);

        var restarted = session.RestartAsync();
        await harness.Released[0].Task.WaitAsync(Patience);
        await Handshake(harness.Servers[1], opened: true);

        Assert.IsTrue((await restarted.WaitAsync(Patience)).IsSuccess);
        Assert.IsTrue(session.IsRunning);
        Assert.IsNull(session.Failure);
    }

    [TestMethod]
    public async Task RestartAsync_RequestInFlight_FailsCancelledWithCauseRestarted()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(2);
        await using var session = harness.Session(root);
        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        await Handshake(harness.Servers[0], opened: true);
        var client = (await ready.WaitAsync(Patience)).Value!;

        var pending = client.RequestAsync("textDocument/hover");
        Assert.AreEqual("textDocument/hover", (await harness.Servers[0].ReceiveAsync()).Method);
        var restarted = session.RestartAsync();

        var failed = (await pending.WaitAsync(Patience)).Error!;
        Assert.AreEqual(ErrorCodes.Cancelled, failed.Code);
        Assert.AreEqual("restarted", failed.Details!["cause"]);
        await harness.Released[0].Task.WaitAsync(Patience);
        await Handshake(harness.Servers[1], opened: true);
        Assert.IsTrue((await restarted.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task RestartAsync_NewServerCannotStart_ReturnsStartErrorAndRecordsIt()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var harness = new Harness(1);
        await using var session = harness.Session(root);
        var ready = session.ReadyAsync(NewDocument("a"), PathOf(workspace), CancellationToken.None);
        await Handshake(harness.Servers[0], opened: true);
        Assert.IsTrue((await ready.WaitAsync(Patience)).IsSuccess);

        var restarted = session.RestartAsync();
        await harness.Released[0].Task.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, (await restarted.WaitAsync(Patience)).Error!.Code);
        Assert.IsFalse(session.IsRunning);
        Assert.IsNotNull(session.Failure);
    }

    private static async Task<ReceivedMessage> Handshake(FakeLanguageServer fake, bool opened)
    {
        var init = await fake.ReceiveAsync();
        Assert.AreEqual("initialize", init.Method);
        await fake.RespondAsync(init, "{\"capabilities\":{\"textDocumentSync\":{\"openClose\":true,\"change\":2}}}");
        Assert.AreEqual("initialized", (await fake.ReceiveAsync()).Method);
        if (opened)
        {
            Assert.AreEqual("textDocument/didOpen", (await fake.ReceiveAsync()).Method);
        }

        return init;
    }

    private static Document NewDocument(string text) => new(TextBuffer.FromText(text), DocumentFormat.Default);

    private static AbsolutePath PathOf(TempWorkspace workspace) => AbsolutePath.FromOs(Path.Combine(workspace.Root, "doc.txt"));

    /// <summary>Hands out one pre-made in-memory server per start, and signals each connection's release.</summary>
    private sealed class Harness
    {
        private readonly LanguageServerSession.ServerConnection[] _connections;
        private int _starts;

        public Harness(int connections)
        {
            _connections = new LanguageServerSession.ServerConnection[connections];
            Servers = new FakeLanguageServer[connections];
            Released = new TaskCompletionSource[connections];
            for (var i = 0; i < connections; i++)
            {
                var (client, server) = InMemoryTransport.CreatePair();
                Servers[i] = new FakeLanguageServer(server);
                var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Released[i] = released;
                _connections[i] = new LanguageServerSession.ServerConnection(client.Input, client.Output, () => released.TrySetResult(), () => released.TrySetResult());
            }
        }

        public FakeLanguageServer[] Servers { get; }

        public TaskCompletionSource[] Released { get; }

        public LanguageServerSession Session(WorkspaceRoot root, string? initializationOptions = null) =>
            new(root, "plaintext", initializationOptions is null ? default : Options(initializationOptions), Start);

        private Task<OperationResult<LanguageServerSession.ServerConnection>> Start(CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _starts) - 1;
            return Task.FromResult(index < _connections.Length
                ? OperationResult.Success(_connections[index])
                : OperationResult<LanguageServerSession.ServerConnection>.Failure(ErrorCodes.ProviderUnavailable, "No more servers are configured for this test."));
        }

        private static JsonElement Options(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
    }
}
