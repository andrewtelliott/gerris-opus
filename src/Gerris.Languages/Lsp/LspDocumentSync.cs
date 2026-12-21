using System.Buffers;
using System.Text.Json;
using System.Threading.Channels;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Languages.Lsp;

/// <summary>
/// Keeps one language-server document in step with a Gerris <see cref="Document"/>. Sends <c>textDocument/didOpen</c>
/// once with the current unsaved text, <c>textDocument/didChange</c> for each committed change, and
/// <c>textDocument/didClose</c> once. Nothing is sent for open/close when the server's <c>textDocumentSync</c>
/// provider does not ask for them, and nothing is sent for changes when its change kind is None.
/// </summary>
/// <remarks>
/// <see cref="Document.Changed"/> is raised under the document lock, so its handler only computes and queues work.
/// Queued notifications are sent by one pump, in commit order. Once queued, a notification is always sent: a caller's
/// cancellation only ends the caller's wait. When more than <see cref="MaxPendingChanges"/> changes or
/// <see cref="MaxPendingCharacters"/> characters are queued behind a slow server, the queued changes collapse into one
/// resynchronization of the newest text, so the queue stays bounded.
/// </remarks>
internal sealed class LspDocumentSync
{
    /// <summary>The number of changes that may be queued before they collapse into one resynchronization.</summary>
    internal const int MaxPendingChanges = 256;

    /// <summary>The number of characters that may be queued before the changes collapse into one resynchronization.</summary>
    internal const int MaxPendingCharacters = 1 << 20;

    private const string DidOpen = "textDocument/didOpen";
    private const string DidChange = "textDocument/didChange";
    private const string DidClose = "textDocument/didClose";
    private const string DidSave = "textDocument/didSave";

    private readonly LspClient _client;
    private readonly Document _document;
    private readonly string _uri;
    private readonly Action<OperationError>? _onFault;
    private readonly Channel<Outgoing> _outbox = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _gate = new();

    private SyncState _state = SyncState.New;
    private TextSync _sync;
    private string _languageId = string.Empty;
    private PositionEncoding _encoding = PositionEncoding.Utf16;
    private (DocumentVersion Version, TextSnapshot Snapshot)? _mirror;
    private Task? _pump;
    private int _pendingChanges;
    private long _pendingCharacters;

    /// <summary>Synchronizes <paramref name="document"/>, stored at <paramref name="path"/>, with <paramref name="client"/>.</summary>
    /// <param name="onFault">Receives a failure of a change notification, which has no caller to report it to.</param>
    public LspDocumentSync(LspClient client, Document document, AbsolutePath path, Action<OperationError>? onFault = null)
    {
        _client = client;
        _document = document;
        _uri = LspFileUri.ToUri(path).AbsoluteUri;
        _onFault = onFault;
    }

    /// <summary>The changes queued and not yet sent. Bounded by <see cref="MaxPendingChanges"/> plus one in flight.</summary>
    internal int PendingChanges
    {
        get
        {
            lock (_gate)
            {
                return _pendingChanges;
            }
        }
    }

    /// <summary>
    /// Sends <c>didOpen</c> with the document's text as of now (or as of the newest change seen during the call).
    /// Fails when the client is not initialized, the server's <c>textDocumentSync</c> is invalid, or the document was already opened or closed.
    /// A cancelled <paramref name="cancellationToken"/> stops the wait only; the open is still sent.
    /// </summary>
    public async Task<OperationResult<Unit>> OpenAsync(string languageId, CancellationToken cancellationToken = default)
    {
        var capabilities = _client.Capabilities;
        if (capabilities is null)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The language server is not initialized.", new Dictionary<string, string> { ["reason"] = "not_initialized" });
        }

        var sync = ParseSync(capabilities.Provider("textDocumentSync"));
        if (!sync.IsSuccess)
        {
            return OperationResult<Unit>.Failure(sync.Error!);
        }

        lock (_gate)
        {
            if (_state != SyncState.New)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The document is already opened or closed.", new Dictionary<string, string> { ["reason"] = _state == SyncState.Closed ? "closed" : "already_opened" });
            }

