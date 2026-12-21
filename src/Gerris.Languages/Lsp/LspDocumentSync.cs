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
/// once with the current unsaved text, and <c>textDocument/didClose</c> once; nothing is sent when the server's
/// <c>textDocumentSync</c> provider does not ask for open/close.
/// </summary>
/// <remarks>
/// <see cref="Document.Changed"/> is raised under the document lock, so its handler only records the newest version
/// and queues work. Queued notifications are sent by one pump, in commit order.
/// </remarks>
internal sealed class LspDocumentSync
{
    private const string DidOpen = "textDocument/didOpen";
    private const string DidClose = "textDocument/didClose";

    private readonly LspClient _client;
    private readonly Document _document;
    private readonly string _uri;
    private readonly Action<OperationError>? _onFault;
    private readonly Channel<Outgoing> _outbox = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _gate = new();

    private SyncState _state = SyncState.New;
    private TextSync _sync;
    private (DocumentVersion Version, TextSnapshot Snapshot)? _mirror;
    private Task? _pump;

    /// <summary>Synchronizes <paramref name="document"/>, stored at <paramref name="path"/>, with <paramref name="client"/>.</summary>
    /// <param name="onFault">Receives a failure of a change notification, which has no caller to report it to.</param>
    public LspDocumentSync(LspClient client, Document document, AbsolutePath path, Action<OperationError>? onFault = null)
    {
        _client = client;
        _document = document;
        _uri = LspFileUri.ToUri(path).AbsoluteUri;
        _onFault = onFault;
    }

    /// <summary>
    /// Sends <c>didOpen</c> with the document's text as of now (or as of the newest change seen during the call).
    /// Fails when the client is not initialized, the server's <c>textDocumentSync</c> is invalid, or the document was already opened or closed.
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
        }

        // Subscribe before reading the current text, so no change is missed between the read and the open.
        _document.Changed += OnChanged;
        var current = _document.Current;

        var done = new TaskCompletionSource<OperationResult<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            var (version, snapshot) = _mirror is { } mirror && mirror.Version >= current.Version ? mirror : current;
            _state = SyncState.Open;
            if (_sync.OpenClose)
            {
                Enqueue(new Outgoing(Kind.Open, version.Value, languageId, snapshot.GetText(), cancellationToken, done));
            }
            else
            {
                done.SetResult(OperationResult<Unit>.Success(Unit.Value));
            }
        }

        return await done.Task.ConfigureAwait(false);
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
                Enqueue(new Outgoing(Kind.Close, 0, null, null, cancellationToken, done));
            }
            else
            {
                done.SetResult(OperationResult<Unit>.Success(Unit.Value));
            }

            _outbox.Writer.TryComplete();
        }

        _document.Changed -= OnChanged;
        return await done.Task.ConfigureAwait(false);
    }

    /// <summary>Runs under the document lock: records the newest version and nothing else.</summary>
    private void OnChanged(DocumentChange change)
    {
        lock (_gate)
        {
            if (_state == SyncState.Closed)
            {
                return;
            }

            // Reentrant: the document lock is held by this thread while the event is raised.
            _mirror = (change.NewVersion, _document.Snapshot);
        }
    }

    /// <summary>Requires <see cref="_gate"/>. Starts the pump on first use.</summary>
    private void Enqueue(Outgoing message)
    {
        _pump ??= Task.Run(PumpAsync);
        _outbox.Writer.TryWrite(message);
    }

    private async Task PumpAsync()
    {
        await foreach (var message in _outbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var result = message.Kind == Kind.Open
                ? await _client.NotifyAsync(DidOpen, OpenParameters(message), message.Cancellation).ConfigureAwait(false)
                : await _client.NotifyAsync(DidClose, CloseParameters(), message.Cancellation).ConfigureAwait(false);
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

    private JsonElement OpenParameters(Outgoing message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("textDocument");
            writer.WriteString("uri", _uri);
            writer.WriteString("languageId", message.LanguageId);
            writer.WriteNumber("version", message.Version);
            writer.WriteString("text", message.Text);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Parse(buffer);
    }

    private JsonElement CloseParameters()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("textDocument");
            writer.WriteString("uri", _uri);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Parse(buffer);
    }

    private static JsonElement Parse(ArrayBufferWriter<byte> buffer)
    {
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
    }

    /// <summary>The <c>TextDocumentSyncKind</c> values: 0 none, 1 full, 2 incremental.</summary>
    private enum SyncKind
    {
        None = 0,
        Full = 1,
        Incremental = 2,
    }

    private readonly record struct TextSync(SyncKind Kind, bool OpenClose, bool Save, bool IncludeText);

    private readonly record struct Outgoing(Kind Kind, long Version, string? LanguageId, string? Text, CancellationToken Cancellation, TaskCompletionSource<OperationResult<Unit>>? Done);
}
