using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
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
public sealed record McpOperationStatus(string Id, McpOperationState State, CallToolResult? Result);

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
/// and then forgotten. A running operation is never evicted. At most <see cref="MaxOperations"/> are kept; starting
/// more is <c>limit_exceeded</c> until completed operations expire.
/// </para>
/// </remarks>
public sealed class McpOperations
{
    /// <summary>Most operations kept at once, running or completed.</summary>
    public const int MaxOperations = 256;

    private const int IdBytes = 16;

    private readonly TimeProvider _time;
    private readonly TimeSpan _completedRetention;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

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
    /// <returns><c>limit_exceeded</c> when <see cref="MaxOperations"/> operations are kept and none has expired.</returns>
    public OperationResult<string> Start(string owner, Func<CancellationToken, Task<CallToolResult>> work)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        ArgumentNullException.ThrowIfNull(work);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(IdBytes));
        var entry = new Entry(owner);
        lock (_gate)
        {
            Sweep();
            if (_entries.Count >= MaxOperations)
            {
                return OperationResult<string>.Failure(ErrorCodes.LimitExceeded, $"At most {MaxOperations} operations are kept; wait for running ones or for completed ones to expire.");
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
        lock (_gate)
        {
            Sweep();
            if (!TryFind(owner, id, out var entry))
            {
                return NotFound();
            }

            if (entry.State == McpOperationState.Running)
            {
                entry.Cancellation.Cancel();
            }

            return OperationResult.Success(Snapshot(id, entry));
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
            entry.Cancellation.Dispose();
        }

        entry.Done.SetResult();
    }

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

    private static McpOperationStatus Snapshot(string id, Entry entry) => new(id, entry.State, entry.Result);

    private sealed class Entry(string owner)
    {
        public string Owner { get; } = owner;

        public CancellationTokenSource Cancellation { get; } = new();

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public McpOperationState State { get; set; } = McpOperationState.Running;

        public CallToolResult? Result { get; set; }

        public DateTimeOffset CompletedAt { get; set; }
    }
}
