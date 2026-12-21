using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Gerris.Core.Results;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Lifecycle of an MCP operation. It stays <see cref="Running"/> until the work ends.</summary>
public enum McpOperationState
{
    /// <summary>The work is executing; cancellation may have been requested.</summary>
    Running,

    /// <summary>The work returned; its result may itself be a tool error.</summary>
    Completed,

    /// <summary>The work threw; the result is a safe tool error.</summary>
    Failed,

    /// <summary>The work observed cancellation and ended without a result.</summary>
    Cancelled,
}

/// <summary>Snapshot of one operation at the moment it was read. <see cref="Result"/> is null unless the operation ended with one.</summary>
public sealed record McpOperationStatus(string Id, string Tool, McpOperationState State, CallToolResult? Result);

/// <summary>
/// Registry of long-running tool calls. <see cref="Start"/> runs the work in the background and returns an ID; the
/// owner polls, waits for or cancels it by that ID.
/// </summary>
/// <remarks>
/// <para>
/// IDs are 128 random bits. Each operation belongs to one owner key; for another owner, poll, wait and cancel return
/// the same <c>not_found</c> as for an unknown ID, so IDs of other owners are not observable.
/// </para>
/// <para>
/// A completed operation is kept for <c>completedRetention</c>, measured on the injected <see cref="TimeProvider"/>,
/// and then forgotten. A running operation is never evicted. At most <see cref="MaxOperations"/> are kept; when the
/// registry is full, the oldest completed operation is forgotten to make room. Only when every kept operation is
/// running is starting another <c>limit_exceeded</c>.
/// </para>
/// <para>
/// A result larger than <see cref="McpPaging.MaxPageBytes"/> of text is replaced by a <c>limit_exceeded</c> tool
/// error when the work ends, so retained memory per operation is bounded. Results are built with
/// <see cref="McpResults"/>, which writes the same JSON into the text block that the structured content carries.
/// </para>
/// <para>
/// <see cref="CancelOwner"/> cancels and forgets everything one owner holds; <see cref="Dispose"/> does the same for
    /// the whole registry, after which <see cref="Start"/> returns <c>invalid_state</c>.
/// </para>
/// </remarks>
public sealed class McpOperations : IDisposable
{
    /// <summary>Most operations kept at once, running or completed.</summary>
    public const int MaxOperations = 256;

    private const int IdBytes = 16;

