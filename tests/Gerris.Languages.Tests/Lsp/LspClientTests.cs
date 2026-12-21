using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp;

/// <summary>
/// G-114: initialize and initialized are sent in order; nothing else is sent before initialization completes;
/// the position encoding is negotiated; provider capabilities are read; shutdown is followed by exit.
/// </summary>
[TestClass]
public sealed class LspClientTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;

    [TestMethod]
    public async Task InitializeAsync_SendsInitializeWithRootFoldersAndEncodings()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        var request = await session.Server.ReceiveAsync();

        Assert.AreEqual("initialize", request.Method);
        var parameters = request.Params;
        Assert.AreEqual(Environment.ProcessId, parameters.GetProperty("processId").GetInt32());
        var rootUri = LspFileUri.ToUri(root.Path).AbsoluteUri;
        Assert.AreEqual(rootUri, parameters.GetProperty("rootUri").GetString());
        var folder = parameters.GetProperty("workspaceFolders")[0];
        Assert.AreEqual(rootUri, folder.GetProperty("uri").GetString());
        Assert.AreEqual(root.Path.Segments[^1], folder.GetProperty("name").GetString());
        var encodings = parameters.GetProperty("capabilities").GetProperty("general").GetProperty("positionEncodings");
        Assert.AreEqual("utf-8", encodings[0].GetString());
        Assert.AreEqual("utf-16", encodings[1].GetString());
        Assert.IsTrue(parameters.GetProperty("capabilities").GetProperty("workspace").GetProperty("workspaceFolders").GetBoolean());

        await session.Server.RespondAsync(request, "{\"capabilities\":{}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task InitializeAsync_Succeeds_SendsInitializedWithEmptyParamsAfterResponse()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        var request = await session.Server.ReceiveAsync();
        await session.Server.RespondAsync(request, "{\"capabilities\":{}}");

        var initialized = await session.Server.ReceiveAsync();
        Assert.AreEqual("initialized", initialized.Method);
        Assert.AreEqual(JsonValueKind.Object, initialized.Params.ValueKind);
        Assert.AreEqual(0, initialized.Params.EnumerateObject().Count());
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task RequestAsync_BeforeInitializeResponse_FailsWithoutWriting()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        var init = session.Client.InitializeAsync(root);
        var request = await session.Server.ReceiveAsync();

        var early = await session.Client.RequestAsync("textDocument/hover");

        Assert.AreEqual(ErrorCodes.InvalidState, early.Error!.Code);
        Assert.AreEqual("not_initialized", early.Error.Details!["reason"]);
        await session.Server.RespondAsync(request, "{\"capabilities\":{}}");
        Assert.AreEqual("initialized", (await session.Server.ReceiveAsync()).Method);
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task InitializeAsync_NoPositionEncodingNamed_NegotiatesUtf16()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), "{\"capabilities\":{}}");

        Assert.AreEqual(PositionEncoding.Utf16, (await init.WaitAsync(Patience)).Value.PositionEncoding);
    }

    [TestMethod]
    public async Task InitializeAsync_ServerChoosesUtf8_NegotiatesUtf8()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), "{\"capabilities\":{\"positionEncoding\":\"utf-8\"}}");

        Assert.AreEqual(PositionEncoding.Utf8, (await init.WaitAsync(Patience)).Value.PositionEncoding);
    }

    [TestMethod]
    public async Task InitializeAsync_ServerChoosesUnofferedEncoding_FailsAndStopsSession()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), "{\"capabilities\":{\"positionEncoding\":\"utf-32\"}}");

        var error = (await init.WaitAsync(Patience)).Error!;
        Assert.AreEqual(ErrorCodes.ProviderFailure, error.Code);
        Assert.AreEqual("unsupported_position_encoding", error.Details!["reason"]);
        Assert.IsNull(session.Client.Capabilities);
        var after = await session.Client.RequestAsync("textDocument/hover");
        Assert.AreEqual("stopped", after.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task InitializeAsync_ResultHasNoCapabilities_FailsAsInvalidResponse()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), "{}");

        Assert.AreEqual("invalid_response", (await init.WaitAsync(Patience)).Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task InitializeAsync_ServerReturnsError_FailsAndStopsSession()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondErrorAsync(await session.Server.ReceiveAsync(), -32603, "no");

        Assert.AreEqual(ErrorCodes.ProviderFailure, (await init.WaitAsync(Patience)).Error!.Code);
        Assert.AreEqual("stopped", (await session.Client.RequestAsync("textDocument/hover")).Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task InitializeAsync_CalledTwice_SecondFailsWithoutWriting()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), "{\"capabilities\":{}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
        Assert.AreEqual("initialized", (await session.Server.ReceiveAsync()).Method);

        var again = await session.Client.InitializeAsync(root);

        Assert.AreEqual("already_initialized", again.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task Capabilities_ProviderValues_SupportsBooleanAndObjectOnly()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), """
            {"capabilities":{"hoverProvider":true,"definitionProvider":{"workDoneProgress":true},"renameProvider":false,"textDocumentSync":2}}
            """);
        var capabilities = (await init.WaitAsync(Patience)).Value;

        Assert.IsTrue(capabilities.Supports("hoverProvider"));
        Assert.IsTrue(capabilities.Supports("definitionProvider"));
        Assert.IsFalse(capabilities.Supports("renameProvider"));
        Assert.IsFalse(capabilities.Supports("completionProvider"));
        Assert.IsFalse(capabilities.Supports("textDocumentSync"));
        Assert.AreEqual(2, capabilities.Provider("textDocumentSync").GetInt32());
    }

    [TestMethod]
    public async Task ShutdownAsync_SendsShutdownThenExit_AndStopsSession()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        await InitializeAsync(session, root);

        var shutdown = session.Client.ShutdownAsync();
        var shutdownFrame = await session.Server.ReceiveAsync();
        Assert.AreEqual("shutdown", shutdownFrame.Method);
        await session.Server.RespondAsync(shutdownFrame, "null");

        Assert.AreEqual("exit", (await session.Server.ReceiveAsync()).Method);
        Assert.IsTrue((await shutdown.WaitAsync(Patience)).IsSuccess);
        Assert.AreEqual("stopped", (await session.Client.RequestAsync("textDocument/hover")).Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task ShutdownAsync_ShutdownFails_StillSendsExit()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        await InitializeAsync(session, root);

        var shutdown = session.Client.ShutdownAsync();
        await session.Server.RespondErrorAsync(await session.Server.ReceiveAsync(), -32603, "busy");

        Assert.AreEqual("exit", (await session.Server.ReceiveAsync()).Method);
        Assert.AreEqual(ErrorCodes.ProviderFailure, (await shutdown.WaitAsync(Patience)).Error!.Code);
    }

    [TestMethod]
    public async Task InitializeAsync_RootWithReservedCharacters_SendsFileUriThatMapsBack()
    {
        using var workspace = TempWorkspace.Create();
        var rootDirectory = System.IO.Path.Combine(workspace.Root, "space dir", "a b#%?é");
        Directory.CreateDirectory(rootDirectory);
        var root = WorkspaceRoot.Open(rootDirectory).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        var request = await session.Server.ReceiveAsync();

        var rootUri = request.Params.GetProperty("rootUri").GetString()!;
        Assert.IsTrue(rootUri.EndsWith("/space%20dir/a%20b%23%25%3F%C3%A9", StringComparison.Ordinal));
        Assert.IsTrue(LspFileUri.TryToPath(new Uri(rootUri), out var mapped));
        Assert.AreEqual(root.Path.Value, mapped.Value);
        await session.Server.RespondAsync(request, "{\"capabilities\":{}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task ShutdownAsync_CancelledToken_NeverSendsShutdownButStillSendsExit()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        await InitializeAsync(session, root);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var shutdown = await session.Client.ShutdownAsync(cancellationToken: cancellation.Token);

        Assert.AreEqual(ErrorCodes.Cancelled, shutdown.Error!.Code);
        Assert.AreEqual("exit", (await session.Server.ReceiveAsync()).Method);
        Assert.AreEqual("stopped", (await session.Client.RequestAsync("textDocument/hover")).Error!.Details!["reason"]);
    }

    private static async Task InitializeAsync(Session session, WorkspaceRoot root)
    {
        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), "{\"capabilities\":{}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
        Assert.AreEqual("initialized", (await session.Server.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task InitializeAsync_AdvertisesOnlyImplementedWorkspaceCapabilities()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var init = session.Client.InitializeAsync(root);
        var request = await session.Server.ReceiveAsync();
        var workspaceCapabilities = request.Params.GetProperty("capabilities").GetProperty("workspace");

        Assert.IsTrue(workspaceCapabilities.GetProperty("configuration").GetBoolean());
        Assert.IsFalse(workspaceCapabilities.GetProperty("didChangeConfiguration").GetProperty("dynamicRegistration").GetBoolean());
        await session.Server.RespondAsync(request, "{\"capabilities\":{}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task ConfigurationRequest_AnswersEachSectionFromSettings_NullWhenAbsentAndWholeWhenNoSection()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        await InitializeAsync(session, root);
        Assert.IsTrue((await session.Client.NotifyConfigurationAsync(Json("{\"gerris\":{\"lsp\":{\"trace\":true}}}"))).IsSuccess);
        var notification = await session.Server.ReceiveAsync();
        Assert.AreEqual("workspace/didChangeConfiguration", notification.Method);
        Assert.IsTrue(notification.Params.GetProperty("settings").GetProperty("gerris").GetProperty("lsp").GetProperty("trace").GetBoolean());

        var id = await session.Server.RequestAsync("workspace/configuration", "{\"items\":[{\"section\":\"gerris.lsp\"},{\"section\":\"gerris.missing\"},{}]}");
        var items = (await ResponseTo(session.Server, id)).Result;

        Assert.AreEqual(3, items.GetArrayLength());
        Assert.IsTrue(items[0].GetProperty("trace").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, items[1].ValueKind);
        Assert.IsTrue(items[2].GetProperty("gerris").GetProperty("lsp").GetProperty("trace").GetBoolean());
    }

    [TestMethod]
    public async Task NotifyConfigurationAsync_BeforeInitialize_FailsButKeepsSettingsForLaterRequests()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();

        var early = await session.Client.NotifyConfigurationAsync(Json("{\"gerris\":{\"lsp\":{\"trace\":true}}}"));
        Assert.AreEqual(ErrorCodes.InvalidState, early.Error!.Code);

        await InitializeAsync(session, root);
        var id = await session.Server.RequestAsync("workspace/configuration", "{\"items\":[{\"section\":\"gerris.lsp.trace\"}]}");
        var items = (await ResponseTo(session.Server, id)).Result;
        Assert.IsTrue(items[0].GetBoolean());
    }

    [TestMethod]
    public async Task NotifyConfigurationAsync_NonObjectSettings_FailsWithoutSending()
    {
        await using var session = Session.Start();

        var result = await session.Client.NotifyConfigurationAsync(Json("[1]"));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public async Task WorkspaceFoldersRequest_AnswersTheRootFolder()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        await InitializeAsync(session, root);

        var id = await session.Server.RequestAsync("workspace/workspaceFolders");
        var folders = (await ResponseTo(session.Server, id)).Result;

        Assert.AreEqual(1, folders.GetArrayLength());
        Assert.AreEqual(LspFileUri.ToUri(root.Path).AbsoluteUri, folders[0].GetProperty("uri").GetString());
        Assert.AreEqual(root.Path.Segments[^1], folders[0].GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task WorkspaceFoldersRequest_BeforeInitialize_RespondsWithError()
    {
        await using var session = Session.Start();

        var id = await session.Server.RequestAsync("workspace/workspaceFolders");
        var response = await ResponseTo(session.Server, id);

        Assert.AreEqual(JsonValueKind.Undefined, response.Result.ValueKind);
        Assert.AreEqual(JsonValueKind.Object, response.Error.ValueKind);
    }

    [TestMethod]
    public async Task ConfigurationRequest_MalformedItems_RespondsWithError()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        await using var session = Session.Start();
        await InitializeAsync(session, root);

        var id = await session.Server.RequestAsync("workspace/configuration", "{\"items\":[1]}");
        var response = await ResponseTo(session.Server, id);

        Assert.AreEqual(JsonValueKind.Object, response.Error.ValueKind);
    }

    /// <summary>Reads client frames until the response to server request <paramref name="id"/> arrives.</summary>
    private static async Task<ReceivedMessage> ResponseTo(FakeLanguageServer server, long id)
    {
        while (true)
        {
            var message = await server.ReceiveAsync();
            if (message.Method is null && message.Id.ValueKind == JsonValueKind.Number && message.Id.GetInt64() == id)
            {
                return message;
            }
        }
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>An <see cref="LspClient"/> over an in-memory pair, with the server end scripted by <see cref="FakeLanguageServer"/>.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private Session(FakeLanguageServer server, LspClient client)
        {
            Server = server;
            Client = client;
        }

        public FakeLanguageServer Server { get; }

        public LspClient Client { get; }

        public static Session Start()
        {
            var (client, server) = InMemoryTransport.CreatePair();
            return new Session(new FakeLanguageServer(server), new LspClient(client.Input, client.Output, _ => { }, _ => { }));
        }

        public async ValueTask DisposeAsync() => await Client.DisposeAsync();
    }
}
