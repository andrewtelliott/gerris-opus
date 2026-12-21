using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Desktop.Mcp;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.Mcp;
using Gerris.Mcp.Tests;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Desktop.Tests;

/// <summary>G-285: the desktop MCP endpoint is off by default, and when started it serves the open workspace's buffers.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class McpServerHostTests
{
    [TestMethod]
    public void Profile_Default_IsReadOnly()
    {
        UiSession.Run(() =>
        {
            using var engine = DesktopHost.CreateEngine();
            using var data = TempWorkspace.Create("mcp-data");
            using var host = new McpServerHost(engine, data.PathOf("mcp.token"));

            Assert.AreEqual(McpProfile.ReadOnly, host.Profile);
            Assert.IsFalse(host.IsRunning);
        });
    }

    [TestMethod]
    public void Toggle_NoWorkspaceOpen_FailsAndStaysOff()
    {
        UiSession.RunAsync(async () =>
        {
            using var engine = DesktopHost.CreateEngine();
            using var data = TempWorkspace.Create("mcp-data");
            using var host = new McpServerHost(engine, data.PathOf("mcp.token"));

            var result = await engine.Commands.InvokeAsync(McpServerHost.ToggleCommand, null, CommandContext.Desktop, CancellationToken.None);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
            Assert.IsFalse(host.IsRunning);
            Assert.IsFalse(File.Exists(data.PathOf("mcp.token")));
        });
    }

    [TestMethod]
    public void Toggle_WorkspaceOpen_ExternalClientReadsUnsavedBuffer_ToggleOffReleasesEndpointAndToken()
    {
        UiSession.RunAsync(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var temp = TempWorkspace.Create();
            temp.WriteText("a.txt", "one\ntwo\n");
            using var engine = DesktopHost.CreateEngine();
            using var data = TempWorkspace.Create("mcp-data");
            var workspace = engine.Workspaces.Open(temp.Root).Value;
            var document = workspace.Documents.Open("a.txt").Value.Document;
            document.ApplyEdits(document.Version, [TextEdit.Insert(0, "unsaved ")]);
            var tokenPath = data.PathOf("mcp.token");
            using var host = new McpServerHost(engine, tokenPath);

            var on = await engine.Commands.InvokeAsync(McpServerHost.ToggleCommand, null, CommandContext.Desktop, cts.Token);

            Assert.IsTrue(on.IsSuccess);
            Assert.IsTrue(host.IsRunning);
            var token = File.ReadAllText(tokenPath).Trim();
            var port = new Uri(host.Endpoint!).Port;
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await using (var client = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(host.Endpoint!) }, http), null, null, cts.Token))
            {
                var listed = await client.ListToolsAsync(cancellationToken: cts.Token);
                CollectionAssert.Contains(listed.Select(tool => tool.Name).ToList(), "read_document");

                var info = await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token);
                var workspaceId = Structured(info).GetProperty("workspaceId").GetString()!;
                var page = await client.CallToolAsync(
                    "read_document",
                    new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt" },
                    cancellationToken: cts.Token);
                Assert.AreEqual("unsaved one\ntwo\n", Structured(page).GetProperty("text").GetString());
            }

            var off = await engine.Commands.InvokeAsync(McpServerHost.ToggleCommand, null, CommandContext.Desktop, cts.Token);

            Assert.IsTrue(off.IsSuccess);
            Assert.IsFalse(host.IsRunning);
            Assert.IsNull(host.Endpoint);
            Assert.IsFalse(File.Exists(tokenPath));
            // The port is really released, not just forgotten: a fresh listener can bind it.
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
        });
    }

    [TestMethod]
    public void Toggle_LiveDebugSession_ExternalClientSeesSessionStartedInTheDesktop()
    {
        UiSession.RunAsync(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var temp = TempWorkspace.Create();
            temp.WriteText("proj/.gerris/debug.json", """{"configurations":[{"name":"run","type":"fake","request":"launch"}]}""");
            temp.WriteText("adapter/fake", string.Empty);
            using var data = TempWorkspace.Create("mcp-data");
            var adapter = new FakeDebugAdapter();
            using var engine = GerrisEngine.Create(new EngineOptions(
                EngineHost.Desktop,
                DataDirectory: data.Root,
                DebugAdapters: new Dictionary<string, ProviderCommand> { ["fake"] = new(temp.PathOf("adapter/fake")) })
            {
                AdapterProcessStarter = _ => OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput)),
            });
            engine.Trust!.Grant(engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value.Root);
            var tokenPath = data.PathOf("mcp.token");
            using var host = new McpServerHost(engine, tokenPath) { Profile = McpProfile.Debug };

            var on = await engine.Commands.InvokeAsync(McpServerHost.ToggleCommand, null, CommandContext.Desktop, cts.Token);

            Assert.IsTrue(on.IsSuccess);
            var token = File.ReadAllText(tokenPath).Trim();
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await using (var client = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(host.Endpoint!) }, http), null, null, cts.Token))
            {
                var workspaceId = await LiveDebugFixture.WorkspaceIdAsync(client, cts.Token);
                var starting = client.CallToolAsync(
                    "start_debugging",
                    new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["configurationName"] = "run" },
                    cancellationToken: cts.Token).AsTask();
                await LiveDebugFixture.PlayStartAsync(adapter, LiveDebugFixture.ConfigurationDone);
                var started = await starting;

                Assert.IsFalse(started.IsError ?? false);
                var sessionId = Structured(started).GetProperty("sessions")[0].GetProperty("id").GetString()!;
                var listed = await client.CallToolAsync(
                    "list_debug_sessions",
                    new Dictionary<string, object?> { ["workspaceId"] = workspaceId },
                    cancellationToken: cts.Token);
                var items = Structured(listed).GetProperty("items");
                Assert.AreEqual(1, items.GetArrayLength());
                Assert.AreEqual(sessionId, items[0].GetProperty("id").GetString());
            }

            var off = await engine.Commands.InvokeAsync(McpServerHost.ToggleCommand, null, CommandContext.Desktop, cts.Token);
            Assert.IsTrue(off.IsSuccess);
            Assert.IsFalse(host.IsRunning);
        });
    }

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
