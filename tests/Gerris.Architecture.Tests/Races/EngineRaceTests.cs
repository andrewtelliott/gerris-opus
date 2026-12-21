using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.Mcp;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Architecture.Tests.Races;

/// <summary>
/// G-292: races through the engine's execution, syntax and MCP surfaces. Rounds run from a fixed seed; failure messages
/// name the seed and round.
/// </summary>
[TestClass]
public sealed class EngineRaceTests
{
    private const int Seed = 292;
    private const int Rounds = 25;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [TestMethod]
    public void Close_WhileBuildRuns_EndsTheProcessAndReleasesExecution()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        Directory.CreateDirectory(temp.PathOf("data"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        engine.Trust!.Grant(workspace.Root);

        var started = engine.Execution!.Start(new ExecutionCommand
        {
            Id = "build",
            Kind = ExecutionCommandKind.Custom,
            Executable = FakeProcess.ExecutablePath,
            Arguments = ["sleep-forever"],
        });
        Assert.IsTrue(started.IsSuccess, $"seed={Seed}: start failed: {started.Error}");
        var operation = started.Value;

        var close = engine.Workspaces.Close(DirtyClosePolicy.Discard);

        Assert.IsTrue(close.IsSuccess, $"seed={Seed}: close failed: {close.Error}");
        Assert.IsTrue(operation.Completion.Wait(Patience), $"seed={Seed}: the build process survived the workspace close");
        Assert.IsNull(engine.Execution, $"seed={Seed}");
    }

    [TestMethod]
    public void Dispose_WhileSyntaxLeaseParses_LeaseEndsWithAResultAndNoThrow()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.cs", "class A { }");
        var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        var document = workspace.Documents.Open("a.cs").Value.Document;

        var lease = Task.Run(() => engine.Syntax.LeaseAsync(document).GetAwaiter().GetResult());
        engine.Dispose();

        Assert.IsTrue(lease.Wait(Patience), $"seed={Seed}: the syntax lease never returned after dispose");
    }

    [TestMethod]
    public async Task ReplaceDocument_SameVersionFromUiAndMcpRacing_ExactlyOneSucceeds()
    {
        using var temp = TempWorkspace.Create();
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        using var cancellation = new CancellationTokenSource(Patience);
        await using var client = await McpRaceHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cancellation.Token);
        var workspaceId = await WorkspaceIdAsync(client, cancellation.Token);
        var random = new Random(Seed);

        for (var round = 0; round < Rounds; round++)
        {
            var path = $"mcp{round}.txt";
            temp.WriteText(path, "base");
            var document = workspace.Documents.Open(path).Value.Document;
            var expected = document.Version;
            var uiOffset = random.Next(0, 5);
            using var ready = new ManualResetEventSlim(false);

            var ui = Task.Run(() =>
            {
                ready.Wait(Patience);
                return document.ApplyEdits(expected, [TextEdit.Insert(uiOffset, "ui")]);
            });
            ready.Set();
            var mcp = await client.CallToolAsync("replace_document", new Dictionary<string, object?>
            {
                ["workspaceId"] = workspaceId,
                ["path"] = path,
                ["expectedVersion"] = expected.Value,
                ["text"] = "mcp",
            }, cancellationToken: cancellation.Token);
            var uiResult = await ui;

            var uiWon = uiResult.IsSuccess;
            var mcpWon = mcp.IsError != true;
            Assert.AreNotEqual(uiWon, mcpWon, $"seed={Seed} round={round}: ui won={uiWon}, mcp won={mcpWon}");
            if (!uiWon)
            {
                Assert.AreEqual(ErrorCodes.StaleVersion, uiResult.Error!.Code, $"seed={Seed} round={round}");
            }
            else
            {
                Assert.AreEqual("stale_version", McpRaceHost.CodeOf(mcp), $"seed={Seed} round={round}");
            }
        }
    }

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken)
    {
        var result = await client.CallToolAsync("get_workspace", new Dictionary<string, object?>(), cancellationToken: cancellationToken);
        return result.StructuredContent!.Value.GetProperty("workspaceId").GetString()!;
    }
}
