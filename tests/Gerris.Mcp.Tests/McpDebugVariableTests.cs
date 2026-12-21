using System.Text;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.LiveDebugFixture;
using static Gerris.Mcp.Tests.McpDebugSessionHelpers;

namespace Gerris.Mcp.Tests;

/// <summary>G-267: the variable read rows return a frame's locals and globals, the children of a container in windows, and one value by name. A container from an earlier stop is stale and is refused.</summary>
[TestClass]
public sealed class McpDebugVariableTests
{
    private const string Scopes = """{"scopes":[{"name":"Locals","presentationHint":"locals","variablesReference":20,"expensive":false},{"name":"Globals","presentationHint":"globals","variablesReference":21,"expensive":false}]}""";
    private const string Locals = """{"variables":[{"name":"x","value":"1","type":"int","variablesReference":0},{"name":"p","value":"Point","type":"Point","variablesReference":30,"namedVariables":2}]}""";

    [TestMethod]
    public async Task LocalVariables_StoppedFrame_ReturnsLocalsWithChildHandlesAndTheUiSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_local_variables", Args(workspaceId, ("threadId", 1), ("frameId", 10), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);
            var scopes = await adapter.ReceiveAsync("scopes");
            await adapter.RespondAsync(scopes, Scopes);
            var variables = await adapter.ReceiveAsync("variables");
            await adapter.RespondAsync(variables, Locals);
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            var items = Structured(result).GetProperty("items");
            Assert.AreEqual(2, items.GetArrayLength());
            Assert.AreEqual("p", items[1].GetProperty("name").GetString());
            Assert.AreEqual(30, items[1].GetProperty("variablesReference").GetInt32());
            Assert.IsTrue(items[1].GetProperty("hasChildren").GetBoolean());
            Assert.AreEqual(stop.StopGeneration, items[1].GetProperty("stopGeneration").GetInt64());

