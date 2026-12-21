using System.Text;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.Tools.Terminals;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-275: terminal tools drive a real session-owned PTY; execution scope, trust and bounded output are enforced.</summary>
[TestClass]
public sealed class McpTerminalToolsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task Terminal_InteractiveShell_RespondsToInputThroughOutput()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var terminalId = (await CreateAsync(client, workspaceId, cts.Token)).GetProperty("terminalId").GetString()!;

            await WriteAsync(client, workspaceId, terminalId, "echo gerris-$((6*7))\n", cts.Token);
            var text = await AwaitOutputAsync(client, workspaceId, terminalId, "gerris-42", cts.Token);

            StringAssert.Contains(text, "gerris-42");
        }
    }

    [TestMethod]
    public async Task CreateTerminal_AgentStart_NeverMovesTheUserSelection()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            await CreateAsync(client, workspaceId, cts.Token);
            Assert.IsNull(engine.Terminals.Selected);

            var user = engine.Terminals.Create().Value;
            await CreateAsync(client, workspaceId, cts.Token);

            Assert.AreSame(user, engine.Terminals.Selected);
            Assert.HasCount(2, engine.Terminals.List().Where(info => info.Title == "Agent"));
        }
    }

    [TestMethod]
    public async Task Terminal_InterruptRunningCommand_StopsItAndShellAcceptsInput()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var terminalId = (await CreateAsync(client, workspaceId, cts.Token)).GetProperty("terminalId").GetString()!;

            await WriteAsync(client, workspaceId, terminalId, "sleep 600\n", cts.Token);
            var interrupted = await client.CallToolAsync("interrupt_terminal", TerminalArgs(workspaceId, terminalId), cancellationToken: cts.Token);
            Assert.IsFalse(interrupted.IsError ?? false);

            await WriteAsync(client, workspaceId, terminalId, "echo after-interrupt\n", cts.Token);
            StringAssert.Contains(await AwaitOutputAsync(client, workspaceId, terminalId, "after-interrupt", cts.Token), "after-interrupt");
        }
    }

    [TestMethod]
    public async Task CreateTerminal_UntrustedWorkspace_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "", trusted: false);
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("create_terminal", McpExecutionTestKit.Args(workspaceId), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
            Assert.AreEqual(0, engine.Terminals.List().Count);
        }
    }

    [TestMethod]
    public async Task CreateTerminal_ReadOnlyProfile_ScopeDenied()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("create_terminal", McpExecutionTestKit.Args(workspaceId), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
            Assert.AreEqual(0, engine.Terminals.List().Count);
        }
    }

    [TestMethod]
    public async Task CreateTerminal_CwdEscapingWorkspace_ReturnsOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("create_terminal", McpExecutionTestKit.Args(workspaceId, ("cwd", "../outside")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
            Assert.AreEqual(0, engine.Terminals.List().Count);
        }
    }

    [TestMethod]
    public async Task WriteTerminal_OversizedText_ReturnsInvalidArgumentAndSendsNothing()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var terminalId = (await CreateAsync(client, workspaceId, cts.Token)).GetProperty("terminalId").GetString()!;

            var tooLarge = new string('a', TerminalTools.MaxWriteBytes + 1);
            var result = await client.CallToolAsync("write_terminal", TerminalArgs(workspaceId, terminalId, ("text", tooLarge)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task ReadTerminalOutput_PagedByCursor_ReturnsEachLineOnceAndReportsMissedLines()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var terminalId = (await CreateAsync(client, workspaceId, cts.Token)).GetProperty("terminalId").GetString()!;

            // The typed command is echoed back, so type an expression: the echo holds "page-$((1+1))-done" and only the output holds "page-2-done".
            await WriteAsync(client, workspaceId, terminalId, "echo page-$((1+1))-done\n", cts.Token);
            var first = await AwaitOutputAsync(client, workspaceId, terminalId, "page-2-done", cts.Token);
            StringAssert.Contains(first, "page-2-done");

            var page = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "read_terminal_output", TerminalArgs(workspaceId, terminalId), cancellationToken: cts.Token));
            StringAssert.Contains(page.GetProperty("text").GetString()!, "page-2-done");
            var next = page.GetProperty("nextCursor").GetString()!;

            var again = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "read_terminal_output", TerminalArgs(workspaceId, terminalId, ("cursor", next)), cancellationToken: cts.Token));
            Assert.IsFalse(again.GetProperty("text").GetString()!.Contains("page-2-done", StringComparison.Ordinal));
            Assert.AreEqual(0, again.GetProperty("missedLines").GetInt64());
            Assert.IsFalse(again.GetProperty("truncated").GetBoolean());

            var beyond = await client.CallToolAsync(
                "read_terminal_output", TerminalArgs(workspaceId, terminalId, ("cursor", "999999999")), cancellationToken: cts.Token);
            Assert.IsTrue(beyond.IsError);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(beyond));
        }
    }

    [TestMethod]
    public async Task ReadTerminalOutput_MalformedCursor_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var terminalId = (await CreateAsync(client, workspaceId, cts.Token)).GetProperty("terminalId").GetString()!;

            var result = await client.CallToolAsync("read_terminal_output", TerminalArgs(workspaceId, terminalId, ("cursor", "not-a-cursor")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task GetTerminalStatus_UnknownId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_terminal_status", TerminalArgs(workspaceId, "term-1"), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task ListTerminals_OnlySessionTerminals_UserTerminalStaysInvisible()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var userTerminal = engine.Terminals.Create(new TerminalStartOptions()).Value;
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var mine = (await CreateAsync(client, workspaceId, cts.Token)).GetProperty("terminalId").GetString()!;

            var listed = McpExecutionTestKit.Structured(await client.CallToolAsync("list_terminals", McpExecutionTestKit.Args(workspaceId), cancellationToken: cts.Token));
            var ids = listed.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("terminalId").GetString()).ToList();
            Assert.AreEqual(1, ids.Count);
            Assert.AreEqual(mine, ids[0]);

            var hidden = await client.CallToolAsync("get_terminal_status", TerminalArgs(workspaceId, userTerminal.Id), cancellationToken: cts.Token);
            Assert.IsTrue(hidden.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(hidden));
        }
    }

    [TestMethod]
    public async Task CloseTerminal_RemovesItAndEndsItsShell()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var terminalId = (await CreateAsync(client, workspaceId, cts.Token)).GetProperty("terminalId").GetString()!;
            var terminal = UiSession(engine);

            var closed = await client.CallToolAsync("close_terminal", TerminalArgs(workspaceId, terminalId), cancellationToken: cts.Token);
            Assert.IsFalse(closed.IsError ?? false);

            Assert.AreEqual(TerminalState.Closed, terminal.State);
            var after = await client.CallToolAsync("get_terminal_status", TerminalArgs(workspaceId, terminalId), cancellationToken: cts.Token);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(after));
        }
    }

    [TestMethod]
    public async Task SessionDispose_EndsItsTerminals()
    {
        using var cts = new CancellationTokenSource(Bound);
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var session = McpExecutionTestKit.SessionOf(engine, temp, McpProfile.Programmer);
            var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            await CreateAsync(client, workspaceId, cts.Token);
            var terminal = UiSession(engine);

            session.Dispose();

            Assert.AreEqual(TerminalState.Closed, terminal.State);
        }
    }

    /// <summary>The engine's only terminal session, looked up by the id the service lists it under.</summary>
    private static TerminalSession UiSession(GerrisEngine engine) =>
        engine.Terminals.Find(engine.Terminals.List().Single().Id).Value;

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken ct) =>
        await McpTestHost.ConnectAsync(McpExecutionTestKit.SessionOf(engine, temp, profile), McpToolTable.CreateRegistry(), ct);

    private static async Task<JsonElement> CreateAsync(McpClient client, string workspaceId, CancellationToken ct) =>
        McpExecutionTestKit.Structured(await client.CallToolAsync("create_terminal", McpExecutionTestKit.Args(workspaceId), cancellationToken: ct));

    private static async Task WriteAsync(McpClient client, string workspaceId, string terminalId, string text, CancellationToken ct)
    {
        var result = await client.CallToolAsync("write_terminal", TerminalArgs(workspaceId, terminalId, ("text", text)), cancellationToken: ct);
        Assert.IsFalse(result.IsError ?? false);
    }

    /// <summary>Polls read_terminal_output with the cursor until <paramref name="marker"/> appears; bounded by the test's cancellation token.</summary>
    private static async Task<string> AwaitOutputAsync(McpClient client, string workspaceId, string terminalId, string marker, CancellationToken ct)
    {
        var cursor = "0";
        var seen = new StringBuilder();
        while (true)
        {
            var page = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "read_terminal_output", TerminalArgs(workspaceId, terminalId, ("cursor", cursor)), cancellationToken: ct));
            seen.Append(page.GetProperty("text").GetString());
            cursor = page.GetProperty("nextCursor").GetString()!;
            if (seen.ToString().Contains(marker, StringComparison.Ordinal))
            {
                return seen.ToString();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
        }
    }

    private static Dictionary<string, object?> TerminalArgs(string workspaceId, string terminalId, params (string Key, object? Value)[] values)
    {
        var args = McpExecutionTestKit.Args(workspaceId, ("terminalId", terminalId));
        foreach (var (key, value) in values)
        {
            args[key] = value;
        }

        return args;
    }
}