            _state = SyncState.Opening;
            _sync = sync.Value;
            _languageId = languageId;
            _encoding = capabilities.PositionEncoding;
        }

        // Subscribe before reading the current text, so no change is missed between the read and the open.
        _document.Changed += OnChanged;
        var current = _document.Current;

        var done = new TaskCompletionSource<OperationResult<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            var (version, snapshot) = _mirror is { } mirror && mirror.Version >= current.Version ? mirror : current;
            _mirror = (version, snapshot);
            _state = SyncState.Open;
            if (_sync.OpenClose)
            {
                Enqueue(new Outgoing(Kind.Open, version.Value, languageId, snapshot.GetText(), null, done));
            }
            else
            {
                done.SetResult(OperationResult<Unit>.Success(Unit.Value));
            }
        }

        return await AwaitCaller(done, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends <c>textDocument/didSave</c> for a save point. The text is the saved text, included only when the server asked
    /// for <c>includeText</c>. Nothing is sent when the server did not offer save notifications. Fails when the document is
    /// not open. The caller marks the save point saved with <see cref="Document.MarkSaved"/> separately.
    /// </summary>
    public async Task<OperationResult<Unit>> NotifySavedAsync(SavePoint savePoint, CancellationToken cancellationToken = default)
    {
        var done = new TaskCompletionSource<OperationResult<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_state != SyncState.Open)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The document is not open.", new Dictionary<string, string> { ["reason"] = _state == SyncState.Closed ? "closed" : "not_open" });
            }

            if (!_sync.Save)
            {
                done.SetResult(OperationResult<Unit>.Success(Unit.Value));
            }
            else
            {
                var text = _sync.IncludeText ? savePoint.Snapshot.GetText() : null;
                Enqueue(new Outgoing(Kind.Save, savePoint.Version.Value, null, text, null, done));
            }
        }

        return await AwaitCaller(done, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends <c>didClose</c> once and stops synchronizing. Fails when the document is not open.</summary>
    public async Task<OperationResult<Unit>> CloseAsync(CancellationToken cancellationToken = default)
    {
        var done = new TaskCompletionSource<OperationResult<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_state != SyncState.Open)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The document is not open.", new Dictionary<string, string> { ["reason"] = _state == SyncState.Closed ? "closed" : "not_open" });
            }

            _state = SyncState.Closed;
            if (_sync.OpenClose)
            {
                Enqueue(new Outgoing(Kind.Close, 0, null, null, null, done));
            }
            else
            {
                done.SetResult(OperationResult<Unit>.Success(Unit.Value));
            }

            _outbox.Writer.TryComplete();
        }

        _document.Changed -= OnChanged;
        return await AwaitCaller(done, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The position encoding negotiated at open; UTF-16 until the document is opened.</summary>
    internal PositionEncoding Encoding
    {
        get
        {
            lock (_gate)
            {
                return _encoding;
            }
        }
    }

    /// <summary>The newest version this sync has sent or queued; null before the document is opened.</summary>
    internal DocumentVersion? SeenVersion
    {
        get
        {
            lock (_gate)
            {
                return _mirror?.Version;
            }
        }
    }

    /// <summary>
    /// Stops synchronizing without sending <c>didClose</c>, for a client that is gone (a crashed server being replaced).
    /// Queued messages are still written; the client's failed write reports them to nobody.
    /// </summary>
    internal void Detach()
    {
        lock (_gate)
        {
            if (_state == SyncState.Closed)
            {
                return;
            }

            _state = SyncState.Closed;
            _outbox.Writer.TryComplete();
        }

        _document.Changed -= OnChanged;
    }

    /// <summary>
    /// Runs under the document lock. Records the newest version and, once open, queues a <c>didChange</c> in the
    /// negotiated kind. Positions are computed from the previous snapshot, which the edits are expressed against.
    /// </summary>
    private void OnChanged(DocumentChange change)
    {
        lock (_gate)
        {
            if (_state == SyncState.Closed)
            {
                return;
            }

            // Reentrant: the document lock is held by this thread while the event is raised.
            (DocumentVersion Version, TextSnapshot Snapshot) next = (change.NewVersion, _document.Snapshot);
            var previous = _mirror;
            _mirror = next;
            if (_state != SyncState.Open || !_sync.OpenClose || _sync.Change == SyncKind.None || change.Edits.Count == 0)
            {
                return;
            }

            if (_sync.Change == SyncKind.Full)
            {
                Enqueue(new Outgoing(Kind.Change, next.Version.Value, null, next.Snapshot.GetText(), null, null));
            }
            else if (IncrementalChanges(previous!.Value.Snapshot, change.Edits) is { } changes)
            {
                Enqueue(new Outgoing(Kind.Change, next.Version.Value, null, null, changes, null));
            }
            else
            {
                // A position that cannot be expressed in the negotiated encoding: resend the whole document.
                Enqueue(new Outgoing(Kind.Close, 0, null, null, null, null));
                Enqueue(new Outgoing(Kind.Open, next.Version.Value, _languageId, next.Snapshot.GetText(), null, null));
            }

            if (_pendingChanges > MaxPendingChanges || _pendingCharacters > MaxPendingCharacters)
            {
                Collapse();
            }
        }
    }

    /// <summary>
    /// Converts sorted, non-overlapping edits in <paramref name="previous"/> coordinates to LSP changes, last edit first,
    /// so each change's positions are still valid when the server applies them in sequence. Null when a position cannot be expressed.
    /// </summary>
    private List<ContentChange>? IncrementalChanges(TextSnapshot previous, IReadOnlyList<TextEdit> edits)
    {
        var changes = new List<ContentChange>(edits.Count);
        for (var i = edits.Count - 1; i >= 0; i--)
        {
            var range = edits[i].Range;
            var start = TextCoordinates.ToPosition(previous, range.Start, _encoding);
            var end = TextCoordinates.ToPosition(previous, range.End, _encoding);
            if (!start.IsSuccess || !end.IsSuccess)
            {
                return null;
            }

            changes.Add(new ContentChange(start.Value, end.Value, edits[i].NewText));
        }

        return changes;
    }

    /// <summary>Requires <see cref="_gate"/>. Queues a message and starts the pump on first use.</summary>
    private void Enqueue(Outgoing message)
    {
        _pump ??= Task.Run(PumpAsync);
        if (message.Kind == Kind.Change)
        {
            _pendingChanges++;
            _pendingCharacters += Characters(message);
        }

        _outbox.Writer.TryWrite(message);
    }

    /// <summary>
    /// Requires <see cref="_gate"/>. Replaces the queued changes with one resynchronization of the newest text, placed at
    /// the position of the last queued change so that messages queued after it (a save, a close) keep their order.
    /// Full sync sends one whole-text change; incremental sync sends a close and an open. Versions only increase.
    /// </summary>
    private void Collapse()
    {
        var drained = new List<Outgoing>();
        while (_outbox.Reader.TryRead(out var message))
        {
            drained.Add(message);
        }

        var last = drained.FindLastIndex(message => message.Kind == Kind.Change);
        var rebuilt = new List<Outgoing>(drained.Count + 2);
        for (var i = 0; i < drained.Count; i++)
        {
            var message = drained[i];
            if (message.Kind != Kind.Change)
            {
                rebuilt.Add(message);
                continue;
            }

            _pendingChanges--;
            _pendingCharacters -= Characters(message);
            if (i == last)
            {
                AddResynchronization(rebuilt);
            }
        }

        foreach (var message in rebuilt)
        {
            _outbox.Writer.TryWrite(message);
        }
    }

    /// <summary>Requires <see cref="_gate"/>. Adds the messages that resend the newest mirror to <paramref name="into"/>.</summary>
    private void AddResynchronization(List<Outgoing> into)
    {
        var (version, snapshot) = _mirror!.Value;
        var text = snapshot.GetText();
        if (_sync.Change == SyncKind.Full)
        {
            into.Add(new Outgoing(Kind.Change, version.Value, null, text, null, null));
            _pendingChanges++;
            _pendingCharacters += text.Length;
        }
        else
        {
            into.Add(new Outgoing(Kind.Close, 0, null, null, null, null));
            into.Add(new Outgoing(Kind.Open, version.Value, _languageId, text, null, null));
        }
    }

    private static long Characters(Outgoing message) =>
        message.Changes is { } changes ? changes.Sum(change => (long)change.Text.Length) : message.Text!.Length;

    /// <summary>
    /// Waits for the queued message's result. A cancelled wait returns <see cref="ErrorCodes.Cancelled"/>, but the message
    /// stays queued and is still sent, so the server's view keeps the order of the document's commits.
    /// </summary>
    private static async Task<OperationResult<Unit>> AwaitCaller(TaskCompletionSource<OperationResult<Unit>> done, CancellationToken cancellationToken)
    {
        try
        {
            return await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.Cancelled, "The wait was cancelled; the notification is still sent in order.");
        }
    }

    private async Task PumpAsync()
    {
        await foreach (var message in _outbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (message.Kind == Kind.Change)
            {
                lock (_gate)
                {
                    _pendingChanges--;
                    _pendingCharacters -= Characters(message);
                }
            }

            var (method, parameters) = message.Kind switch
            {
                Kind.Open => (DidOpen, OpenParameters(message)),
                Kind.Close => (DidClose, CloseParameters()),
                Kind.Save => (DidSave, SaveParameters(message)),
                _ => (DidChange, ChangeParameters(message)),
            };
            var result = await _client.NotifyAsync(method, parameters).ConfigureAwait(false);
            if (message.Done is { } done)
            {
                done.TrySetResult(result);
            }
            else if (!result.IsSuccess)
            {
                _onFault?.Invoke(result.Error!);
            }
        }
    }

    private JsonElement OpenParameters(Outgoing message) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("textDocument");
        writer.WriteString("uri", _uri);
        writer.WriteString("languageId", message.LanguageId);
        writer.WriteNumber("version", message.Version);
        writer.WriteString("text", message.Text);
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    private JsonElement SaveParameters(Outgoing message) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("textDocument");
        writer.WriteString("uri", _uri);
        writer.WriteEndObject();
        if (message.Text is { } text)
        {
            writer.WriteString("text", text);
        }

        writer.WriteEndObject();
    });

    private JsonElement CloseParameters() => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("textDocument");
        writer.WriteString("uri", _uri);
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    private JsonElement ChangeParameters(Outgoing message) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("textDocument");
        writer.WriteString("uri", _uri);
        writer.WriteNumber("version", message.Version);
        writer.WriteEndObject();
        writer.WriteStartArray("contentChanges");
        if (message.Changes is { } changes)
        {
            foreach (var change in changes)
            {
                writer.WriteStartObject();
                writer.WriteStartObject("range");
                WritePosition(writer, "start", change.Start);
                WritePosition(writer, "end", change.End);
                writer.WriteEndObject();
                writer.WriteString("text", change.Text);
                writer.WriteEndObject();
            }
        }
        else
        {
            writer.WriteStartObject();
            writer.WriteString("text", message.Text);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    });

    private static void WritePosition(Utf8JsonWriter writer, string name, LinePosition position)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("line", position.Line);
        writer.WriteNumber("character", position.Character);
        writer.WriteEndObject();
    }

    private static JsonElement Build(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Reads <c>textDocumentSync</c>: a number is the change kind (open/close sent unless it is None); an object
    /// names each part, with missing parts defaulting to off. Anything else is a protocol violation.
    /// </summary>
    private static OperationResult<TextSync> ParseSync(JsonElement provider)
    {
        if (provider.ValueKind == JsonValueKind.Undefined)
        {
            return OperationResult<TextSync>.Success(new TextSync(SyncKind.None, false, false, false));
        }

        if (provider.ValueKind == JsonValueKind.Number)
        {
            var numberKind = ReadKind(provider);
            return numberKind is { } kind
                ? OperationResult<TextSync>.Success(new TextSync(kind, kind != SyncKind.None, false, false))
                : InvalidSync();
        }

        if (provider.ValueKind != JsonValueKind.Object)
        {
            return InvalidSync();
        }

        var openClose = provider.TryGetProperty("openClose", out var openCloseValue) && openCloseValue.ValueKind == JsonValueKind.True;
        var changeKind = provider.TryGetProperty("change", out var changeValue) ? ReadKind(changeValue) : SyncKind.None;
        if (changeKind is not { } change)
        {
            return InvalidSync();
        }

        var save = provider.TryGetProperty("save", out var saveValue) && saveValue.ValueKind is JsonValueKind.True or JsonValueKind.Object;
        var includeText = saveValue.ValueKind == JsonValueKind.Object
            && saveValue.TryGetProperty("includeText", out var includeTextValue)
            && includeTextValue.ValueKind == JsonValueKind.True;
        return OperationResult<TextSync>.Success(new TextSync(change, openClose, save, includeText));
    }

    private static SyncKind? ReadKind(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is >= 0 and <= 2
            ? (SyncKind)number
            : null;

    private static OperationResult<TextSync> InvalidSync() =>
        OperationResult<TextSync>.Failure(ErrorCodes.ProviderFailure, "The language server's textDocumentSync provider is not valid.", new Dictionary<string, string> { ["reason"] = "invalid_text_document_sync" });

    private enum SyncState
    {
        New,
        Opening,
        Open,
        Closed,
    }

    private enum Kind
    {
        Open,
        Close,
        Save,
        Change,
    }

    /// <summary>The <c>TextDocumentSyncKind</c> values: 0 none, 1 full, 2 incremental.</summary>
    private enum SyncKind
    {
        None = 0,
        Full = 1,
        Incremental = 2,
    }

    private readonly record struct TextSync(SyncKind Change, bool OpenClose, bool Save, bool IncludeText);

    private readonly record struct ContentChange(LinePosition Start, LinePosition End, string Text);

    /// <summary>A queued notification. <see cref="Changes"/> is set for incremental changes; <see cref="Text"/> for full ones and opens.</summary>
    private readonly record struct Outgoing(Kind Kind, long Version, string? LanguageId, string? Text, List<ContentChange>? Changes, TaskCompletionSource<OperationResult<Unit>>? Done);
}
