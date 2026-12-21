using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Languages.Lsp;
using Gerris.TestKit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Languages.Tests.Lsp;

[TestClass]
public sealed class LspWatchedFilesTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;
    private const string WatchedFilesMethod = "workspace/didChangeWatchedFiles";

    [TestMethod]
    public async Task Initialize_AdvertisesDynamicWatchedFilesRegistration()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);

        var init = lsp.InitializeAsync(root);
        var request = await fake.ReceiveAsync();
        await fake.RespondAsync(request, "{\"capabilities\":{}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);

        var advertised = request.Params.GetProperty("capabilities").GetProperty("workspace").GetProperty("didChangeWatchedFiles");
        Assert.IsTrue(advertised.GetProperty("dynamicRegistration").GetBoolean());
    }

    [TestMethod]
    public async Task NotifyWatchedFilesAsync_RegisteredGlob_SendsOnlyAcceptedChanges()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root);
        var csharp = AbsolutePath.FromOs(Path.Combine(workspace.Root, "src", "a.cs"));

        var id = await fake.RequestAsync("client/registerCapability", Registration("w1", "[{\"globPattern\":\"**/*.cs\"}]"));
        var response = await fake.ReceiveAsync();
        Assert.AreEqual(id, response.Id.GetInt64());
        Assert.AreEqual(JsonValueKind.Undefined, response.Error.ValueKind);

        var notified = await lsp.NotifyWatchedFilesAsync([
            new WatchedFileChange(csharp, LspFileChangeType.Created),
            new WatchedFileChange(AbsolutePath.FromOs(Path.Combine(workspace.Root, "src", "a.txt")), LspFileChangeType.Created),
        ]);

        Assert.IsTrue(notified.IsSuccess);
        var message = await fake.ReceiveAsync();
        Assert.AreEqual(WatchedFilesMethod, message.Method);
        var changes = message.Params.GetProperty("changes");
        Assert.AreEqual(1, changes.GetArrayLength());
        Assert.AreEqual(LspFileUri.ToUri(csharp).AbsoluteUri, changes[0].GetProperty("uri").GetString());
        Assert.AreEqual(1, changes[0].GetProperty("type").GetInt32());
    }

    [TestMethod]
    public async Task NotifyWatchedFilesAsync_RelativePatternKindMask_SendsOnlyBaseMatchesOfKind()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root);
        var baseUri = JsonSerializer.Serialize(LspFileUri.ToUri(AbsolutePath.FromOs(Path.Combine(workspace.Root, "src"))).AbsoluteUri);
        var watchers = $"[{{\"globPattern\":{{\"baseUri\":{baseUri},\"pattern\":\"*.cs\"}},\"kind\":4}}]";
        await fake.RequestAsync("client/registerCapability", Registration("w1", watchers));
        Assert.AreEqual(JsonValueKind.Undefined, (await fake.ReceiveAsync()).Error.ValueKind);
        var deletedAccepted = AbsolutePath.FromOs(Path.Combine(workspace.Root, "src", "a.cs"));

        var notified = await lsp.NotifyWatchedFilesAsync([
            new WatchedFileChange(deletedAccepted, LspFileChangeType.Deleted),
            new WatchedFileChange(AbsolutePath.FromOs(Path.Combine(workspace.Root, "src", "b.cs")), LspFileChangeType.Created),
            new WatchedFileChange(AbsolutePath.FromOs(Path.Combine(workspace.Root, "lib", "c.cs")), LspFileChangeType.Deleted),
            new WatchedFileChange(AbsolutePath.FromOs(Path.Combine(workspace.Root, "src", "sub", "d.cs")), LspFileChangeType.Deleted),
        ]);

        Assert.IsTrue(notified.IsSuccess);
        var changes = (await fake.ReceiveAsync()).Params.GetProperty("changes");
        Assert.AreEqual(1, changes.GetArrayLength());
        Assert.AreEqual(LspFileUri.ToUri(deletedAccepted).AbsoluteUri, changes[0].GetProperty("uri").GetString());
        Assert.AreEqual(3, changes[0].GetProperty("type").GetInt32());
    }

    [TestMethod]
    public async Task NotifyWatchedFilesAsync_NoRegistration_SendsNothing()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root);

        var notified = await lsp.NotifyWatchedFilesAsync([new WatchedFileChange(AbsolutePath.FromOs(Path.Combine(workspace.Root, "a.cs")), LspFileChangeType.Created)]);
        await lsp.NotifyAsync("sentinel");

        Assert.IsTrue(notified.IsSuccess);
        Assert.AreEqual("sentinel", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task NotifyWatchedFilesAsync_AfterUnregister_SendsNothing()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root);
        await fake.RequestAsync("client/registerCapability", Registration("w1", "[{\"globPattern\":\"**/*.cs\"}]"));
        Assert.AreEqual(JsonValueKind.Undefined, (await fake.ReceiveAsync()).Error.ValueKind);
        await fake.RequestAsync("client/unregisterCapability", "{\"unregisterations\":[{\"id\":\"w1\",\"method\":\"workspace/didChangeWatchedFiles\"}]}");
        Assert.AreEqual(JsonValueKind.Undefined, (await fake.ReceiveAsync()).Error.ValueKind);

        var notified = await lsp.NotifyWatchedFilesAsync([new WatchedFileChange(AbsolutePath.FromOs(Path.Combine(workspace.Root, "a.cs")), LspFileChangeType.Changed)]);
        await lsp.NotifyAsync("sentinel");

        Assert.IsTrue(notified.IsSuccess);
        Assert.AreEqual("sentinel", (await fake.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task RegisterCapability_OneInvalidEntry_RejectsWholeBatch()
    {
        using var workspace = TempWorkspace.Create();
        var root = WorkspaceRoot.Open(workspace.Root).Value;
        var (client, server) = InMemoryTransport.CreatePair();
        await using var lsp = new LspClient(client.Input, client.Output, _ => { }, _ => { });
        var fake = new FakeLanguageServer(server);
        await InitializeAsync(lsp, fake, root);
        var batch = "{\"registrations\":["
            + "{\"id\":\"ok\",\"method\":\"workspace/didChangeWatchedFiles\",\"registerOptions\":{\"watchers\":[{\"globPattern\":\"**/*.cs\"}]}},"
            + "{\"id\":\"bad\",\"method\":\"textDocument/didOpen\",\"registerOptions\":{}}]}";

        await fake.RequestAsync("client/registerCapability", batch);

        Assert.AreEqual(JsonValueKind.Object, (await fake.ReceiveAsync()).Error.ValueKind);
        await lsp.NotifyWatchedFilesAsync([new WatchedFileChange(AbsolutePath.FromOs(Path.Combine(workspace.Root, "a.cs")), LspFileChangeType.Created)]);
        await lsp.NotifyAsync("sentinel");
        Assert.AreEqual("sentinel", (await fake.ReceiveAsync()).Method);
    }

    private static string Registration(string id, string watchersJson) =>
        $"{{\"registrations\":[{{\"id\":\"{id}\",\"method\":\"workspace/didChangeWatchedFiles\",\"registerOptions\":{{\"watchers\":{watchersJson}}}}}]}}";

    private static async Task InitializeAsync(LspClient client, FakeLanguageServer server, WorkspaceRoot root)
    {
        var init = client.InitializeAsync(root);
        await server.RespondAsync(await server.ReceiveAsync(), "{\"capabilities\":{}}");
        Assert.IsTrue((await init.WaitAsync(Patience)).IsSuccess);
        _ = await server.ReceiveAsync();
    }
}
