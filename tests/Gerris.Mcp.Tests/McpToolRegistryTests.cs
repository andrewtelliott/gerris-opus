using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-236 and G-241: only catalog tools register, and a session's profile decides what it lists and may call.</summary>
[TestClass]
public sealed class McpToolRegistryTests
{
    private const string ObjectSchema = """{"type":"object"}""";

    [TestMethod]
    public void Create_SameToolRegisteredTwice_ThrowsArgumentException()
    {
        var rows = new[]
        {
            new McpToolRegistration("get_workspace", ObjectSchema, Unused),
            new McpToolRegistration("get_workspace", ObjectSchema, Unused),
        };

        Assert.ThrowsExactly<ArgumentException>(() => McpToolRegistry.Create(rows));
    }

    [TestMethod]
    public void Create_NameNotInCatalog_ThrowsArgumentException()
    {
        var rows = new[] { new McpToolRegistration("no_such_tool", ObjectSchema, Unused) };

        Assert.ThrowsExactly<ArgumentException>(() => McpToolRegistry.Create(rows));
    }

    [TestMethod]
    public void ListTools_ReadOnlyProfile_ListsOnlyReadTools()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));

        var names = McpToolTable.CreateRegistry().ListTools(session).Select(tool => tool.Name).ToArray();

        CollectionAssert.AreEqual(
            new[]
            {
                "get_workspace",
                "get_workspace_tree",
                "list_files",
                "get_file_info",
                "read_document",
                "open_document",
                "close_document",
                "list_open_documents",
                "get_document_info",
                "read_document_range",
                "get_document_version",
                "get_unsaved_changes",
                "get_document_diff",
                "list_commands",
                "get_command_info",
                "get_settings",
                "get_setting",
                "list_language_configurations",
                "get_language_configuration",
                "get_editor_status",
                "get_capabilities",
                "get_memory_usage",
                "get_active_services",
                "get_events",
                "get_service_diagnostics",
            },
            names);
    }

    [TestMethod]
    public async Task Call_ToolNotAllowedByProfile_ReturnsPermissionDeniedToolError()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));

        var result = await McpToolTable.CreateRegistry().Call(session, "apply_edits", null, CancellationToken.None);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task Call_UnregisteredName_ThrowsUnknownToolProtocolError()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));

        await Assert.ThrowsExactlyAsync<McpProtocolException>(async () =>
            await McpToolTable.CreateRegistry().Call(session, "no_such_tool", null, CancellationToken.None));
    }

    [TestMethod]
    public async Task Call_ClientCancelsWhileHandlerAwaits_HandlerSeesCancellationAndNoToolResult()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancelCall = new CancellationTokenSource();
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = McpToolRegistry.Create(
            [new McpToolRegistration("get_workspace", ObjectSchema, (_, token) => WaitForCancellation(token, started, observed))]);
        await using var client = await McpTestHost.ConnectAsync(session, registry, cts.Token);

        var pending = client.CallToolAsync("get_workspace", null, cancellationToken: cancelCall.Token).AsTask();
        await started.Task.WaitAsync(cts.Token);
        await cancelCall.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
        Assert.IsTrue(await observed.Task.WaitAsync(cts.Token));
    }

    [TestMethod]
    [DataRow(McpProfile.ReadOnly, McpScopes.Read)]
    [DataRow(McpProfile.Programmer, McpScopes.Read | McpScopes.Edit | McpScopes.Execute)]
    [DataRow(McpProfile.Debug, McpScopes.Read | McpScopes.Debug | McpScopes.Execute)]
    [DataRow(McpProfile.Full, McpScopes.All)]
    public void ScopesOf_EachProfile_GrantsItsScopes(McpProfile profile, McpScopes expected)
    {
        Assert.AreEqual(expected, McpProfiles.ScopesOf(profile));
    }

    private static async ValueTask<CallToolResult> WaitForCancellation(
        CancellationToken cancellationToken,
        TaskCompletionSource started,
        TaskCompletionSource<bool> observed)
    {
        started.TrySetResult();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            observed.TrySetResult(true);
            throw;
        }

        observed.TrySetResult(false);
        return new CallToolResult { Content = [] };
    }

    private static ValueTask<CallToolResult> Unused(McpToolCall call, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
