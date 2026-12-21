using Gerris.Core.Events;
using Gerris.Core.Results;

namespace Gerris.Mcp;

/// <summary>
/// Events read from a stream after a sequence cursor. Pass <see cref="NextCursor"/> to the next read.
/// <see cref="Lost"/> is true when events after the cursor were evicted before the reader saw them; the batch then
/// starts at <see cref="OldestRetained"/>. <see cref="TimedOut"/> is true only for a wait that ended with no events.
/// </summary>
public sealed record McpEventBatch<T>(
    IReadOnlyList<StreamedEvent<T>> Events,
    long NextCursor,
    bool Lost,
    long OldestRetained,
    long Latest,
    bool TimedOut);

/// <summary>
/// MCP access to an <see cref="EventStream{T}"/>, such as the engine's workspace events or a debug session's events.
/// Cursors are sequence numbers: the cursor 0 reads from the start, and a cursor is valid from 0 to the stream's
/// latest sequence.
/// </summary>
/// <remarks>
/// Waiting reuses <see cref="EventStream{T}.WaitAsync"/>, which checks for events and registers for the next publish
/// under one lock, so an event published after the caller's check is returned, never missed. The timeout runs on the
/// stream's <see cref="TimeProvider"/>.
/// </remarks>
public static class McpEvents
{
    /// <summary>Most events returned by one read.</summary>
    public const int MaxBatch = 500;

    /// <summary>Longest wait a caller may ask for.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);

    /// <summary>Events after <paramref name="afterSequence"/>, at most <paramref name="maxCount"/>, without waiting.</summary>
    /// <returns><c>invalid_argument</c> for a cursor outside [0, latest] or a count outside [1, <see cref="MaxBatch"/>].</returns>
    public static OperationResult<McpEventBatch<T>> Read<T>(EventStream<T> stream, long afterSequence, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (Validate(stream, afterSequence, maxCount) is { } rejection)
        {
            return OperationResult<McpEventBatch<T>>.Failure(rejection);
        }

        return OperationResult.Success(Batch(stream.Read(afterSequence, maxCount), timedOut: false));
    }

    /// <summary>
    /// Events after <paramref name="afterSequence"/>, waiting up to <paramref name="timeout"/> when there are none.
    /// A timeout is a successful batch with <see cref="McpEventBatch{T}.TimedOut"/> set. Cancelling
    /// <paramref name="cancellationToken"/> throws <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <returns><c>invalid_argument</c> for a timeout outside [0, <see cref="MaxWait"/>] or a bad cursor or count.</returns>
    public static async ValueTask<OperationResult<McpEventBatch<T>>> WaitAsync<T>(
        EventStream<T> stream,
        long afterSequence,
        int maxCount,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (timeout < TimeSpan.Zero || timeout > MaxWait)
        {
            return OperationResult<McpEventBatch<T>>.Failure(ErrorCodes.InvalidArgument, $"timeout must be between 0 and {MaxWait.TotalSeconds} seconds.");
        }

        if (Validate(stream, afterSequence, maxCount) is { } rejection)
        {
            return OperationResult<McpEventBatch<T>>.Failure(rejection);
        }

        var page = await stream.WaitAsync(afterSequence, maxCount, timeout, cancellationToken).ConfigureAwait(false);
        return OperationResult.Success(Batch(page, timedOut: page.Events.Count == 0 && !page.Gap));
    }

    private static OperationError? Validate<T>(EventStream<T> stream, long afterSequence, int maxCount)
    {
        if (maxCount is < 1 or > MaxBatch)
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"maxCount must be between 1 and {MaxBatch}.");
        }

        // Latest only grows, so a cursor valid now stays valid when the wait starts.
        var latest = stream.Latest;
        return afterSequence < 0 || afterSequence > latest
            ? new OperationError(ErrorCodes.InvalidArgument, $"The cursor {afterSequence} is outside [0, {latest}].")
            : null;
    }

    private static McpEventBatch<T> Batch<T>(EventPage<T> page, bool timedOut) =>
        new(page.Events, page.NextCursor, page.Gap, page.OldestRetained, page.Latest, timedOut);
}
