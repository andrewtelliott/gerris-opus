using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.Languages.Syntax;
using Gerris.Mcp;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Architecture.Tests.Races;

/// <summary>
/// G-292: forced interleavings. Each test holds one side at a known point (a fake process's ready output, a parse held in
/// its completion gate, an in-flight MCP call) and drives the other side into it, so the order is fixed rather than hoped for.
/// </summary>
[TestClass]
public sealed class ForcedRaceTests
{
    private const int Seed = 292;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [TestMethod]
    public void Close_AfterBuildPrintsReady_EndsTheProcessOnlyAfterItSignalled()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        Directory.CreateDirectory(temp.PathOf("data"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        engine.Trust!.Grant(workspace.Root);

        var operation = engine.Execution!.Start(new ExecutionCommand
        {
            Id = "build",
            Kind = ExecutionCommandKind.Custom,
            Executable = FakeProcess.ExecutablePath,
            Arguments = ["out:ready", "sleep-forever"],
        }).Value;

        // The process prints "ready" and then sleeps. The close waits for that line, so it races the running build, not its start.
        using var ready = new ManualResetEventSlim(false);
        void Check()
        {
            if (operation.Snapshot().Output.Text.Contains("ready", StringComparison.Ordinal))
            {
                ready.Set();
            }
        }
        operation.Changed += Check;
        Check();
        Assert.IsTrue(ready.Wait(Patience), $"seed={Seed}: the build never printed ready");

        var close = engine.Workspaces.Close(DirtyClosePolicy.Discard);

        Assert.IsTrue(close.IsSuccess, $"seed={Seed}: close failed: {close.Error}");
        Assert.IsTrue(operation.Completion.Wait(Patience), $"seed={Seed}: the process survived the close");
        Assert.IsNull(engine.Execution, $"seed={Seed}");
    }

    [TestMethod]
    public async Task Dispose_WhileParseIsHeldInItsGate_ParseEndsWithoutThrowing()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Func<DocumentVersion, OperationResult<SyntaxTree>, Task> hold = (_, _) =>
        {
            entered.Set();
            release.Wait(Patience);
            return Task.CompletedTask;
        };
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp", hold);
        var request = session.RequestAsync(DocumentVersion.FromValue(1), TextBuffer.FromText("class A { }").Snapshot, null, CancellationToken.None);

        Assert.IsTrue(entered.Wait(Patience), $"seed={Seed}: the parse never reached its gate");
        session.Dispose();
        release.Set();

        var result = await request.WaitAsync(Patience);
        Assert.IsTrue(result.IsSuccess || result.Error is not null, $"seed={Seed}: the parse ended without a result");
    }

    [TestMethod]
    public async Task Close_WhileTransactionAndSearchRunThroughMcp_EveryCallReturnsAResult()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "alpha");
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        using var cancellation = new CancellationTokenSource(Patience);
        await using var client = await McpRaceHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cancellation.Token);
        var workspaceId = (await client.CallToolAsync("get_workspace", new Dictionary<string, object?>(), cancellationToken: cancellation.Token))
            .StructuredContent!.Value.GetProperty("workspaceId").GetString()!;

        var begin = await client.CallToolAsync("begin_transaction", new Dictionary<string, object?>
        {
            ["workspaceId"] = workspaceId,
            ["changes"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["path"] = "a.txt",
                    ["expectedVersion"] = 1,
                    ["edits"] = new[] { new Dictionary<string, object?> { ["offset"] = 0, ["length"] = 0, ["text"] = "x" } },
                },
            },
        }, cancellationToken: cancellation.Token);
        Assert.IsTrue(begin.IsError != true, $"seed={Seed}: begin_transaction failed: {begin.StructuredContent}");

        // The search and the close run concurrently. Each must end with a tool result; none may throw out of the client.
        var search = client.CallToolAsync("search_workspace", new Dictionary<string, object?>
        {
            ["workspaceId"] = workspaceId,
            ["pattern"] = "alpha",
        }, cancellationToken: cancellation.Token);
        var close = client.CallToolAsync("close_workspace", new Dictionary<string, object?>
        {
            ["workspaceId"] = workspaceId,
            ["discardUnsaved"] = true,
        }, cancellationToken: cancellation.Token);

        var searchResult = await search;
        var closeResult = await close;
        var documented = new[] { "stale_workspace", "cancelled", "invalid_state" };
        Assert.IsTrue(closeResult.IsError != true, $"seed={Seed}: discarding close failed: {McpRaceHost.CodeOf(closeResult)}");
        if (searchResult.IsError == true)
        {
            CollectionAssert.Contains(documented, McpRaceHost.CodeOf(searchResult), $"seed={Seed}: search failed with an undocumented code");
        }

        // Nothing was committed, so the file must be exactly as it was before the transaction began.
        Assert.AreEqual("alpha", File.ReadAllText(temp.PathOf("a.txt")), $"seed={Seed}: the uncommitted transaction changed the file");

        // The workspace was closed once; a second close is refused as stale.
        var again = await client.CallToolAsync("close_workspace", new Dictionary<string, object?>
        {
            ["workspaceId"] = workspaceId,
            ["discardUnsaved"] = true,
        }, cancellationToken: cancellation.Token);
        Assert.IsTrue(again.IsError == true, $"seed={Seed}: the workspace closed twice");
        CollectionAssert.Contains(documented, McpRaceHost.CodeOf(again), $"seed={Seed}: second close failed with an undocumented code");

        // The server still answers the next call, with a documented outcome.
        var next = await client.CallToolAsync("get_workspace", new Dictionary<string, object?>(), cancellationToken: cancellation.Token);
        if (next.IsError == true)
        {
            CollectionAssert.Contains(documented, McpRaceHost.CodeOf(next), $"seed={Seed}: next call failed with an undocumented code");
        }
    }
}
