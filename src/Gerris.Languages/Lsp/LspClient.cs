using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;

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
    private readonly object _gate = new();
    private Phase _phase = Phase.Uninitialized;
    private LspServerCapabilities? _capabilities;

    /// <summary>Takes ownership of <paramref name="connection"/>. The caller must have called its <c>Start</c>.</summary>
    public LspClient(JsonRpcConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _connection = connection;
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
    /// <returns>The negotiated capabilities, or a failure. A failure leaves the session <c>Stopped</c>.</returns>
    public async Task<OperationResult<LspServerCapabilities>> InitializeAsync(WorkspaceRoot root, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        lock (_gate)
        {
            if (_phase != Phase.Uninitialized)
            {
                return OperationResult<LspServerCapabilities>.Failure(ErrorCodes.InvalidState, "The language server is already initialized.", new Dictionary<string, string> { ["reason"] = "already_initialized" });
            }

            _phase = Phase.Initializing;
        }

        var response = await _connection.RequestAsync("initialize", InitializeParams(root), timeout, cancellationToken).ConfigureAwait(false);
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

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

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

    private static JsonElement InitializeParams(WorkspaceRoot root)
    {
        var uri = LspFileUri.ToUri(root.Path).AbsoluteUri;
        var name = root.Path.Segments.Count > 0 ? root.Path.Segments[^1] : root.Path.Value;
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, JsonRpcMessage.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("processId", Environment.ProcessId);
            writer.WriteString("rootUri", uri);
            writer.WriteStartArray("workspaceFolders");
            writer.WriteStartObject();
            writer.WriteString("uri", uri);
            writer.WriteString("name", name);
            writer.WriteEndObject();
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