            var uiView = await session.GetVariablesAsync(new VariablesHandle(20, stop.StopGeneration), start: 0, count: 100, cancellationToken: cts.Token);
            Assert.AreEqual("p", uiView.Value.Variables[1].Name);
        }
    }

    [TestMethod]
    public async Task GlobalVariables_StoppedFrame_ReturnsTheGlobalsScope()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_global_variables", Args(workspaceId, ("threadId", 1), ("frameId", 10), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);
            var scopes = await adapter.ReceiveAsync("scopes");
            await adapter.RespondAsync(scopes, Scopes);
            var variables = await adapter.ReceiveAsync("variables");
            Assert.AreEqual(21, variables.Arguments.GetProperty("variablesReference").GetInt32());
            await adapter.RespondAsync(variables, """{"variables":[{"name":"g","value":"7","variablesReference":0}]}""");
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual("g", Structured(result).GetProperty("items")[0].GetProperty("name").GetString());
        }
    }

    [TestMethod]
    public async Task LocalVariables_NoLocalsScope_ReturnsUnsupportedWithReason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_local_variables", Args(workspaceId, ("threadId", 1), ("frameId", 10), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);
            var scopes = await adapter.ReceiveAsync("scopes");
            await adapter.RespondAsync(scopes, """{"scopes":[{"name":"Globals","variablesReference":21,"expensive":false}]}""");
            var result = await call;

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.Unsupported, McpTestHost.CodeOf(result));
            Assert.AreEqual("no_locals_scope", Structured(result).GetProperty("details").GetProperty("reason").GetString());
        }
    }

    [TestMethod]
    public async Task VariableChildren_LargerThanWindow_ReturnsWindowAndNextStart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var first = client.CallToolAsync("get_variable_children", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", stop.StopGeneration), ("count", 2)), cancellationToken: cts.Token);
            var firstRequest = await adapter.ReceiveAsync("variables");
            Assert.AreEqual(2, firstRequest.Arguments.GetProperty("count").GetInt32());
            await adapter.RespondAsync(firstRequest, """{"variables":[{"name":"a","value":"1","variablesReference":0},{"name":"b","value":"2","variablesReference":0},{"name":"c","value":"3","variablesReference":0}]}""");
            var firstResult = await first;

            Assert.IsFalse(firstResult.IsError ?? false);
            Assert.AreEqual(2, Structured(firstResult).GetProperty("items").GetArrayLength());
            Assert.AreEqual(2, Structured(firstResult).GetProperty("nextStart").GetInt32());

            var second = client.CallToolAsync("get_variable_children", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", stop.StopGeneration), ("start", 2), ("count", 2)), cancellationToken: cts.Token);
            var secondRequest = await adapter.ReceiveAsync("variables");
            Assert.AreEqual(2, secondRequest.Arguments.GetProperty("start").GetInt32());
            await adapter.RespondAsync(secondRequest, """{"variables":[{"name":"c","value":"3","variablesReference":0}]}""");
            var secondResult = await second;

            Assert.AreEqual("c", Structured(secondResult).GetProperty("items")[0].GetProperty("name").GetString());
            Assert.AreEqual(JsonValueKind.Null, Structured(secondResult).GetProperty("nextStart").ValueKind);
        }
    }

    [TestMethod]
    public async Task VariableChildren_ContainerFromEarlierStop_ReturnsStaleVersionWithoutAskingTheAdapter()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var first = await StopAsync(adapter, session, 0, cts.Token);
            await adapter.EventAsync("continued", """{"threadId":1,"allThreadsContinued":true}""");
            await StopAsync(adapter, session, first.Sequence, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_variable_children", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", first.StopGeneration)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task VariableChildren_ReferenceZero_ReturnsEmptyPageWithoutAskingTheAdapter()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_variable_children", Args(workspaceId, ("variablesReference", 0), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual(0, Structured(result).GetProperty("items").GetArrayLength());
        }
    }

    [TestMethod]
    public async Task VariableChildren_CountOutOfRange_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_variable_children", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", stop.StopGeneration), ("count", 0)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task VariableChildren_MissingReference_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_variable_children", Args(workspaceId), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task VariableValue_ByName_ReturnsTheValueText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_variable_value", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", stop.StopGeneration), ("name", "y")), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("variables");
            await adapter.RespondAsync(request, """{"variables":[{"name":"y","value":"42","variablesReference":0}]}""");
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual("42", Structured(result).GetProperty("text").GetString());
        }
    }

    [TestMethod]
    public async Task VariableValue_NameNotInContainer_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_variable_value", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", stop.StopGeneration), ("name", "missing")), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("variables");
            await adapter.RespondAsync(request, """{"variables":[{"name":"y","value":"42","variablesReference":0}]}""");
            var result = await call;

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
            Assert.AreEqual("variable_not_found", Structured(result).GetProperty("details").GetProperty("reason").GetString());
        }
    }

    [TestMethod]
    public async Task VariableValue_LargeText_PagesWithCursorUntilComplete()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);
            var value = new string('a', 70_000);

            var call = client.CallToolAsync("get_variable_value", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", stop.StopGeneration), ("name", "big")), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("variables");
            await adapter.RespondAsync(request, $$"""{"variables":[{"name":"big","value":"{{value}}","variablesReference":0}]}""");
            var result = await call;

            var text = new StringBuilder(Structured(result).GetProperty("text").GetString());
            var cursor = Structured(result).TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
            Assert.IsNotNull(cursor);
            while (cursor is not null)
            {
                var page = await client.CallToolAsync("get_variable_value", Args(workspaceId, ("variablesReference", 30), ("stopGeneration", stop.StopGeneration), ("name", "big"), ("cursor", cursor)), cancellationToken: cts.Token);
                Assert.IsFalse(page.IsError ?? false);
                text.Append(Structured(page).GetProperty("text").GetString());
                cursor = Structured(page).TryGetProperty("nextCursor", out var more) ? more.GetString() : null;
            }

            Assert.AreEqual(value, text.ToString());
        }
    }

    [TestMethod]
    public async Task LocalVariables_ReadOnlyProfile_ReadsTheLocals()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_local_variables", Args(workspaceId, ("threadId", 1), ("frameId", 10), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);
            var scopes = await adapter.ReceiveAsync("scopes");
            await adapter.RespondAsync(scopes, Scopes);
            var variables = await adapter.ReceiveAsync("variables");
            await adapter.RespondAsync(variables, Locals);
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual(2, Structured(result).GetProperty("items").GetArrayLength());
        }
    }
}
