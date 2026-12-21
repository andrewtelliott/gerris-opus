using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp.Results;
using Gerris.Languages.Providers;

namespace Gerris.Languages.Lsp;

/// <summary>
/// How one language server is started for a workspace (G-133). The command, arguments and environment come from the
/// language definition; <see cref="InitializationOptions"/> is the server's <c>initializationOptions</c>, sent verbatim when
/// set. Nothing here names a language: the definition supplies every value.
/// </summary>
/// <param name="Command">The server command, with its arguments and environment.</param>
/// <param name="Origin">Where the definition came from; decides whether the command may run in an untrusted workspace.</param>
/// <param name="InitializationOptions">The <c>initializationOptions</c> object; <c>default</c> sends none.</param>
public sealed record LanguageServerAdapter(ProviderCommand Command, DefinitionOrigin Origin, JsonElement InitializationOptions = default);

/// <summary>
/// One language server for one workspace and one language, shared by every open document of that language (G-130).
/// <list type="bullet">
/// <item><b>Start on use.</b> <see cref="ReadyAsync"/> starts and initializes the server when it is not running, then
/// opens the document (or, when the document changed identity, closes the old one first).</item>
/// <item><b>Failure.</b> An exit nobody asked for clears the running state, records <see cref="Failure"/>, and detaches
/// every document from the dead server. Requests in flight fail with the connection's close reason.</item>
/// <item><b>Restart.</b> The next <see cref="ReadyAsync"/> starts the server again, which is subject to the host's crash-loop
/// refusal, and reopens every document the session still tracks with its current text.</item>
/// <item><b>Diagnostics.</b> Published diagnostics are stored per document, stale versions are dropped, and closing a
/// document clears them. Restart and close are the only ways a document's diagnostics leave.</item>
/// </list>
/// Calls are serialized: one at a time, so a start is never raced by another start or close.
/// </summary>
public sealed class LanguageServerSession : IAsyncDisposable
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly WorkspaceRoot _root;
    private readonly string _languageId;
    private readonly JsonElement _initializationOptions;
    private readonly Func<CancellationToken, Task<OperationResult<ServerConnection>>> _start;
    private readonly Func<Task<OperationResult<Unit>>> _reset;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Tracked> _documents = new(StringComparer.Ordinal);
    private readonly LspDiagnosticsStore _diagnostics = new();
    private Running? _running;
    private OperationError? _failure;
    private (ServerConnection Connection, OperationError Error)? _closed;

    /// <summary>The connection this session is shutting down: its close is expected and its teardown retires it.</summary>
    private ServerConnection? _retiring;
    private readonly TimeProvider _time;
    private DateTimeOffset _lastActivity;
    private bool _disposed;

    /// <summary>Starts the server named by <paramref name="adapter"/> through <paramref name="host"/> for <paramref name="workspace"/>.</summary>
    /// <param name="host">Owns the server process; the session takes a lease on it for as long as the server runs.</param>
    /// <param name="languageId">The LSP <c>languageId</c> sent with each <c>didOpen</c>.</param>
    /// <param name="adapter">The server's command and initialization options.</param>
    /// <param name="workspace">The workspace the server serves, and whether it is trusted.</param>
    /// <param name="time">The clock for idle timing; null uses the system clock.</param>
    public LanguageServerSession(LanguageServerHost host, string languageId, LanguageServerAdapter adapter, ProviderWorkspace workspace, TimeProvider? time = null)
        : this(workspace.Root, languageId, adapter.InitializationOptions, HostStart(host, adapter, workspace), time, () => host.RestartAsync(adapter.Command, adapter.Origin, workspace))
    {
    }

    internal LanguageServerSession(
        WorkspaceRoot root,
        string languageId,
        JsonElement initializationOptions,
        Func<CancellationToken, Task<OperationResult<ServerConnection>>> start,
        TimeProvider? time = null,
        Func<Task<OperationResult<Unit>>>? reset = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrEmpty(languageId);
        ArgumentNullException.ThrowIfNull(start);
        _root = root;
        _languageId = languageId;
        _initializationOptions = initializationOptions;
        _start = start;
        _reset = reset ?? (() => Task.FromResult(OperationResult.Success(Unit.Value)));
        _time = time ?? TimeProvider.System;
        _lastActivity = _time.GetUtcNow();
        _diagnostics.Changed += OnDiagnosticsChanged;
    }

    /// <summary>
    /// Raised when a document's published diagnostics change: a publish, or a clear on close, restart, an unrequested exit,
    /// or disposal. It runs on the thread that made the change, outside the session's lock. Read the result through
    /// <c>LanguageFeatures.DiagnosticEntriesOf</c>.
    /// </summary>
    public event Action<AbsolutePath>? DiagnosticsChanged;

    /// <summary>True while a server is running and initialized.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running is not null;
            }
        }
    }

    /// <summary>
    /// Why the server last stopped or failed to start; null while it runs or before it first starts. Cancelled starts do not
    /// set it.
    /// </summary>
    public OperationError? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failure;
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="document"/> (stored at <paramref name="path"/>) ready for requests: starts and initializes the
    /// server if it is not running, and opens the document. Fails with the host's refusal (<c>provider_unavailable</c>,
    /// <c>provider_failure</c> in a crash loop, <c>permission_denied</c> for an untrusted workspace), with the initialization
    /// error, or with <c>invalid_state</c> once the session is disposed.
    /// </summary>
    internal async Task<OperationResult<LspClient>> ReadyAsync(Document document, AbsolutePath path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var turn = await EnterAsync(cancellationToken).ConfigureAwait(false);
        if (!turn.IsSuccess)
        {
            return OperationResult<LspClient>.Failure(turn.Error);
        }

        try
        {
            var running = await EnsureRunningAsync(cancellationToken).ConfigureAwait(false);
            if (!running.IsSuccess)
            {
                return OperationResult<LspClient>.Failure(running.Error);
            }

            var client = running.Value.Client;
            var key = KeyOf(path);
            Tracked? tracked;
            lock (_gate)
            {
                _documents.TryGetValue(key, out tracked);
            }

            if (tracked is not null && ReferenceEquals(tracked.Document, document))
            {
                return OperationResult.Success(client);
            }

            if (tracked is not null)
            {
                // The path now names another document object: close the old one before opening the new one.
                lock (_gate)
                {
                    _documents.Remove(key);
                }

                var closed = await tracked.Sync.CloseAsync(cancellationToken).ConfigureAwait(false);
                if (!closed.IsSuccess)
                {
                    return OperationResult<LspClient>.Failure(closed.Error);
                }
            }

            var sync = new LspDocumentSync(client, document, path, error => OnSyncFault(running.Value.Connection, error));
            var opened = await sync.OpenAsync(_languageId, cancellationToken).ConfigureAwait(false);
            if (!opened.IsSuccess)
            {
                sync.Detach();
                return OperationResult<LspClient>.Failure(opened.Error);
            }

            lock (_gate)
            {
                _documents[key] = new Tracked(document, path, sync);
            }

            return OperationResult.Success(client);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Forwards a batch of workspace file events to the running server as <c>workspace/didChangeWatchedFiles</c>, filtered
    /// to the server's registered watchers. A session that is not running has nothing to tell, so it drops the batch and
    /// starts no server. A <see cref="FileChangeKind.Rescan"/> does not name the files that changed: the session re-reports
    /// <c>Changed</c> for each document it has open, and the server reads any other file itself. Renames send a deletion of
    /// the old path and a creation of the new one.
    /// </summary>
    public async Task<OperationResult<Unit>> NotifyFilesChangedAsync(WorkspaceRoot root, IReadOnlyList<FileChange> batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(batch);
        var turn = await EnterAsync(cancellationToken).ConfigureAwait(false);
        if (!turn.IsSuccess)
        {
            return OperationResult<Unit>.Failure(turn.Error);
        }

        try
        {
            LspClient? client;
            lock (_gate)
            {
                client = _running?.Client;
            }

            if (client is null)
            {
                return OperationResult.Success(Unit.Value);
            }

            List<WatchedFileChange> changes = [];
            foreach (var change in batch)
            {
                switch (change.Kind)
                {
                    case FileChangeKind.Created:
                        changes.Add(new WatchedFileChange(root.Path.Append(change.Path), LspFileChangeType.Created));
                        break;
                    case FileChangeKind.Changed:
                        changes.Add(new WatchedFileChange(root.Path.Append(change.Path), LspFileChangeType.Changed));
                        break;
                    case FileChangeKind.Deleted:
                        changes.Add(new WatchedFileChange(root.Path.Append(change.Path), LspFileChangeType.Deleted));
                        break;
                    case FileChangeKind.Renamed:
                        if (change.OldPath is { } old)
                        {
                            changes.Add(new WatchedFileChange(root.Path.Append(old), LspFileChangeType.Deleted));
                        }

                        changes.Add(new WatchedFileChange(root.Path.Append(change.Path), LspFileChangeType.Created));
                        break;
                    case FileChangeKind.Rescan:
                        lock (_gate)
                        {
                            foreach (var tracked in _documents.Values)
                            {
                                changes.Add(new WatchedFileChange(tracked.Path, LspFileChangeType.Changed));
                            }
                        }

                        break;
                }
            }

            return await client.NotifyWatchedFilesAsync(changes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Sends <c>textDocument/didSave</c> for the open document at <paramref name="path"/> on a running server, with the text
    /// of <paramref name="savePoint"/> when the server asked for it. A server that is not running, or a document it does
    /// not track, has nothing to tell and succeeds.
    /// </summary>
    public async Task<OperationResult<Unit>> NotifySavedAsync(AbsolutePath path, SavePoint savePoint, CancellationToken cancellationToken = default)
    {
        var turn = await EnterAsync(cancellationToken).ConfigureAwait(false);
        if (!turn.IsSuccess)
        {
            return OperationResult<Unit>.Failure(turn.Error);
        }

        try
        {
            Tracked? tracked;
            lock (_gate)
            {
                if (_running is null || !_documents.TryGetValue(KeyOf(path), out tracked))
                {
                    return OperationResult.Success(Unit.Value);
                }
            }

            return await tracked.Sync.NotifySavedAsync(savePoint, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Closes the document at <paramref name="path"/> and clears its diagnostics. Sends <c>didClose</c> when the server runs;
    /// when it does not, there is nothing to tell and the document is simply forgotten. Fails with <c>invalid_state</c> when
    /// the document is not open.
    /// </summary>
    public async Task<OperationResult<Unit>> CloseDocumentAsync(AbsolutePath path, CancellationToken cancellationToken = default)
    {
        var turn = await EnterAsync(cancellationToken).ConfigureAwait(false);
        if (!turn.IsSuccess)
        {
            return OperationResult<Unit>.Failure(turn.Error);
        }

        try
        {
            Tracked? tracked;
            bool running;
            lock (_gate)
            {
                if (!_documents.Remove(KeyOf(path), out tracked))
                {
                    return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The document is not open.", new Dictionary<string, string> { ["reason"] = "not_open" });
                }

                running = _running is not null;
            }

            _diagnostics.Clear(new LspDocumentUri(LspFileUri.ToUri(path), path));
            if (!running)
            {
                tracked.Sync.Detach();
                return OperationResult.Success(Unit.Value);
            }

            return await tracked.Sync.CloseAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Shuts the server down when it has been idle for at least <paramref name="idle"/>: no request in flight, no unsaved
    /// change pending. The check and the shutdown run under the session's turn, so no request can start between them.
    /// Returns false when the server is not running, is busy, or has not been idle long enough. The next
    /// <see cref="ReadyAsync"/> starts it again and reopens every tracked document with its current text. An idle shutdown is
    /// not a failure and leaves <see cref="Failure"/> alone.
    /// </summary>
    public async Task<bool> TryIdleShutdownAsync(TimeSpan idle)
    {
        if (!_turn.Wait(0))
        {
            return false;
        }

        try
        {
            Running running;
            List<Tracked> documents;
            lock (_gate)
            {
                if (_disposed || _running is not { } current || _time.GetUtcNow() - _lastActivity < idle || current.Client.PendingRequests > 0)
                {
                    return false;
                }

                if (_documents.Values.Any(tracked => tracked.Sync.PendingChanges > 0))
                {
                    return false;
                }

                running = current;
                _running = null;
                _retiring = running.Connection;
                documents = _documents.Values.ToList();
            }

            await StopAsync(running, documents, restartCause: null).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Restarts the server now, keeping every open document. The running process is stopped, its pending requests fail with
    /// <c>cause=restarted</c>, the host forgets its crash history, and a fresh process starts and reopens each tracked document
    /// with its current text. A start error is returned as this call's failure. Trust is checked by the caller
    /// (<see cref="LanguageSessions"/>), not here.
    /// </summary>
    public async Task<OperationResult<Unit>> RestartAsync(CancellationToken cancellationToken = default)
    {
        var turn = await EnterAsync(cancellationToken).ConfigureAwait(false);
        if (!turn.IsSuccess)
        {
            return OperationResult<Unit>.Failure(turn.Error);
        }

        try
        {
            Running? running;
            List<Tracked> documents;
            lock (_gate)
            {
                if (_disposed)
                {
                    return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The language server session is closed.", new Dictionary<string, string> { ["reason"] = "disposed" });
                }

                running = _running;
                _running = null;
                documents = _documents.Values.ToList();
            }

            if (running is not null)
            {
                await StopAsync(running, documents, restartCause: "restarted").ConfigureAwait(false);
            }

            var reset = await _reset().ConfigureAwait(false);
            if (!reset.IsSuccess)
            {
                return Record<Unit>(reset.Error);
            }

            var started = await EnsureRunningAsync(cancellationToken).ConfigureAwait(false);
            return started.IsSuccess ? OperationResult.Success(Unit.Value) : OperationResult<Unit>.Failure(started.Error);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Ends a server the caller has already taken off the session (the caller holds the turn). Its documents are detached
    /// without <c>didClose</c>. With no <paramref name="restartCause"/> the server gets a graceful shutdown; a restart closes
    /// the connection at once, so pending requests fail with that cause.
    /// </summary>
    private async Task StopAsync(Running running, List<Tracked> documents, string? restartCause)
    {
        foreach (var tracked in documents)
        {
            tracked.Sync.Detach();
        }

        ClearDiagnostics(documents);

        if (restartCause is null)
        {
            await running.Client.ShutdownAsync(ShutdownTimeout).ConfigureAwait(false);
            await Teardown(running).ConfigureAwait(false);
            return;
        }

        await running.Client.CloseAsync(restartCause).ConfigureAwait(false);
        running.Connection.Retire();
    }

    /// <summary>The diagnostics the server last published for the document at <paramref name="path"/>; empty when none.</summary>
    internal IReadOnlyList<LspDiagnostic> DiagnosticsFor(AbsolutePath path) =>
        _diagnostics.For(new LspDocumentUri(LspFileUri.ToUri(path), path));

    /// <summary>The position encoding of the open document at <paramref name="path"/>; UTF-16 when it is not open.</summary>
    internal Gerris.Core.Text.PositionEncoding EncodingOf(AbsolutePath path)
    {
        lock (_gate)
        {
            return _documents.TryGetValue(KeyOf(path), out var tracked) ? tracked.Sync.Encoding : Gerris.Core.Text.PositionEncoding.Utf16;
        }
    }

    private void OnDiagnosticsChanged(LspDocumentUri uri)
    {
        if (uri.FilePath is { } path)
        {
            DiagnosticsChanged?.Invoke(path);
        }
    }

    private void ClearDiagnostics(IEnumerable<Tracked> documents)
    {
        foreach (var tracked in documents)
        {
            _diagnostics.Clear(new LspDocumentUri(LspFileUri.ToUri(tracked.Path), tracked.Path));
        }
    }

    /// <summary>Asks the server to shut down, then ends the connection. Documents are detached without <c>didClose</c>.</summary>
    public async ValueTask DisposeAsync()
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            List<Tracked> tracked;
            Running? running;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                running = _running;
                _running = null;
                _retiring = running?.Connection;
                tracked = _documents.Values.ToList();
                _documents.Clear();
            }

            foreach (var document in tracked)
            {
                document.Sync.Detach();
            }

            ClearDiagnostics(tracked);

            if (running is not null)
            {
                await running.Client.ShutdownAsync(ShutdownTimeout).ConfigureAwait(false);
                await running.Client.DisposeAsync().ConfigureAwait(false);
                running.Connection.Retire();
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Returns the running server, starting and initializing it and reopening the tracked documents when it is not running.</summary>
    /// <remarks>Caller holds the turn.</remarks>
    private async Task<OperationResult<Running>> EnsureRunningAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<Running>.Failure(ErrorCodes.InvalidState, "The language server session is closed.", new Dictionary<string, string> { ["reason"] = "disposed" });
            }

            if (_running is { } current)
            {
                return OperationResult.Success(current);
            }
        }

        var connected = await _start(cancellationToken).ConfigureAwait(false);
        if (!connected.IsSuccess)
        {
            return Record<Running>(connected.Error);
        }

        var connection = connected.Value;
        var client = new LspClient(
            connection.FromServer,
            connection.ToServer,
            notification => OnNotification(connection, notification),
            error => OnClosed(connection, error));
        var initialized = await client.InitializeAsync(_root, null, cancellationToken, _initializationOptions).ConfigureAwait(false);
        if (!initialized.IsSuccess)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            connection.Release();
            return Record<Running>(initialized.Error);
        }

        var running = new Running(connection, client);
        List<Tracked> documents = [];
        OperationError? closedError = null;
        lock (_gate)
        {
            // The server may have exited between initialization and here. Its close found nothing running, so check it now.
            if (_closed is { } closed && closed.Connection == connection)
            {
                closedError = closed.Error;
            }
            else
            {
                _running = running;
                _failure = null;
                documents = _documents.Values.ToList();
            }
        }

        if (closedError is not null)
        {
            await Teardown(running).ConfigureAwait(false);
            return Record<Running>(closedError);
        }

        var reopened = new List<(Tracked Tracked, LspDocumentSync Sync)>(documents.Count);
        foreach (var tracked in documents)
        {
            var sync = new LspDocumentSync(client, tracked.Document, tracked.Path, error => OnSyncFault(running.Connection, error));
            var opened = await sync.OpenAsync(_languageId, cancellationToken).ConfigureAwait(false);
            if (!opened.IsSuccess)
            {
                sync.Detach();
                foreach (var (_, earlier) in reopened)
                {
                    earlier.Detach();
                }

                await Teardown(running).ConfigureAwait(false);
                return Record<Running>(opened.Error);
            }

            reopened.Add((tracked, sync));
        }

        lock (_gate)
        {
            foreach (var (tracked, sync) in reopened)
            {
                tracked.Sync = sync;
            }
        }

        return OperationResult.Success(running);
    }

    /// <summary>
    /// Runs on the connection's reader when it closes. An exit nobody asked for clears the running state and detaches every
    /// document; a close of a server this session already replaced or disposed changes nothing.
    /// </summary>
    private void OnClosed(ServerConnection connection, OperationError error)
    {
        List<Tracked> tracked = [];
        bool retiring;
        lock (_gate)
        {
            _closed = (connection, error);
            retiring = _retiring == connection;
            if (_running?.Connection == connection)
            {
                _running = null;
                _failure = error;
                tracked = _documents.Values.ToList();
            }
        }

        foreach (var document in tracked)
        {
            document.Sync.Detach();
        }

        ClearDiagnostics(tracked);

        // A retiring connection is given back by its teardown, which retires it. Releasing it here first would
        // return a dying server to its host as a live one.
        if (!retiring)
        {
            connection.Release();
        }
    }

    /// <summary>
    /// Runs on a sync's pump when a change notification fails. The connection can no longer be trusted: the failure is
    /// recorded, the documents are detached, and the server is torn down, so the next use starts a new one. A fault from a
    /// connection this session no longer runs changes nothing.
    /// </summary>
    private void OnSyncFault(ServerConnection connection, OperationError error)
    {
        Running? running = null;
        List<Tracked> tracked = [];
        lock (_gate)
        {
            if (_running?.Connection == connection)
            {
                running = _running;
                _failure = error;
                tracked = _documents.Values.ToList();
            }
        }

        foreach (var document in tracked)
        {
            document.Sync.Detach();
        }

        if (running is not null)
        {
            _ = Teardown(running);
        }
    }

    private void OnNotification(ServerConnection connection, JsonRpcNotification notification)
    {
        if (notification.Method != "textDocument/publishDiagnostics")
        {
            return;
        }

        lock (_gate)
        {
            if (_running?.Connection != connection)
            {
                return;
            }
        }

        var published = DiagnosticResults.Normalize(notification.Params);
        if (!published.IsSuccess)
        {
            return;
        }

        long? current = null;
        lock (_gate)
        {
            if (_documents.TryGetValue(published.Value.Uri.Uri.AbsoluteUri, out var tracked))
            {
                current = tracked.Sync.SeenVersion?.Value;
            }
        }

        _diagnostics.Publish(published.Value, current);
    }

    private async Task Teardown(Running running)
    {
        lock (_gate)
        {
            if (_running == running)
            {
                _running = null;
            }
        }

        await running.Client.DisposeAsync().ConfigureAwait(false);
        running.Connection.Retire();
    }

    private OperationResult<T> Record<T>(OperationError error)
    {
        if (error.Code != ErrorCodes.Cancelled)
        {
            lock (_gate)
            {
                _failure = error;
            }
        }

        return OperationResult<T>.Failure(error);
    }

    private async Task<OperationResult<Unit>> EnterAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.Cancelled, "Waiting for the language server session was cancelled.");
        }

        lock (_gate)
        {
            _lastActivity = _time.GetUtcNow();
        }

        return OperationResult.Success(Unit.Value);
    }

    private static string KeyOf(AbsolutePath path) => LspFileUri.ToUri(path).AbsoluteUri;

    private static Func<CancellationToken, Task<OperationResult<ServerConnection>>> HostStart(LanguageServerHost host, LanguageServerAdapter adapter, ProviderWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(adapter);
        return async cancellationToken =>
        {
            var lease = await host.AcquireAsync(adapter.Command, adapter.Origin, workspace, cancellationToken).ConfigureAwait(false);
            if (!lease.IsSuccess)
            {
                return OperationResult<ServerConnection>.Failure(lease.Error);
            }

            var process = lease.Value.Process;
            return OperationResult.Success(new ServerConnection(process.StandardOutput, process.StandardInput, lease.Value.Dispose, lease.Value.Retire));
        };
    }

    /// <summary>The streams of one started server, and how to give the server back to its host.</summary>
    /// <param name="FromServer">Read by the client: the server's standard output.</param>
    /// <param name="ToServer">Written by the client: the server's standard input.</param>
    /// <param name="Release">Gives the server back; may be called more than once.</param>
    /// <param name="Retire">Gives the server back after its shutdown was requested: the host never hands it out again.</param>
    internal sealed record ServerConnection(Stream FromServer, Stream ToServer, Action Release, Action Retire);

    /// <summary>The server that is running: its connection and the client over it.</summary>
    private sealed record Running(ServerConnection Connection, LspClient Client);

    /// <summary>An open document: the text the session is responsible for and its synchronizer.</summary>
    private sealed class Tracked(Document document, AbsolutePath path, LspDocumentSync sync)
    {
        public Document Document { get; } = document;

        public AbsolutePath Path { get; } = path;

        public LspDocumentSync Sync { get; set; } = sync;
    }
}
