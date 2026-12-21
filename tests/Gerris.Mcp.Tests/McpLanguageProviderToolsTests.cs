using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-279: a language provider restarts and reports its setup through MCP, under the engine's trust gate.</summary>
[TestClass]
public sealed class McpLanguageProviderToolsTests
{
    [TestMethod]
    public async Task RestartLanguageProvider_UntrustedWorkspace_IsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("notes.ini", "a=1\n");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "", trusted: false);
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("restart_language_provider", McpExecutionTestKit.Args(workspaceId, ("path", "notes.ini")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task RestartLanguageProvider_LanguageWithoutServer_ReportsProviderUnavailable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("notes.ini", "a=1\n");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("restart_language_provider", McpExecutionTestKit.Args(workspaceId, ("path", "notes.ini")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.ProviderUnavailable, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task RestartLanguageProvider_PathOutsideWorkspace_IsOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("restart_language_provider", McpExecutionTestKit.Args(workspaceId, ("path", "../outside.ini")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task RestartLanguageProvider_ReadOnlyProfile_IsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("notes.ini", "a=1\n");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("restart_language_provider", McpExecutionTestKit.Args(workspaceId, ("path", "notes.ini")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task GetLanguageProviderSetupGuidance_LanguageWithoutServer_ReportsServerNotConfigured()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var guidance = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_language_provider_setup_guidance", McpExecutionTestKit.Args(workspaceId, ("languageId", "ini")), cancellationToken: cts.Token));

            Assert.AreEqual("ini", guidance.GetProperty("languageId").GetString());
            var server = guidance.GetProperty("prerequisites")[0];
            Assert.AreEqual("language_server", server.GetProperty("kind").GetString());
            Assert.AreEqual("not_configured", server.GetProperty("state").GetString());
        }
    }

    [TestMethod]
    public async Task GetLanguageProviderSetupGuidance_MissingDebugAdapter_NamesTypeCommandAndConfigKey()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("data/languages/demo.json", """
            {
              "id": "demo",
              "name": "Demo",
              "extensions": [".demo"],
              "debugAdapter": { "type": "demo-dap", "command": "gerris-no-such-debug-adapter" }
            }
            """);
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var guidance = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_language_provider_setup_guidance", McpExecutionTestKit.Args(workspaceId, ("languageId", "demo")), cancellationToken: cts.Token));

            var adapter = guidance.GetProperty("prerequisites")[1];
            Assert.AreEqual("debug_adapter", adapter.GetProperty("kind").GetString());
            Assert.AreEqual("missing", adapter.GetProperty("state").GetString());
            Assert.AreEqual("gerris-no-such-debug-adapter", adapter.GetProperty("name").GetString());
            var message = adapter.GetProperty("message").GetString()!;
            StringAssert.Contains(message, "'demo-dap'");
            StringAssert.Contains(message, "gerris-no-such-debug-adapter");
            StringAssert.Contains(message, "\"debugAdapter\"");
        }
    }

    [TestMethod]
    public async Task GetLanguageProviderSetupGuidance_UnknownLanguage_IsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_language_provider_setup_guidance", McpExecutionTestKit.Args(workspaceId, ("languageId", "no-such-language")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken ct) =>
        await McpTestHost.ConnectAsync(McpExecutionTestKit.SessionOf(engine, temp, profile), McpToolTable.CreateRegistry(), ct);
}
