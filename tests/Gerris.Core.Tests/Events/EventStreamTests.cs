using Gerris.Core.Events;
using Microsoft.Extensions.Time.Testing;

namespace Gerris.Core.Tests.Events;

/// <summary>G-021: ordered delivery, bounded retention and explicit gap indication.</summary>
[TestClass]
public sealed class EventStreamTests
{
    [TestMethod]
    public void Read_AfterPublishes_ReturnsEventsInOrderWithConsecutiveSequences()
    {
        var stream = new EventStream<string>(capacity: 16);
        for (var i = 1; i <= 5; i++)
        {
            Assert.AreEqual(i, stream.Publish($"e{i}"));
        }

        var page = stream.Read(afterSequence: 0, maxCount: 100);

        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4, 5 }, page.Events.Select(e => e.Sequence).ToArray());
        CollectionAssert.AreEqual(new[] { "e1", "e2", "e3", "e4", "e5" }, page.Events.Select(e => e.Payload).ToArray());
        Assert.IsFalse(page.Gap);
        Assert.AreEqual(5, page.NextCursor);
    }

    [TestMethod]
    public void Read_InPagesUsingNextCursor_DeliversEveryEventExactlyOnce()
    {
        var stream = new EventStream<int>(capacity: 1000);
        for (var i = 0; i < 250; i++)
        {
            stream.Publish(i);
        }

        var received = new List<int>();
        long cursor = 0;
        EventPage<int> page;
        do
        {
            page = stream.Read(cursor, maxCount: 7);
            received.AddRange(page.Events.Select(e => e.Payload));
            cursor = page.NextCursor;
        }
        while (page.Events.Count > 0);

        CollectionAssert.AreEqual(Enumerable.Range(0, 250).ToList(), received);
    }

    [TestMethod]
    public void Publish_BeyondCapacity_RetainsNewestAndReportsGapToLateReader()
    {
        var stream = new EventStream<int>(capacity: 4);
        for (var i = 1; i <= 10; i++)
        {
            stream.Publish(i);
        }

        var late = stream.Read(afterSequence: 2, maxCount: 100);
        var current = stream.Read(afterSequence: 6, maxCount: 100);

        Assert.IsTrue(late.Gap, "Events 3..6 were evicted before the reader saw them.");
        CollectionAssert.AreEqual(new long[] { 7, 8, 9, 10 }, late.Events.Select(e => e.Sequence).ToArray());
        Assert.AreEqual(7, late.OldestRetained);
        Assert.IsFalse(current.Gap);
        Assert.HasCount(4, current.Events);
    }

    [TestMethod]
    [DataRow(-1L)]
    [DataRow(4L)]
    public void Read_CursorOutsideStream_IsRejected(long cursor)
    {
        var stream = new EventStream<int>(capacity: 8);
        stream.Publish(1);
        stream.Publish(2);
        stream.Publish(3);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => stream.Read(cursor, 10));
    }

    [TestMethod]
    public async Task WaitAsync_EventPublishedAfterWaitStarts_ReturnsThatEvent()
    {
        var stream = new EventStream<string>(capacity: 8);
        stream.Publish("seen");

        var waiting = stream.WaitAsync(afterSequence: 1, maxCount: 10, TimeSpan.FromMinutes(5), CancellationToken.None).AsTask();
        Assert.IsFalse(waiting.IsCompleted);
        stream.Publish("new");
        var page = await waiting;

        Assert.AreEqual("new", page.Events.Single().Payload);
        Assert.AreEqual(2, page.NextCursor);
    }

    [TestMethod]
    public async Task WaitAsync_NoEventBeforeTimeout_ReturnsEmptyPage()
    {
        var time = new FakeTimeProvider();
        var stream = new EventStream<string>(capacity: 8, time);

        var waiting = stream.WaitAsync(afterSequence: 0, maxCount: 10, TimeSpan.FromSeconds(30), CancellationToken.None).AsTask();
        Assert.IsFalse(waiting.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(31));
        var page = await waiting;

        Assert.IsEmpty(page.Events);
        Assert.IsFalse(page.Gap);
    }

    [TestMethod]
    public async Task WaitAsync_Cancelled_ThrowsOperationCanceled()
    {
        var stream = new EventStream<string>(capacity: 8);
        using var cts = new CancellationTokenSource();

        var waiting = stream.WaitAsync(0, 10, TimeSpan.FromMinutes(5), cts.Token).AsTask();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
    }

    [TestMethod]
    public async Task WaitAsync_ReaderFellBehindEviction_ReturnsImmediatelyWithGap()
    {
        var stream = new EventStream<int>(capacity: 2);
        for (var i = 0; i < 5; i++)
        {
            stream.Publish(i);
        }

        var page = await stream.WaitAsync(0, 10, TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.IsTrue(page.Gap);
        CollectionAssert.AreEqual(new long[] { 4, 5 }, page.Events.Select(e => e.Sequence).ToArray());
    }

    [TestMethod]
    public void Publish_ConcurrentPublishers_AssignUniqueOrderedSequences()
    {
        var stream = new EventStream<(int Thread, int Index)>(capacity: 10_000);

        Parallel.For(0, 8, thread =>
        {
            for (var i = 0; i < 1000; i++)
            {
                stream.Publish((thread, i));
            }
        });
        var page = stream.Read(0, 10_000);

        CollectionAssert.AreEqual(Enumerable.Range(1, 8000).Select(i => (long)i).ToList(), page.Events.Select(e => e.Sequence).ToList());
        foreach (var group in page.Events.GroupBy(e => e.Payload.Thread))
        {
            CollectionAssert.AreEqual(Enumerable.Range(0, 1000).ToList(), group.Select(e => e.Payload.Index).ToList(), "Per-publisher order must be preserved.");
        }
    }
}
