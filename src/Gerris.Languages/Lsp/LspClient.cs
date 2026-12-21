using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Lsp.Features;

namespace Gerris.Languages.Lsp;

/// <summary>
/// The client side of an LSP session (LSP 3.17 "Initialization" and "Shutdown"), over one
/// <see cref="JsonRpcConnection"/> that this client owns and disposes.
/// <para>
/// The session moves through <c>Uninitialized</c> → <c>Initializing</c> → <c>Initialized</c> → <c>Stopping</c> →
/// <c>Stopped</c>. Requests and notifications are accepted only while <c>Initialized</c>, so no request reaches the
/// server before the <c>initialize</c> response and the <c>initialized</c> notification. A failed initialization
/// moves to <c>Stopped</c>.
/// </para>
/// </summary>
internal sealed class LspClient : IAsyncDisposable
{
    private readonly JsonRpcConnection _connection;

    /// <summary>Requests sent and not yet answered; zero means the client is idle.</summary>
    internal int PendingRequests => _connection.PendingRequests;
    private readonly object _gate = new();
    private Phase _phase = Phase.Uninitialized;
    private LspServerCapabilities? _capabilities;
    private WorkspaceRoot? _root;
    private JsonElement _settings = EmptyObject();
    private readonly LspFileWatchers _watchers = new();

    /// <summary>
    /// Opens the JSON-RPC connection over <paramref name="input"/> and <paramref name="output"/> and answers the server
    /// requests this client implements. The client owns the connection and disposes it.
    /// </summary>
    /// <param name="onNotification">Receives server notifications.</param>
    /// <param name="onClosed">Called once, with the reason, when the connection closes.</param>
    /// <param name="onFault">Receives the exception of a notification handler that threw; null skips the report.</param>
    /// <param name="time">Clock for request timeouts; null uses the system clock.</param>
    public LspClient(Stream input, Stream output, Action<JsonRpcNotification> onNotification, Action<OperationError> onClosed, Action<OperationError>? onFault = null, TimeProvider? time = null)
    {
        var handlers = new Dictionary<string, Func<JsonElement, OperationResult<JsonElement>>>
        {
            ["workspace/configuration"] = AnswerConfiguration,
            ["workspace/workspaceFolders"] = AnswerWorkspaceFolders,
            ["client/registerCapability"] = AnswerRegisterCapability,
            ["client/unregisterCapability"] = AnswerUnregisterCapability,
        };
        _connection = new JsonRpcConnection(input, output, onNotification, handlers, onClosed, onFault, time);
        _connection.Start();
    }

    /// <summary>The server's capabilities once initialized; null before then.</summary>
    public LspServerCapabilities? Capabilities
    {
        get
        {
            lock (_gate)
            {
                return _capabilities;
            }
        }
    }

    /// <summary>
    /// Sends <c>initialize</c> for <paramref name="root"/>, then <c>initialized</c>. Succeeds only when the server
    /// names a position encoding the client offered (or none, which means UTF-16).
    /// </summary>
    /// <param name="root">The workspace root, sent as <c>rootUri</c> and as the single workspace folder.</param>
    /// <param name="timeout">Largest wait for the <c>initialize</c> response; null waits for a response, cancellation or close.</param>
    /// <param name="cancellationToken">Ends the wait with <c>cancelled</c>.</param>
    /// <param name="initializationOptions">Sent as <c>initializationOptions</c> when not <c>default</c>; the server's own settings for its startup.</param>
    /// <returns>The negotiated capabilities, or a failure. A failure leaves the session <c>Stopped</c>.</returns>
    public async Task<OperationResult<LspServerCapabilities>> InitializeAsync(WorkspaceRoot root, TimeSpan? timeout = null, CancellationToken cancellationToken = default, JsonElement initializationOptions = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        lock (_gate)
        {
            if (_phase != Phase.Uninitialized)
            {
                return OperationResult<LspServerCapabilities>.Failure(ErrorCodes.InvalidState, "The language server is already initialized.", new Dictionary<string, string> { ["reason"] = "already_initialized" });
            }

            _phase = Phase.Initializing;
            _root = root;
        }

        var response = await _connection.RequestAsync("initialize", InitializeParams(root, initializationOptions), timeout, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return Fail<LspServerCapabilities>(response.Error!);
        }

        var capabilities = LspServerCapabilities.Parse(response.Value);
        if (!capabilities.IsSuccess)
        {
            return Fail<LspServerCapabilities>(capabilities.Error!);
        }

        var notified = await _connection.NotifyAsync("initialized", EmptyObject(), cancellationToken).ConfigureAwait(false);
        if (!notified.IsSuccess)
        {
            return Fail<LspServerCapabilities>(notified.Error!);
        }

        lock (_gate)
        {
            _capabilities = capabilities.Value;
            _phase = Phase.Initialized;
        }

        return capabilities;
    }

