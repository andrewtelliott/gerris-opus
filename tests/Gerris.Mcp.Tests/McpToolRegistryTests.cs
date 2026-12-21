using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Core.Security;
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
    public async Task Call_HandlerEchoesConfiguredSecret_OutputHasMarkerInTextAndStructuredContent()
    {
        const string secret = "tok-7f3c9a1e52";
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var failing = McpToolAdapters.Sync(_ => McpResults.Failure(new OperationError(
            ErrorCodes.InvalidState,
            $"bad credential {secret}",
            new Dictionary<string, string> { ["detail"] = secret })));
        var registry = McpToolRegistry.Create(
            [new McpToolRegistration("get_workspace", ObjectSchema, failing)],
            new SecretRedactor([secret]));

        var result = await registry.Call(session, "get_workspace", null, CancellationToken.None);

        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        Assert.DoesNotContain(secret, text);
        Assert.Contains(new string('*', secret.Length), text);
        Assert.IsFalse(result.StructuredContent?.GetRawText().Contains(secret, StringComparison.Ordinal) ?? false);
    }

    [TestMethod]
    public async Task Call_StructuredNumberEqualsSecretDigits_JsonStaysValidAndNumberKept()
    {
        const string secret = "100000";
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var structured = McpToolAdapters.Sync(_ => new CallToolResult
        {
            Content = [new TextContentBlock { Text = "ok" }],
            StructuredContent = JsonDocument.Parse("""{"count":100000,"note":"n 100000"}""").RootElement.Clone(),
        });
        var registry = McpToolRegistry.Create(
            [new McpToolRegistration("get_workspace", ObjectSchema, structured)],
            new SecretRedactor([secret]));

        var result = await registry.Call(session, "get_workspace", null, CancellationToken.None);

        var value = result.StructuredContent!.Value;
        Assert.AreEqual(100000, value.GetProperty("count").GetInt32());
        Assert.AreEqual("n ******", value.GetProperty("note").GetString());
    }

    [TestMethod]
    public async Task Call_ReadDocumentTextHoldsSecret_MaskKeepsEveryOffset()
    {
        const string secret = "tok-7f3c9a1e52";
        const string original = "head tok-7f3c9a1e52 middle tail";
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var read = McpToolAdapters.Sync(_ => new CallToolResult { Content = [new TextContentBlock { Text = original }] });
        var registry = McpToolRegistry.Create(
            [new McpToolRegistration("get_workspace", ObjectSchema, read)],
            new SecretRedactor([secret]));

        var result = await registry.Call(session, "get_workspace", null, CancellationToken.None);

        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        Assert.AreEqual(original.Length, text.Length);
        Assert.AreEqual(original.IndexOf("tail", StringComparison.Ordinal), text.IndexOf("tail", StringComparison.Ordinal));
        Assert.DoesNotContain(secret, text);
    }

    [TestMethod]
    public void ListTools_ReadOnlyProfile_ListsOnlyReadTools()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));

        var registry = McpToolTable.CreateRegistry();
        var full = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));

        var names = registry.ListTools(session).Select(tool => tool.Name).ToArray();

        // Exactly the registered tools that need no scope beyond Read; the scopes themselves are pinned by McpToolCatalogTests.
        var expected = registry.ListTools(full).Select(tool => tool.Name).Where(name => McpToolCatalog.Find(name)!.RequiredScopes == McpScopes.Read).ToArray();
        CollectionAssert.AreEqual(expected, names);
        CollectionAssert.Contains(names, "read_document");
        CollectionAssert.DoesNotContain(names, "apply_edits");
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
