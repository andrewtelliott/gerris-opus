using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.TestKit;
using static Gerris.Mcp.Tests.LiveDebugFixture;
using static Gerris.Mcp.Tests.McpDebugSessionHelpers;

namespace Gerris.Mcp.Tests;

/// <summary>G-268: the write rows assign a variable in a container or an assignable expression in the debuggee. Both need the Execute scope; a container or frame from an earlier stop is stale and is refused before the adapter is called.</summary>
[TestClass]
public sealed class McpDebugWriteTests
{
    private const string Locals = """{"variables":[{"name":"x","value":"1","type":"int","variablesReference":0}]}""";
    private const string LocalsAfterSet = """{"variables":[{"name":"x","value":"2","type":"int","variablesReference":0}]}""";
    private const string SetBody = """{"value":"2","type":"int","variablesReference":0}""";
    private const string ExpressionBody = """{"value":"3","type":"int","variablesReference":0}""";
    private const string WritableCapabilities = """{"supportsConfigurationDoneRequest":true,"supportsSetVariable":true,"supportsSetExpression":true}""";

    [TestMethod]
    public async Task SetVariableValue_StoppedContainer_ReturnsTheNewValue()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("set_variable_value", Args(workspaceId, ("variablesReference", 20), ("stopGeneration", stop.StopGeneration), ("name", "x"), ("value", "2")), cancellationToken: cts.Token);
            var set = await adapter.ReceiveAsync("setVariable");
            await adapter.RespondAsync(set, SetBody);
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual("2", Structured(result).GetProperty("value").GetString());
            Assert.AreEqual(0, Structured(result).GetProperty("variablesReference").GetInt32());
        }
    }

    [TestMethod]
    public async Task SetVariableValue_CachedChildren_AreReadAgainAfterTheChange()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);
            var container = new VariablesHandle(20, stop.StopGeneration);

            var primed = session.GetVariablesAsync(container, start: 0, count: 100, cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("variables"), Locals);
            await primed;

            var call = client.CallToolAsync("set_variable_value", Args(workspaceId, ("variablesReference", 20), ("stopGeneration", stop.StopGeneration), ("name", "x"), ("value", "2")), cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("setVariable"), SetBody);
            await call;

            var reread = session.GetVariablesAsync(container, start: 0, count: 100, cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("variables"), LocalsAfterSet);
            var window = await reread;
            Assert.AreEqual("2", window.Value.Variables[0].Value);
        }
    }

    [TestMethod]
    public async Task SetVariableValue_ContainerFromEarlierStop_ReturnsStaleVersionWithoutAdapterCall()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("set_variable_value", Args(workspaceId, ("variablesReference", 20), ("stopGeneration", stop.StopGeneration - 1), ("name", "x"), ("value", "2")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task SetVariableValue_EmptyName_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("set_variable_value", Args(workspaceId, ("variablesReference", 20), ("stopGeneration", stop.StopGeneration), ("name", ""), ("value", "2")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task SetVariableValue_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("set_variable_value", Args(workspaceId, ("variablesReference", 20), ("stopGeneration", stop.StopGeneration), ("name", "x"), ("value", "2")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task SetExpressionValue_GlobalScope_ReturnsTheNewValue()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("set_expression_value", Args(workspaceId, ("expression", "x"), ("value", "3")), cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("setExpression"), ExpressionBody);
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual("3", Structured(result).GetProperty("value").GetString());
        }
    }

    [TestMethod]
    public async Task SetExpressionValue_FrameFromEarlierStop_ReturnsStaleVersionWithoutAdapterCall()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("set_expression_value", Args(workspaceId, ("expression", "x"), ("value", "3"), ("frameId", 10), ("stopGeneration", stop.StopGeneration - 1)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task SetExpressionValue_FrameWithoutGeneration_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("set_expression_value", Args(workspaceId, ("expression", "x"), ("value", "3"), ("frameId", 10)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task SetExpressionValue_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("set_expression_value", Args(workspaceId, ("expression", "x"), ("value", "3")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        }
    }
}