    /// <summary>
    /// Sends a request once the session is initialized. Fails with <c>invalid_state</c> (and writes nothing) before
    /// initialization or after shutdown.
    /// </summary>
    public async Task<OperationResult<JsonElement>> RequestAsync(string method, JsonElement parameters = default, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (NotReady(method) is { } error)
        {
            return OperationResult<JsonElement>.Failure(error);
        }

        return await _connection.RequestAsync(method, parameters, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a notification once the session is initialized; fails with <c>invalid_state</c> otherwise.</summary>
    public async Task<OperationResult<Unit>> NotifyAsync(string method, JsonElement parameters = default, CancellationToken cancellationToken = default)
    {
        if (NotReady(method) is { } error)
        {
            return OperationResult<Unit>.Failure(error);
        }

        return await _connection.NotifyAsync(method, parameters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends <c>shutdown</c>, then <c>exit</c>. <c>exit</c> is sent even when <c>shutdown</c> fails, so the server does
    /// not outlive the client. The session is <c>Stopped</c> afterwards.
    /// </summary>
    public async Task<OperationResult<Unit>> ShutdownAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_phase != Phase.Initialized)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "Only an initialized language server can be shut down.", new Dictionary<string, string> { ["reason"] = "not_initialized" });
            }

            _phase = Phase.Stopping;
        }

        var response = await _connection.RequestAsync("shutdown", default, timeout, cancellationToken).ConfigureAwait(false);
        // exit is sent even when shutdown was cancelled, so it waits on its own short bound rather than the caller's token.
        using var exitWait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        _ = await _connection.NotifyAsync("exit", default, exitWait.Token).ConfigureAwait(false);
        lock (_gate)
        {
            _phase = Phase.Stopped;
        }

