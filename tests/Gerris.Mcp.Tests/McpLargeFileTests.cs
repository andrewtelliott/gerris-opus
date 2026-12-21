using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-305: language tools refuse a document opened in large-file mode with the stable <c>unsupported</c> code and reason <c>large_file</c>.</summary>
[TestClass]
public sealed class McpLargeFileTests
{
    [TestMethod]
    public async Task GetCompletions_LargeFile_ReturnsUnsupportedWithLargeFileReason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/big.cs", string.Concat(Enumerable.Repeat("// filler line for a large file\n", 9 * 1024 * 1024 / 32))); // about 9 MiB, above the 8 MiB threshold
        temp.CreateDirectory("data");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        Assert.IsTrue(engine.Trust!.Grant(WorkspaceRoot.Open(temp.PathOf("proj")).Value!).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token);
        var workspaceId = workspace.StructuredContent!.Value.GetProperty("workspaceId").GetString()!;

        var result = await client.CallToolAsync(
            "get_completions",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "big.cs", ["offset"] = 3 },
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.Unsupported, McpTestHost.CodeOf(result));
        Assert.AreEqual("large_file", result.StructuredContent!.Value.GetProperty("details").GetProperty("reason").GetString());
    }
}
