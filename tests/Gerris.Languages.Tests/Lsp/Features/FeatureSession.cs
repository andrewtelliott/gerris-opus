using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp;
using Gerris.Languages.Lsp.Results;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp.Features;

/// <summary>
/// A client connected to a fake server that has completed initialize with the given capabilities, with a temp
/// workspace root. Feature tests use it to read the request the client sent and to answer it.
/// </summary>
internal sealed class FeatureSession : IAsyncDisposable
{
    private readonly TempWorkspace _workspace;

    private FeatureSession(TempWorkspace workspace, FakeLanguageServer server, LspClient client, WorkspaceRoot root)
    {
        _workspace = workspace;
        Server = server;
        Client = client;
        Root = root;
    }

    public FakeLanguageServer Server { get; }

    public LspClient Client { get; }

    public WorkspaceRoot Root { get; }

    /// <summary>A file path inside <see cref="Root"/>, built from its canonical path so the containment check sees the same form.</summary>
    public AbsolutePath FilePath => AbsolutePath.FromOs(Path.Combine(Root.Path.Value, "file.cs"));

    /// <summary>Starts a session whose initialize response carries <paramref name="capabilitiesJson"/> as its <c>capabilities</c> object.</summary>
    public static async Task<FeatureSession> StartAsync(string capabilitiesJson)
    {
        var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (endpoint, server) = InMemoryTransport.CreatePair();
        var connection = new JsonRpcConnection(
            endpoint.Input,
            endpoint.Output,
            _ => { },
            new Dictionary<string, Func<JsonElement, OperationResult<JsonElement>>>(),
            _ => { });
        connection.Start();
        var session = new FeatureSession(workspace, new FakeLanguageServer(server), new LspClient(connection), root);

        var init = session.Client.InitializeAsync(root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), $"{{\"capabilities\":{capabilitiesJson}}}");
        Assert.IsTrue((await init.WaitAsync(FakeLanguageServer.Patience)).IsSuccess);
        Assert.AreEqual("initialized", (await session.Server.ReceiveAsync()).Method);
        return session;
    }

    /// <summary>A document holding <paramref name="text"/>.</summary>
    public static Document OpenDocument(string text) => new(TextBuffer.FromText(text), DocumentFormat.Default);

    /// <summary>Normalizes a completion item from its JSON form.</summary>
    public static CompletionItemResult Item(string json) =>
        CompletionResults.NormalizeItem(JsonDocument.Parse(json).RootElement).Value;

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        _workspace.Dispose();
    }
}