        return response.IsSuccess ? OperationResult<Unit>.Success(Unit.Value) : OperationResult<Unit>.Failure(response.Error!);
    }

    /// <summary>
    /// Replaces the workspace settings that <c>workspace/configuration</c> answers from, and sends
    /// <c>workspace/didChangeConfiguration</c> with them. The settings are kept even when the notification fails
    /// (for example before initialization), so the next configuration request answers with them.
    /// </summary>
    /// <param name="settings">A JSON object; sections are looked up by dotted path.</param>
    public async Task<OperationResult<Unit>> NotifyConfigurationAsync(JsonElement settings, CancellationToken cancellationToken = default)
    {
        if (settings.ValueKind != JsonValueKind.Object)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, "Workspace settings must be a JSON object.");
        }

        var clone = settings.Clone();
        lock (_gate)
        {
            _settings = clone;
        }

        return await NotifyAsync("workspace/didChangeConfiguration", WrapProperty("settings", clone), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    /// <summary>Closes the connection without the shutdown handshake; pending requests fail with <paramref name="cause"/>.</summary>
    internal ValueTask CloseAsync(string cause) => _connection.CloseAsync(cause);

    /// <summary>Answers <c>workspace/configuration</c>: one value per requested section, null when the section is absent.</summary>
    private OperationResult<JsonElement> AnswerConfiguration(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return OperationResult<JsonElement>.Failure(ErrorCodes.InvalidArgument, "workspace/configuration needs an items array.");
        }

        var sections = new List<string?>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return OperationResult<JsonElement>.Failure(ErrorCodes.InvalidArgument, "Each workspace/configuration item must be an object.");
            }

            sections.Add(item.TryGetProperty("section", out var section) && section.ValueKind == JsonValueKind.String ? section.GetString() : null);
        }

        var buffer = new MemoryStream();
        lock (_gate)
        {
            using (var writer = new Utf8JsonWriter(buffer, JsonRpcMessage.WriterOptions))
            {
                writer.WriteStartArray();
                foreach (var section in sections)
                {
                    if (Section(_settings, section) is { } value)
                    {
                        value.WriteTo(writer);
                    }
                    else
                    {
                        writer.WriteNullValue();
                    }
                }

                writer.WriteEndArray();
            }
        }

        return OperationResult<JsonElement>.Success(ParseOwned(buffer));
    }

    /// <summary>
    /// Sends <c>workspace/didChangeWatchedFiles</c> for the changes that a registered watcher accepts. Sends nothing when
    /// no change matches, so an unregistered server receives no file events.
    /// </summary>
    public async Task<OperationResult<Unit>> NotifyWatchedFilesAsync(IReadOnlyList<WatchedFileChange> changes, CancellationToken cancellationToken = default)
    {
        var matched = _watchers.Matching(changes);
        if (matched.Count == 0)
        {
            return OperationResult<Unit>.Success(Unit.Value);
        }

        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, JsonRpcMessage.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("changes");
            foreach (var change in matched)
            {
                writer.WriteStartObject();
                writer.WriteString("uri", LspFileUri.ToUri(change.Path).AbsoluteUri);
                writer.WriteNumber("type", (int)change.Type);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return await NotifyAsync(LspFileWatchers.Method, document.RootElement.Clone(), cancellationToken).ConfigureAwait(false);
    }

    private OperationResult<JsonElement> AnswerRegisterCapability(JsonElement parameters) =>
        AnswerNull(_watchers.Register(parameters));

    private OperationResult<JsonElement> AnswerUnregisterCapability(JsonElement parameters) =>
        AnswerNull(_watchers.Unregister(parameters));

    /// <summary>Maps a registration outcome to the null result that client requests answer with.</summary>
    private static OperationResult<JsonElement> AnswerNull(OperationResult<Unit> outcome) =>
        outcome.IsSuccess ? OperationResult<JsonElement>.Success(default) : OperationResult<JsonElement>.Failure(outcome.Error!);

    /// <summary>Answers <c>workspace/workspaceFolders</c> with the single root folder; fails before initialization.</summary>
    private OperationResult<JsonElement> AnswerWorkspaceFolders(JsonElement _)
    {
        WorkspaceRoot root;
        lock (_gate)
        {
            if (_root is null)
            {
                return OperationResult<JsonElement>.Failure(ErrorCodes.InvalidState, "The workspace folders are not known before initialize.", new Dictionary<string, string> { ["reason"] = "not_initialized" });
            }

            root = _root;
        }

        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, JsonRpcMessage.WriterOptions))
        {
            writer.WriteStartArray();
            WriteFolder(writer, root);
            writer.WriteEndArray();
        }

        return OperationResult<JsonElement>.Success(ParseOwned(buffer));
    }

    private static JsonElement? Section(JsonElement settings, string? section)
    {
        if (string.IsNullOrEmpty(section))
        {
            return settings;
        }

        var current = settings;
        foreach (var key in section.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out var next))
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    private static void WriteFolder(Utf8JsonWriter writer, WorkspaceRoot root)
    {
        writer.WriteStartObject();
        writer.WriteString("uri", LspFileUri.ToUri(root.Path).AbsoluteUri);
        writer.WriteString("name", FolderName(root));
        writer.WriteEndObject();
    }

    private static string FolderName(WorkspaceRoot root) => root.Path.Segments.Count > 0 ? root.Path.Segments[^1] : root.Path.Value;

    private static JsonElement WrapProperty(string name, JsonElement value)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, JsonRpcMessage.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName(name);
            value.WriteTo(writer);
            writer.WriteEndObject();
        }

        return ParseOwned(buffer);
    }

    private static JsonElement ParseOwned(MemoryStream buffer)
    {
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private OperationError? NotReady(string method)
    {
        lock (_gate)
        {
            return _phase switch
            {
                Phase.Initialized => null,
                Phase.Uninitialized or Phase.Initializing => new OperationError(ErrorCodes.InvalidState, $"The language server is not initialized; '{method}' was not sent.", new Dictionary<string, string> { ["reason"] = "not_initialized", ["method"] = method }),
                _ => new OperationError(ErrorCodes.InvalidState, $"The language server has been shut down; '{method}' was not sent.", new Dictionary<string, string> { ["reason"] = "stopped", ["method"] = method }),
            };
        }
    }

    private OperationResult<T> Fail<T>(OperationError error)
    {
        lock (_gate)
        {
            _phase = Phase.Stopped;
        }

        return OperationResult<T>.Failure(error);
    }

    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}"u8.ToArray());
        return document.RootElement.Clone();
    }

    private static JsonElement InitializeParams(WorkspaceRoot root, JsonElement initializationOptions)
    {
        var uri = LspFileUri.ToUri(root.Path).AbsoluteUri;
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, JsonRpcMessage.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("processId", Environment.ProcessId);
            writer.WriteString("rootUri", uri);
            if (initializationOptions.ValueKind != JsonValueKind.Undefined)
            {
                writer.WritePropertyName("initializationOptions");
                initializationOptions.WriteTo(writer);
            }
            writer.WriteStartArray("workspaceFolders");
            WriteFolder(writer, root);
            writer.WriteEndArray();
            writer.WriteStartObject("capabilities");
            writer.WriteStartObject("general");
            writer.WriteStartArray("positionEncodings");
            writer.WriteStringValue("utf-8");
            writer.WriteStringValue("utf-16");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteStartObject("workspace");
            writer.WriteBoolean("workspaceFolders", true);
            writer.WriteBoolean("configuration", true);
            writer.WriteStartObject("didChangeConfiguration");
            writer.WriteBoolean("dynamicRegistration", false);
            writer.WriteEndObject();
            writer.WriteStartObject("didChangeWatchedFiles");
            writer.WriteBoolean("dynamicRegistration", true);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteStartObject("textDocument");
            LspFeatureCapabilities.WriteTextDocument(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private enum Phase
    {
        Uninitialized,
        Initializing,
        Initialized,
        Stopping,
        Stopped,
    }
}
