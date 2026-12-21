using Gerris.Debugging;
using Gerris.Engine;
using Gerris.TestKit;
using static Gerris.Mcp.Tests.LiveDebugFixture;
using static Gerris.Mcp.Tests.McpDebugSessionHelpers;

namespace Gerris.Mcp.Tests;

/// <summary>G-320: an MCP client and a UI-side subscriber share one debug session. The MCP client sets a breakpoint, a human steps, the MCP client reads the new stack and edits a variable, and the UI-side subscriber sees each change.</summary>
[TestClass]
public sealed class McpDebugWorkflowTests
{
    private const string MainPath = "src/main.c";
    private const string StepBody = """{"reason":"step","threadId":1,"allThreadsStopped":true}""";
    private const string SetBody = """{"value":"2","type":"int","variablesReference":0}""";
    private const string Locals = """{"variables":[{"name":"x","value":"1","type":"int","variablesReference":0}]}""";
    private const string LocalsAfterSet = """{"variables":[{"name":"x","value":"2","type":"int","variablesReference":0}]}""";
    private const string WritableCapabilities = """{"supportsConfigurationDoneRequest":true,"supportsSetVariable":true,"supportsSetExpression":true}""";

    [TestMethod]
    public async Task SharedSession_McpBreakpointHumanStepMcpEdit_UiSubscriberSeesEachChange()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token, WritableCapabilities);
        using (engine)
        {
            // UI-side subscriber: records the breakpoint store change that the MCP call produces.
            var breakpointSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.Breakpoints!.Changed += _ => breakpointSeen.TrySetResult();

            var first = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            // MCP sets the breakpoint; the UI-side subscriber sees it.
            var set = await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);
            Assert.IsFalse(set.IsError ?? false);
            await breakpointSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            Assert.HasCount(1, engine.Breakpoints!.List());
            await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), """{"breakpoints":[{"verified":true,"line":3}]}""");

            // A human steps through the service; the session records a new stop.
            var step = session.StepOverAsync(1, cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("next"), "{}");
            var second = await StopAsync(adapter, session, first.Sequence, cts.Token);
            Assert.IsTrue((await step).IsSuccess);
            Assert.IsGreaterThan(first.StopGeneration, second.StopGeneration);

            // MCP reads the stack of the new stop.
            var stack = client.CallToolAsync("get_call_stack", Args(workspaceId), cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("stackTrace"), Frames(temp.PathOf("proj/src/main.c")));
            var stackResult = await stack;
            Assert.IsFalse(stackResult.IsError ?? false);
            var frames = Structured(stackResult).GetProperty("items");
            Assert.AreEqual("main", frames[0].GetProperty("name").GetString());
            Assert.AreEqual(second.StopGeneration, frames[0].GetProperty("stopGeneration").GetInt64());

            // MCP edits a variable in the new stop.
            var edit = client.CallToolAsync("set_variable_value", Args(workspaceId, ("variablesReference", 20), ("stopGeneration", second.StopGeneration), ("name", "x"), ("value", "2")), cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("setVariable"), SetBody);
            var editResult = await edit;
            Assert.IsFalse(editResult.IsError ?? false);
            Assert.AreEqual("2", Structured(editResult).GetProperty("value").GetString());

            // The UI-side subscriber reads the same container and sees the new value.
            var container = new VariablesHandle(20, second.StopGeneration);
            var window = session.GetVariablesAsync(container, start: 0, count: 100, cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("variables"), LocalsAfterSet);
            Assert.AreEqual("2", (await window).Value.Variables[0].Value);

            // The human continues; the debuggee prints the changed value and stops again, so the stop orders the output before the read.
            var resume = session.ContinueAsync(1, cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), """{"allThreadsContinued":true}""");
            Assert.IsTrue((await resume).IsSuccess);
            await adapter.EventAsync("output", """{"category":"stdout","output":"x=2\n"}""");
            await StopAsync(adapter, session, second.Sequence, cts.Token);

            // MCP reads the final output; it confirms the edit.
            var output = await client.CallToolAsync("get_debug_output", Args(workspaceId, ("sessionId", sessionId)), cancellationToken: cts.Token);
            Assert.IsFalse(output.IsError ?? false);
            var entries = Structured(output).GetProperty("entries");
            Assert.AreEqual("x=2\n", entries[entries.GetArrayLength() - 1].GetProperty("text").GetString());
        }
    }

    private static string Frames(string mainPath) =>
        $$"""{"stackFrames":[{"id":10,"name":"main","source":{"path":"{{mainPath}}"},"line":4,"column":1},{"id":11,"name":"start","line":0,"column":0}]}""";
}
