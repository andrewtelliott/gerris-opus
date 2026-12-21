using System.Text.Json;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// A temp workspace with files, a headless engine that has it open, and an MCP client connected through the official
/// SDK over the in-memory transport. Shared by the search, replace and transaction tool tests.
/// </summary>
internal sealed class McpToolFixture : IAsyncDisposable, IDisposable
{
    private readonly TempWorkspace _temp;
    private readonly GerrisEngine _engine;
    private readonly McpSession _session;
    private readonly McpClient _client;
    private readonly McpProfile _profile;
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));
    private readonly List<(McpSession Session, McpClient Client)> _extra = [];

    private McpToolFixture(TempWorkspace temp, GerrisEngine engine, McpSession session, McpClient client, McpProfile profile, string workspaceId)
    {
        _temp = temp;
        _engine = engine;
        _session = session;
        _client = client;
        _profile = profile;
        WorkspaceId = workspaceId;
    }

    /// <summary>The workspace id from get_workspace, for tool arguments.</summary>
    public string WorkspaceId { get; }

    /// <summary>The session the fixture's client is connected to.</summary>
    public McpSession Session => _session;

    /// <summary>The engine whose open workspace the tools act on; tests read document text through it.</summary>
    public GerrisEngine Engine => _engine;

    /// <summary>Starts a fixture whose workspace holds <paramref name="files"/> and whose session has <paramref name="profile"/>.</summary>
    public static async Task<McpToolFixture> StartAsync(McpProfile profile, params (string Path, string Text)[] files)
    {
        var temp = TempWorkspace.Create();
        foreach (var (path, text) in files)
        {
            temp.WriteText(path, text);
        }

        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, profile));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token);
        var workspaceId = Structured(workspace).GetProperty("workspaceId").GetString()!;
        return new McpToolFixture(temp, engine, session, client, profile, workspaceId);
    }

    /// <summary>Calls a tool with the given arguments and returns its result (errors included).</summary>
    public ValueTask<CallToolResult> CallAsync(string name, Dictionary<string, object?> arguments) =>
        _client.CallToolAsync(name, arguments, cancellationToken: _cts.Token);

    /// <summary>Calls a tool that takes only a workspace id plus the given arguments.</summary>
    public ValueTask<CallToolResult> CallAsync(string name, params (string Key, object? Value)[] arguments)
    {
        // Transaction-id tools take only transactionId (additionalProperties: false), so no workspaceId for them.
        var map = new Dictionary<string, object?>();
        if (!arguments.Any(a => a.Key == "transactionId"))
        {
            map["workspaceId"] = WorkspaceId;
        }
        foreach (var (key, value) in arguments)
        {
            map[key] = value;
        }

        return CallAsync(name, map);
    }

    /// <summary>
    /// Connects another session to the same engine (as a second client would). Its transactions are separate from this
    /// fixture's; the fixture disposes it.
    /// </summary>
    public async Task<McpClient> ConnectSecondSessionAsync()
    {
        var session = new McpSession(_engine, new McpSessionOptions(_temp.Root, _profile));
        var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), _cts.Token);
        _extra.Add((session, client));
        return client;
    }

    /// <summary>The current version of a document, read through search_document.</summary>
    public async Task<long> VersionOfAsync(string path)
    {
        var result = await CallAsync("search_document", ("path", path), ("pattern", " "));
        return Structured(result).GetProperty("version").GetInt64();
    }

    /// <summary>The text of a document as the desktop sees it (unsaved changes included).</summary>
    public string TextOf(string path)
    {
        var document = _engine.Workspaces.Current!.Documents.Open(path).Value.Document;
        return document.Snapshot.GetText(0, document.Snapshot.Length);
    }

    /// <summary>The structured content of a successful result.</summary>
    public static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");

    public async ValueTask DisposeAsync()
    {
        foreach (var (_, client) in _extra)
        {
            await client.DisposeAsync();
        }

        await _client.DisposeAsync();
        Dispose();
    }

    public void Dispose()
    {
        foreach (var (session, _) in _extra)
        {
            session.Dispose();
        }

        _session.Dispose();
        _engine.Dispose();
        _temp.Dispose();
        _cts.Dispose();
    }
}
