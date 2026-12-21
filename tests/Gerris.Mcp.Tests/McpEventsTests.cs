using Gerris.Core.Events;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using Microsoft.Extensions.Time.Testing;

namespace Gerris.Mcp.Tests;

[TestClass]
public sealed class McpEventsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public void Read_WorkspaceStream_ReturnsBoundedBatchesInOrder() => ReadsInOrder(new EventStream<EngineEvent>(8), Workspace);

    [TestMethod]
    public void Read_DebugStream_ReturnsBoundedBatchesInOrder() => ReadsInOrder(new EventStream<DebugStop>(8), Stop);

    [TestMethod]
    public void Read_WorkspaceCursorBeyondLatest_ReturnsInvalidArgument() => RejectsFutureCursor(new EventStream<EngineEvent>(8), Workspace);

    [TestMethod]
    public void Read_DebugCursorBeyondLatest_ReturnsInvalidArgument() => RejectsFutureCursor(new EventStream<DebugStop>(8), Stop);

    [TestMethod]
    public void Read_WorkspaceCursorEvicted_ReturnsLostMarker() => ReportsLost(new EventStream<EngineEvent>(2), Workspace);

    [TestMethod]
    public void Read_DebugCursorEvicted_ReturnsLostMarker() => ReportsLost(new EventStream<DebugStop>(2), Stop);

    [TestMethod]
    public async Task Wait_WorkspaceEventAlreadyPublished_ReturnsWithoutWaiting() =>
        await ReturnsAvailableEventImmediately(new EventStream<EngineEvent>(8), Workspace);

    [TestMethod]
    public async Task Wait_DebugEventAlreadyPublished_ReturnsWithoutWaiting() =>
        await ReturnsAvailableEventImmediately(new EventStream<DebugStop>(8), Stop);

    [TestMethod]
    public async Task Wait_WorkspaceNoEvents_TimesOutOnInjectedClock() =>
        await TimesOutOnInjectedClock(new FakeTimeProvider(), time => new EventStream<EngineEvent>(8, time));

    [TestMethod]
    public async Task Wait_DebugNoEvents_TimesOutOnInjectedClock() =>
        await TimesOutOnInjectedClock(new FakeTimeProvider(), time => new EventStream<DebugStop>(8, time));

    [TestMethod]
    public async Task Wait_WorkspaceEventPublishedWhileWaiting_ReturnsIt() =>
        await ReturnsEventPublishedWhileWaiting(new EventStream<EngineEvent>(8, new FakeTimeProvider()), Workspace);

    [TestMethod]
    public async Task Wait_DebugEventPublishedWhileWaiting_ReturnsIt() =>
        await ReturnsEventPublishedWhileWaiting(new EventStream<DebugStop>(8, new FakeTimeProvider()), Stop);

    [TestMethod]
    public async Task Wait_WorkspaceCancelled_ThrowsOperationCanceled() =>
        await CancellationPropagates(new EventStream<EngineEvent>(8, new FakeTimeProvider()));

    [TestMethod]
    public async Task Wait_DebugCancelled_ThrowsOperationCanceled() =>
        await CancellationPropagates(new EventStream<DebugStop>(8, new FakeTimeProvider()));

    [TestMethod]
    public async Task Wait_WorkspaceEvictedCursor_ReturnsLostMarkerWithoutWaiting() =>
        await LostMarkerWithoutWaiting(new EventStream<EngineEvent>(2, new FakeTimeProvider()), Workspace);

    [TestMethod]
    public async Task Wait_DebugEvictedCursor_ReturnsLostMarkerWithoutWaiting() =>
        await LostMarkerWithoutWaiting(new EventStream<DebugStop>(2, new FakeTimeProvider()), Stop);

    [TestMethod]
    public async Task Wait_TimeoutOutsideBounds_ReturnsInvalidArgument()
    {
        var stream = new EventStream<EngineEvent>(8, new FakeTimeProvider());

        var negative = await McpEvents.WaitAsync(stream, 0, 10, TimeSpan.FromSeconds(-1), CancellationToken.None);
        var tooLong = await McpEvents.WaitAsync(stream, 0, 10, McpEvents.MaxWait + TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.AreEqual(ErrorCodes.InvalidArgument, negative.Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, tooLong.Error!.Code);
    }

    [TestMethod]
    public void Read_CountOutsideBounds_ReturnsInvalidArgument()
    {
        var stream = new EventStream<EngineEvent>(8);

        var zero = McpEvents.Read(stream, 0, 0);
        var tooMany = McpEvents.Read(stream, 0, McpEvents.MaxBatch + 1);

        Assert.AreEqual(ErrorCodes.InvalidArgument, zero.Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, tooMany.Error!.Code);
    }

    private static void ReadsInOrder<T>(EventStream<T> stream, Func<int, T> make)
    {
        for (var i = 1; i <= 3; i++)
        {
            stream.Publish(make(i));
        }

        var first = McpEvents.Read(stream, 0, 2).Value;
        var second = McpEvents.Read(stream, first.NextCursor, 2).Value;

        Assert.AreEqual(2, first.Events.Count);
        Assert.AreEqual(2, first.NextCursor);
        Assert.IsFalse(first.Lost);
        Assert.AreEqual(3, second.Events.Single().Sequence);
        Assert.AreEqual(3, second.NextCursor);
    }

    private static void RejectsFutureCursor<T>(EventStream<T> stream, Func<int, T> make)
    {
        stream.Publish(make(1));

        var result = McpEvents.Read(stream, 2, 10);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    private static void ReportsLost<T>(EventStream<T> stream, Func<int, T> make)
    {
        for (var i = 1; i <= 5; i++)
        {
            stream.Publish(make(i));
        }

        var batch = McpEvents.Read(stream, 0, 10).Value;

        Assert.IsTrue(batch.Lost);
        Assert.AreEqual(4, batch.OldestRetained);
        CollectionAssert.AreEqual(new long[] { 4, 5 }, batch.Events.Select(e => e.Sequence).ToArray());
    }

    private static async Task ReturnsAvailableEventImmediately<T>(EventStream<T> stream, Func<int, T> make)
    {
        stream.Publish(make(1));

        var batch = await McpEvents.WaitAsync(stream, 0, 10, Timeout, CancellationToken.None);

        Assert.AreEqual(1, batch.Value.Events.Count);
        Assert.IsFalse(batch.Value.TimedOut);
    }

    private static async Task TimesOutOnInjectedClock<T>(FakeTimeProvider time, Func<FakeTimeProvider, EventStream<T>> create)
    {
        var stream = create(time);
        var waiting = McpEvents.WaitAsync(stream, 0, 10, Timeout, CancellationToken.None).AsTask();

        Assert.IsFalse(waiting.IsCompleted);
        time.Advance(Timeout);
        var batch = await waiting;

        Assert.IsTrue(batch.Value.TimedOut);
        Assert.AreEqual(0, batch.Value.Events.Count);
        Assert.AreEqual(0, batch.Value.NextCursor);
    }

    private static async Task ReturnsEventPublishedWhileWaiting<T>(EventStream<T> stream, Func<int, T> make)
    {
        var waiting = McpEvents.WaitAsync(stream, 0, 10, Timeout, CancellationToken.None).AsTask();

        Assert.IsFalse(waiting.IsCompleted);
        stream.Publish(make(1));
        var batch = await waiting;

        Assert.AreEqual(1, batch.Value.Events.Single().Sequence);
        Assert.IsFalse(batch.Value.TimedOut);
    }

    private static async Task CancellationPropagates<T>(EventStream<T> stream)
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = McpEvents.WaitAsync(stream, 0, 10, Timeout, cancellation.Token).AsTask();

        await cancellation.CancelAsync();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => waiting);
    }

    private static async Task LostMarkerWithoutWaiting<T>(EventStream<T> stream, Func<int, T> make)
    {
        for (var i = 1; i <= 3; i++)
        {
            stream.Publish(make(i));
        }

        var batch = await McpEvents.WaitAsync(stream, 0, 10, Timeout, CancellationToken.None);

        Assert.IsTrue(batch.Value.Lost);
        Assert.IsFalse(batch.Value.TimedOut);
        Assert.AreEqual(2, batch.Value.OldestRetained);
    }

    private static EngineEvent Workspace(int i) => new("workspace.changed", $"file-{i}");

    private static DebugStop Stop(int i) => new(i, i, "breakpoint", null, 1, true, false, null, []);
}
