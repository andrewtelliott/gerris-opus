using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Core.Settings;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-276: commands, settings and language configurations over MCP, with scope and secret checks.</summary>
[TestClass]
public sealed class McpConfigurationToolsTests
{
    [TestMethod]
    public async Task ListCommands_ReadOnlyCaller_ListsOnlyVisibleCommands()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var runs = new List<string>();
        Register(engine, "test.read", runs, scope: "Read");
        Register(engine, "test.edit", runs, scope: "Edit");
        Register(engine, "test.ui", runs, uiOnly: true);
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var ids = Items(Structured(await client.CallToolAsync("list_commands", null, cancellationToken: cts.Token)), "items")
            .Select(item => item.GetProperty("id").GetString()!)
            .Where(id => id.StartsWith("test.", StringComparison.Ordinal))
            .ToArray();

        CollectionAssert.AreEqual(new[] { "test.read" }, ids);
    }

    [TestMethod]
    public async Task ListCommands_ProgrammerCallerWithoutDebugScope_HidesCommandNeedingDebugAndExecute()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var registered = engine.Commands.Register(new CommandDescriptor("test.start", "Start", "Test", ["Debug", "Execute"]), (_, _, _) => ValueTask.FromResult(OperationResult.Success<JsonElement?>(null)));
        Assert.IsTrue(registered.IsSuccess);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);

        var ids = Items(Structured(await client.CallToolAsync("list_commands", null, cancellationToken: cts.Token)), "items")
            .Select(item => item.GetProperty("id").GetString()!)
            .Where(id => id.StartsWith("test.", StringComparison.Ordinal))
            .ToArray();

        CollectionAssert.AreEqual(Array.Empty<string>(), ids);
    }

    [TestMethod]
    public async Task ExecuteCommand_ProgrammerRunsEditScopedCommand_HandlerRunsAndResultIsReturned()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var runs = new List<string>();
        Register(engine, "test.edit", runs, scope: "Edit", result: Json("""{"ok":true}"""));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);

        var result = await client.CallToolAsync(
            "execute_command",
            new Dictionary<string, object?> { ["commandId"] = "test.edit" },
            cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.IsTrue(Structured(result).GetProperty("result").GetProperty("ok").GetBoolean());
        CollectionAssert.AreEqual(new[] { "test.edit" }, runs);
    }

    [TestMethod]
    public async Task ExecuteCommand_ReadOnlyCallerRunsEditScopedCommand_ReturnsPermissionDeniedAndDoesNotRun()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var runs = new List<string>();
        Register(engine, "test.edit", runs, scope: "Edit");
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync(
            "execute_command",
            new Dictionary<string, object?> { ["commandId"] = "test.edit" },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.AreEqual(0, runs.Count);
    }

    [TestMethod]
    public async Task ExecuteCommand_UiOnlyCommand_ReturnsNotFoundAndDoesNotRun()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var runs = new List<string>();
        Register(engine, "test.ui", runs, uiOnly: true);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync(
            "execute_command",
            new Dictionary<string, object?> { ["commandId"] = "test.ui" },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        Assert.AreEqual(0, runs.Count);
    }

    [TestMethod]
    public async Task ExecuteCommand_ResultOverPageCap_ReturnsLimitExceeded()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var huge = JsonSerializer.SerializeToElement(new string('x', McpPaging.MaxPageBytes + 1));
        Register(engine, "test.huge", [], result: huge);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync(
            "execute_command",
            new Dictionary<string, object?> { ["commandId"] = "test.huge" },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.LimitExceeded, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ListCommands_ManyCommands_PagesWalkEveryCommandOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var title = new string('t', 200);
        var runs = new List<string>();
        for (var i = 0; i < 1000; i++)
        {
            Register(engine, $"bulk.{i:0000}", runs, title: title);
        }

        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
        var ids = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var args = cursor is null ? null : new Dictionary<string, object?> { ["cursor"] = cursor };
            var page = Structured(await client.CallToolAsync("list_commands", args, cancellationToken: cts.Token));
            ids.AddRange(Items(page, "items").Select(item => item.GetProperty("id").GetString()!).Where(id => id.StartsWith("bulk.", StringComparison.Ordinal)));
            cursor = NextCursor(page);
            pages++;
        }
        while (cursor is not null);

        Assert.IsTrue(pages > 1);
        Assert.AreEqual(1000, ids.Distinct().Count());
        Assert.AreEqual(1000, ids.Count);
    }

    [TestMethod]
    public async Task GetCommandInfo_UnknownCommand_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync(
            "get_command_info",
            new Dictionary<string, object?> { ["commandId"] = "no.such.command" },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetSettings_NoDataDirectory_ReturnsUnsupported()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync("get_settings", null, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.Unsupported, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetSettings_StoredSecretNamedEntry_IsOmittedFromTheResult()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        data.WriteText("settings.json", """{"theme":"dark","apiToken":"abc123secret"}""");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync("get_settings", null, cancellationToken: cts.Token);

        var text = Structured(result).GetRawText();
        Assert.IsFalse(text.Contains("abc123secret", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("apiToken", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("\"theme\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SetSetting_ValidTheme_UiSeesTheNewValueInTheSettingsStore()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync(
            "set_setting",
            new Dictionary<string, object?> { ["name"] = "theme", ["value"] = "dark" },
            cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(ThemePreference.Dark, engine.Settings!.Load().Settings.Theme);
    }

    [TestMethod]
    public async Task SetSetting_InvalidFontSize_ReturnsInvalidArgumentAndLeavesFileUnchanged()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
        await client.CallToolAsync("set_setting", new Dictionary<string, object?> { ["name"] = "theme", ["value"] = "dark" }, cancellationToken: cts.Token);
        var before = File.ReadAllText(engine.Settings!.FilePath);

        var result = await client.CallToolAsync(
            "set_setting",
            new Dictionary<string, object?> { ["name"] = "fontSize", ["value"] = 1 },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        Assert.AreEqual(before, File.ReadAllText(engine.Settings.FilePath));
    }

    [TestMethod]
    public async Task SetSetting_UnknownName_ReturnsInvalidArgumentAndWritesNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync(
            "set_setting",
            new Dictionary<string, object?> { ["name"] = "fontSizes", ["value"] = 12 },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        Assert.IsFalse(File.Exists(engine.Settings!.FilePath));
    }

    [TestMethod]
    public async Task SetSetting_SecretName_ReturnsInvalidArgumentAndWritesNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync(
            "set_setting",
            new Dictionary<string, object?> { ["name"] = "apiToken", ["value"] = "x" },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        Assert.IsFalse(File.Exists(engine.Settings!.FilePath));
    }

    [TestMethod]
    public async Task GetSetting_UnknownName_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);

        var result = await client.CallToolAsync("get_setting", new Dictionary<string, object?> { ["name"] = "noSuchSetting" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ListLanguages_DefaultDefinitions_NeverExposeProviderCommands()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var page = Structured(await client.CallToolAsync("list_language_configurations", null, cancellationToken: cts.Token));
        var items = Items(page, "items").ToList();

        Assert.IsTrue(items.Count > 0);
        Assert.IsFalse(page.GetRawText().Contains("providerCommand", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GetLanguage_UnknownId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync("get_language_configuration", new Dictionary<string, object?> { ["languageId"] = "no-such-language" }, cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    private static void Register(GerrisEngine engine, string id, List<string> runs, string scope = "Read", bool uiOnly = false, string title = "Title", JsonElement? result = null)
    {
        var descriptor = new CommandDescriptor(id, title, "Test", scope is null ? null : [scope], uiOnly);
        var registered = engine.Commands.Register(descriptor, (_, _, _) =>
        {
            runs.Add(id);
            return ValueTask.FromResult(OperationResult.Success(result));
        });
        Assert.IsTrue(registered.IsSuccess);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken cancellationToken)
    {
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, profile));
        return await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cancellationToken);
    }

    private static IEnumerable<JsonElement> Items(JsonElement page, string property) =>
        page.GetProperty(property).EnumerateArray();

    private static string? NextCursor(JsonElement page) =>
        page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
