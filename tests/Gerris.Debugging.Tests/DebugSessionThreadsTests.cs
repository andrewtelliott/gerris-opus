using Gerris.Core.Results;
using static Gerris.Debugging.Tests.ExecutionTesting;

namespace Gerris.Debugging.Tests;

[TestClass]
public sealed class DebugSessionThreadsTests
{
    [TestMethod]
    public async Task ThreadEvents_SameIdsInTwoSessions_OnlyUpdateTheAddressedSession()
    {
        var left = new FakeDebugAdapter();
        var right = new FakeDebugAdapter();
        await using var first = await StartedAsync(left);
        await using var second = await StartedAsync(right);
        await first.ListThreadsWithAsync(left, """[{"id":7,"name":"main"}]""");
        await second.ListThreadsWithAsync(right, """[{"id":7,"name":"other"}]""");

        await left.EventHandledAsync(first, "thread", """{"reason":"started","threadId":42}""");
        AssertThreads(first.Threads, new DebugThread(7, "main", false), new DebugThread(42, null, false));
        Assert.IsTrue(first.SelectThread(42).IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, second.SelectThread(42).Error!.Code);
        await left.EventHandledAsync(first, "stopped", """{"reason":"pause","threadId":7,"preserveFocusHint":true}""");
        Assert.AreEqual(42, first.SelectedThreadId);
        await left.EventHandledAsync(first, "thread", """{"reason":"exited","threadId":42}""");
        Assert.AreEqual(7, first.SelectedThreadId);
        AssertThreads(first.Threads, new DebugThread(7, "main", true));

        await left.EventHandledAsync(first, "thread", """{"reason":"exited","threadId":7}""");
        Assert.IsEmpty(first.Threads);
        Assert.IsNull(first.SelectedThreadId);
        Assert.AreEqual(DebugSessionState.Running, first.State);
        AssertThreads(second.Threads, new DebugThread(7, "other", false));
        Assert.AreEqual(7, second.SelectedThreadId);
    }

    [TestMethod]
    public async Task ListThreadsAsync_RefreshPreservesSelectionAndStopUntilThreadDisappears()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"step","threadId":13}""");
        var before = await session.ListThreadsWithAsync(adapter, """[{"id":8,"name":"main"},{"id":13,"name":"worker"}]""");
        AssertThreads(before.Value, new DebugThread(8, "main", false), new DebugThread(13, "worker", true));
        Assert.AreEqual(13, session.SelectedThreadId);

        var malformed = await session.ListThreadsWithAsync(adapter, """[{"id":8,"name":"renamed"},null]""");
        Assert.AreEqual(ErrorCodes.ProviderFailure, malformed.Error!.Code);
        AssertThreads(session.Threads, new DebugThread(8, "main", false), new DebugThread(13, "worker", true));
        Assert.AreEqual(DebugSessionState.Stopped, session.State);

        var after = await session.ListThreadsWithAsync(adapter, """[{"id":8,"name":"renamed"}]""");
        AssertThreads(after.Value, new DebugThread(8, "renamed", false));
        Assert.AreEqual(8, session.SelectedThreadId);
        Assert.AreEqual(DebugSessionState.Running, session.State);
        Assert.AreEqual(ErrorCodes.NotFound, session.SelectThread(13).Error!.Code);
    }
}
