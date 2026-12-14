namespace Gerris.Core.Events;

/// <summary>One retained event with its stream-unique, strictly increasing sequence number (first event is 1).</summary>
public sealed record StreamedEvent<T>(long Sequence, DateTimeOffset Timestamp, T Payload);

/// <summary>
/// Result of reading after a cursor. <see cref="Gap"/> is true when events the reader had not seen were evicted
/// before it read them, so it knows its picture is incomplete. <see cref="NextCursor"/> continues the read.
/// </summary>
public sealed record EventPage<T>(IReadOnlyList<StreamedEvent<T>> Events, bool Gap, long OldestRetained, long Latest, long NextCursor);

/// <summary>
/// Bounded, ordered event stream (workspace, debugger, …). Retains the newest <c>capacity</c> events, never blocks
/// publishers, and lets readers poll by cursor or wait for the next event with timeout and cancellation.
/// </summary>
public sealed class EventStream<T>
{
    private readonly StreamedEvent<T>?[] _ring;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private long _latest;
    private TaskCompletionSource _published = NewSignal();

    public EventStream(int capacity, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _ring = new StreamedEvent<T>?[capacity];
        _time = time ?? TimeProvider.System;
    }

    public int Capacity => _ring.Length;

    public long Latest
    {
        get
        {
            lock (_gate)
            {
                return _latest;
            }
        }
    }

    public long Publish(T payload)
    {
        TaskCompletionSource signal;
        long sequence;
        lock (_gate)
        {
            sequence = ++_latest;
            _ring[(int)(sequence % _ring.Length)] = new StreamedEvent<T>(sequence, _time.GetUtcNow(), payload);
            signal = _published;
            _published = NewSignal();
        }

        signal.SetResult();
        return sequence;
    }

    /// <summary>Events with sequence &gt; <paramref name="afterSequence"/>, oldest first, at most <paramref name="maxCount"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The cursor is negative or ahead of the stream.</exception>
    public EventPage<T> Read(long afterSequence, int maxCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        lock (_gate)
        {
            return ReadLocked(afterSequence, maxCount);
        }
    }

    /// <summary>
    /// Like <see cref="Read"/>, but when nothing is newer than the cursor waits until an event is published or
    /// <paramref name="timeout"/> elapses (then returns an empty page).
    /// </summary>
    public async ValueTask<EventPage<T>> WaitAsync(long afterSequence, int maxCount, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        using var timeoutSource = new CancellationTokenSource(timeout, _time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                var page = ReadLocked(afterSequence, maxCount);
                if (page.Events.Count > 0 || page.Gap)
                {
                    return page;
                }

                signal = _published.Task;
            }

            var completed = await Task.WhenAny(signal, Task.Delay(Timeout.InfiniteTimeSpan, stop.Token)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (completed != signal)
            {
                return Read(afterSequence, maxCount);
            }
        }
    }

    private EventPage<T> ReadLocked(long afterSequence, int maxCount)
    {
        if (afterSequence < 0 || afterSequence > _latest)
        {
            throw new ArgumentOutOfRangeException(nameof(afterSequence), $"Cursor {afterSequence} is outside [0, {_latest}].");
        }

        var oldest = Math.Max(1, _latest - _ring.Length + 1);
        var first = Math.Max(afterSequence + 1, oldest);
        var gap = afterSequence + 1 < oldest;
        var count = (int)Math.Min(maxCount, Math.Max(0, _latest - first + 1));
        var events = new StreamedEvent<T>[count];
        for (var i = 0; i < count; i++)
        {
            events[i] = _ring[(int)((first + i) % _ring.Length)]!;
        }

        var next = count > 0 ? events[^1].Sequence : Math.Max(afterSequence, first - 1);
        return new EventPage<T>(events, gap, _latest == 0 ? 0 : oldest, _latest, next);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