    private readonly TimeProvider _time;
    private readonly TimeSpan _completedRetention;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <param name="time">The clock for retention. Tests inject a fake clock.</param>
    /// <param name="completedRetention">How long a completed operation remains readable; not negative.</param>
    public McpOperations(TimeProvider time, TimeSpan completedRetention)
    {
        ArgumentNullException.ThrowIfNull(time);
        if (completedRetention < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(completedRetention));
        }
        _time = time;
        _completedRetention = completedRetention;
    }

    /// <summary>
    /// Runs <paramref name="work"/> in the background and returns its ID. <paramref name="work"/> receives the
    /// operation's cancellation token; a throw ends the operation as <see cref="McpOperationState.Failed"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="tool"/> is the tool that started the work; <see cref="McpOperationStatus.Tool"/> reports it so a
    /// caller can check the tool's permission before it cancels or reads the operation.
    /// The result is bounded: text over <see cref="McpPaging.MaxPageBytes"/> ends the operation as a
    /// <c>limit_exceeded</c> tool error instead of retaining it.
    /// </remarks>
    /// <returns><c>limit_exceeded</c> when <see cref="MaxOperations"/> operations are running; <c>invalid_state</c> after <see cref="Dispose"/>.</returns>
    public OperationResult<string> Start(string owner, string tool, Func<CancellationToken, Task<CallToolResult>> work)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        ArgumentException.ThrowIfNullOrEmpty(tool);
        ArgumentNullException.ThrowIfNull(work);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(IdBytes));
        var entry = new Entry(owner, tool);
        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<string>.Failure(ErrorCodes.InvalidState, "The operations registry is disposed.");
            }

            Sweep();
            if (_entries.Count >= MaxOperations && !EvictOldestCompleted())
            {
                return OperationResult<string>.Failure(ErrorCodes.LimitExceeded, $"At most {MaxOperations} operations are running; wait for one to finish.");
            }

            _entries.Add(id, entry);
        }

        _ = Task.Run(() => RunAsync(entry, work));
        return OperationResult.Success(id);
    }

    /// <summary>Snapshot of an operation owned by <paramref name="owner"/>.</summary>
    public OperationResult<McpOperationStatus> Poll(string owner, string id)
    {
        lock (_gate)
        {
            Sweep();
            return TryFind(owner, id, out var entry)
                ? OperationResult.Success(Snapshot(id, entry))
                : NotFound();
        }
    }

    /// <summary>
    /// Requests cancellation of a running operation and returns its snapshot. The state stays
    /// <see cref="McpOperationState.Running"/> until the work observes the request and ends. Cancelling an ended
    /// operation changes nothing.
    /// </summary>
    public OperationResult<McpOperationStatus> Cancel(string owner, string id)
    {
        CancellationTokenSource? toCancel = null;
        McpOperationStatus snapshot;
        lock (_gate)
        {
            Sweep();
            if (!TryFind(owner, id, out var entry))
            {
                return NotFound();
            }

            if (entry.State == McpOperationState.Running)
            {
                toCancel = entry.Cancellation;
            }

            snapshot = Snapshot(id, entry);
        }

        // Outside the lock: cancellation callbacks run synchronously here and may call back into this registry.
        toCancel?.Cancel();
        return OperationResult.Success(snapshot);
    }

    /// <summary>
    /// Cancels every running operation of <paramref name="owner"/> and forgets all of its operations. A forgotten
    /// operation's ID is <c>not_found</c> from then on; its work still observes the cancellation.
    /// </summary>
    public void CancelOwner(string owner)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        List<CancellationTokenSource> running = [];
        lock (_gate)
        {
            foreach (var id in _entries.Where(pair => pair.Value.Owner == owner).Select(pair => pair.Key).ToArray())
            {
                var entry = _entries[id];
                if (entry.State == McpOperationState.Running)
                {
                    running.Add(entry.Cancellation);
                }

                _entries.Remove(id);
            }
        }

        foreach (var source in running)
        {
            source.Cancel();
        }
    }

    /// <summary>
    /// Cancels every running operation and forgets all of them. Waits already in progress still complete with the
    /// status the operation reaches. Starting afterwards throws.
    /// </summary>
    public void Dispose()
    {
        List<CancellationTokenSource> running = [];
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                if (entry.State == McpOperationState.Running)
                {
                    running.Add(entry.Cancellation);
                }
            }

            _entries.Clear();
        }

        foreach (var source in running)
        {
            source.Cancel();
        }
    }

    /// <summary>Waits until the operation ends, then returns its snapshot. Cancelling <paramref name="cancellationToken"/> throws <see cref="OperationCanceledException"/>.</summary>
    public async Task<OperationResult<McpOperationStatus>> WaitAsync(string owner, string id, CancellationToken cancellationToken)
    {
        Entry? entry;
        lock (_gate)
        {
            Sweep();
            if (!TryFind(owner, id, out entry))
            {
                return NotFound();
            }
        }

        await entry.Done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            return OperationResult.Success(Snapshot(id, entry));
        }
    }

    private async Task RunAsync(Entry entry, Func<CancellationToken, Task<CallToolResult>> work)
    {
        var state = McpOperationState.Completed;
        CallToolResult? result = null;
        try
        {
            result = await work(entry.Cancellation.Token).ConfigureAwait(false);
            if (result is not null && TextBytes(result) > McpPaging.MaxPageBytes)
            {
                result = McpResults.Failure(new OperationError(ErrorCodes.LimitExceeded, $"The result is larger than {McpPaging.MaxPageBytes} bytes; page it through a paged tool."));
            }
        }
        catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested)
        {
            state = McpOperationState.Cancelled;
        }
        catch (Exception exception)
        {
            state = McpOperationState.Failed;
            result = McpResults.FromException(exception);
        }

        lock (_gate)
        {
            entry.State = state;
            entry.Result = result;
            entry.CompletedAt = _time.GetUtcNow();
        }

        entry.Done.SetResult();
    }

    /// <summary>Forgets the oldest completed operation to make room at the cap. Called under the lock.</summary>
    private bool EvictOldestCompleted()
    {
        string? oldest = null;
        var oldestAt = DateTimeOffset.MaxValue;
        foreach (var (id, entry) in _entries)
        {
            if (entry.State != McpOperationState.Running && entry.CompletedAt < oldestAt)
            {
                oldest = id;
                oldestAt = entry.CompletedAt;
            }
        }

        if (oldest is null)
        {
            return false;
        }

        _entries.Remove(oldest);
        return true;
    }

    /// <summary>Text bytes of a result, as the client receives them.</summary>
    private static int TextBytes(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Sum(block => Encoding.UTF8.GetByteCount(block.Text));

    /// <summary>Forgets completed operations past their retention. Called under the lock.</summary>
    private void Sweep()
    {
        var now = _time.GetUtcNow();
        List<string>? expired = null;
        foreach (var (id, entry) in _entries)
        {
            if (entry.State != McpOperationState.Running && now - entry.CompletedAt >= _completedRetention)
            {
                (expired ??= []).Add(id);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var id in expired)
        {
            _entries.Remove(id);
        }
    }

    /// <summary>Looks up an operation the owner may see. Called under the lock.</summary>
    private bool TryFind(string owner, string id, [NotNullWhen(true)] out Entry? entry)
    {
        if (_entries.TryGetValue(id, out var found) && found.Owner == owner)
        {
            entry = found;
            return true;
        }

        entry = null;
        return false;
    }

    private static OperationResult<McpOperationStatus> NotFound() =>
        OperationResult<McpOperationStatus>.Failure(ErrorCodes.NotFound, "No operation with that ID exists for this caller.");

    private static McpOperationStatus Snapshot(string id, Entry entry) => new(id, entry.Tool, entry.State, entry.Result);

    private sealed class Entry(string owner, string tool)
    {
        public string Owner { get; } = owner;

        public string Tool { get; } = tool;

        /// <summary>
        /// Never disposed: cancellation is signalled outside the lock, so it can race the work's completion. The source
        /// holds no timer or wait handle, so the GC reclaims it.
        /// </summary>
        public CancellationTokenSource Cancellation { get; } = new();

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public McpOperationState State { get; set; } = McpOperationState.Running;

        public CallToolResult? Result { get; set; }

        public DateTimeOffset CompletedAt { get; set; }
    }
}
