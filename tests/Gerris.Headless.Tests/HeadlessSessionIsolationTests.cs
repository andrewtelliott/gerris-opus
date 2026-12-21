using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Gerris.Mcp;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Headless.Tests;

/// <summary>
/// Cross-client isolation over real HTTP sessions: each MCP session owns its own operations, so closing one client
/// cancels only the operations that client started.
/// </summary>
[TestClass]
public sealed class HeadlessSessionIsolationTests
{
    private const string Token = "isolation-test-token-7c2e";

    [TestMethod]
    public async Task Http_ClosingOneClient_CancelsOnlyItsOwnOperation()
    {
        using var temp = TempWorkspace.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var engine = HeadlessHost.CreateEngine();
        using var operations = new McpOperations(TimeProvider.System, TimeSpan.FromMinutes(10));

        var cancelled = new ConcurrentDictionary<string, TaskCompletionSource>();
        var owners = new ConcurrentDictionary<string, string>();
        var ids = new ConcurrentDictionary<string, string>();
        foreach (var name in new[] { "A", "B" })
        {
            cancelled[name] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // start_debugging is a catalog name; the test supplies its own handler, so no product tool is added.
        var registry = McpToolRegistry.Create([
            new McpToolRegistration("start_debugging", """{"type":"object"}""", (call, _) =>
            {
                var client = call.Arguments.GetProperty("client").GetString()!;
                var started = operations.Start(call.Session.Owner, "test_tool", async ct =>
                {
                    using var registration = ct.Register(() => cancelled[client].TrySetResult());
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return new CallToolResult();
                });
                owners[client] = call.Session.Owner;
                ids[client] = started.Value;
                return ValueTask.FromResult(new CallToolResult
                {
                    Content = [new TextContentBlock { Text = started.Value }],
                });
            }),
        ]);

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var port = FreePort();
        var serving = Program.ServeHttpAsync(port, Token, engine, temp.Root, McpProfile.Full, registry, operations, cts.Token, () => ready.TrySetResult());
        await ready.Task.WaitAsync(cts.Token);

        var endpoint = new Uri($"http://localhost:{port}/mcp");
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        var clientA = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions { Endpoint = endpoint }, http), null, null, cts.Token);
        var clientB = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions { Endpoint = endpoint }, http), null, null, cts.Token);
        await using (clientB)
        {
            await clientA.CallToolAsync("start_debugging", new Dictionary<string, object?> { ["client"] = "A" }, cancellationToken: cts.Token);
            await clientB.CallToolAsync("start_debugging", new Dictionary<string, object?> { ["client"] = "B" }, cancellationToken: cts.Token);

            Assert.AreEqual(McpOperationState.Running, operations.Poll(owners["B"], ids["B"]).Value.State);

            await clientA.DisposeAsync();
            await cancelled["A"].Task.WaitAsync(cts.Token);

            Assert.AreEqual(McpOperationState.Running, operations.Poll(owners["B"], ids["B"]).Value.State);
            Assert.IsFalse(cancelled["B"].Task.IsCompleted);
        }

        cts.Cancel();
        try
        {
            await serving;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
