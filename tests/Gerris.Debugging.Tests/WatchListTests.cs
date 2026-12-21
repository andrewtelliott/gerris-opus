using Gerris.Core.Results;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.DebugSessionEvaluateTests;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-179: watches are added and removed, refreshed on every stop, and an evaluation failure stays with its watch.
/// </summary>
[TestClass]
public sealed class WatchListTests
{
    private static EvaluationPermission Granted() => EvaluationPermission.Execute;

    [TestMethod]
    public async Task AddAndRemove_KeepIdsStableAndNeverReuseThem()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        using var watches = new WatchList(session, Granted);
        var changes = new List<string>();
        watches.Changed += () => changes.Add(string.Join(",", watches.Watches.Select(watch => watch.Id)));

        var first = watches.Add("count").Value;
        var second = watches.Add("items.Length").Value;
        var duplicate = watches.Add("count").Value;
        var removed = watches.Remove(second.Id);
        var removedAgain = watches.Remove(second.Id);
        var fourth = watches.Add("total").Value;

        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, new[] { first.Id, second.Id, duplicate.Id, fourth.Id });
        CollectionAssert.AreEqual(
            new[] { (1, "count"), (3, "count"), (4, "total") },
            watches.Watches.Select(watch => (watch.Id, watch.Expression)).ToArray());
        Assert.AreEqual(second, removed.Value);
        Assert.AreEqual(ErrorCodes.NotFound, removedAgain.Error!.Code);
        Assert.AreEqual("2", removedAgain.Error.Details!["watchId"]);
        CollectionAssert.AreEqual(new[] { "1", "1,2", "1,2,3", "1,3", "1,3,4" }, changes,
            "Each successful mutation publishes its new list; a rejected removal publishes nothing.");
    }

    [TestMethod]
    public async Task Add_WithoutExecutionPermissionOrBeyondTheLimit_AddsNothing()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        using var watches = new WatchList(session, Granted);

        using var readOnlyWatches = new WatchList(session, () => EvaluationPermission.ReadOnly);
        var readOnly = readOnlyWatches.Add("account.Close()");
        var empty = watches.Add(" ");
        var rejectedCount = watches.Watches.Count;
        for (var i = 0; i < WatchList.MaxWatches; i++)
        {
            Assert.IsTrue(watches.Add($"values[{i}]").IsSuccess);
        }

        var overflow = watches.Add("one_too_many");

        Assert.AreEqual(ErrorCodes.PermissionDenied, readOnly.Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, empty.Error!.Code);
        Assert.AreEqual(0, rejectedCount);
        Assert.AreEqual(ErrorCodes.LimitExceeded, overflow.Error!.Code);
        Assert.HasCount(WatchList.MaxWatches, watches.Watches);
    }

    [TestMethod]
    public async Task Stop_EvaluatesEveryWatchInTheOwnersFrame_AndAFailingWatchDoesNotAffectTheOthers()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frameId = 1000;
        using var watches = new WatchList(
            session, Granted, _ => Task.FromResult(OperationResult.Success<StackFrameHandle?>(new StackFrameHandle(1, frameId, session.StopGeneration))));
        watches.Add("count");
        watches.Add("gone");
        watches.Add("point");

        await adapter.StopAsync(session);
        var firstStop = session.StopGeneration;
        var first = await ReceiveEvaluationsAsync(adapter, 3);
        await adapter.RespondAsync(first["count"], """{"result":"1","type":"int","variablesReference":0}""");
        await adapter.FailAsync(first["gone"], "use of undeclared identifier");
        await adapter.RespondAsync(first["point"], """{"result":"{x:1, y:2}","variablesReference":7,"namedVariables":2}""");
        var afterFirst = await WhenAsync(watches, all => all.All(watch => watch.Generation == firstStop));

        await ResumeAsync(adapter, session);
        frameId = 2000;
        await adapter.StopAsync(session);
        var secondStop = session.StopGeneration;
        var second = await ReceiveEvaluationsAsync(adapter, 3);
        await adapter.FailAsync(second["count"], "count is not available");
        await adapter.RespondAsync(second["gone"], """{"result":"42","variablesReference":0}""");
        await adapter.RespondAsync(second["point"], """{"result":"{x:3, y:4}","variablesReference":9,"namedVariables":2}""");
        var afterSecond = await WhenAsync(watches, all => all.All(watch => watch.Generation == secondStop));

        Assert.AreEqual("""{"expression":"count","frameId":1000,"context":"watch"}""", first["count"].Arguments.GetRawText());
        Assert.AreEqual("""{"expression":"point","frameId":2000,"context":"watch"}""", second["point"].Arguments.GetRawText());
        // First stop: the failure of "gone" is its own; the watches around it have values.
        Assert.AreEqual("1", afterFirst[0].Value!.Result);
        Assert.IsNull(afterFirst[0].Error);
        Assert.IsNull(afterFirst[1].Value);
        Assert.AreEqual(ErrorCodes.ProviderFailure, afterFirst[1].Error!.Code);
        Assert.AreEqual("use of undeclared identifier", afterFirst[1].Error!.Message);
        Assert.AreEqual(7, afterFirst[2].Value!.VariablesReference);
        Assert.IsNull(afterFirst[2].Error);
        // Second stop: "count" fails and keeps the value of the first stop next to the error; "gone" recovers.
        Assert.AreEqual("1", afterSecond[0].Value!.Result);
        Assert.AreEqual(firstStop, afterSecond[0].Value!.Generation);
        Assert.AreEqual("count is not available", afterSecond[0].Error!.Message);
        Assert.AreEqual("42", afterSecond[1].Value!.Result);
        Assert.IsNull(afterSecond[1].Error);
        Assert.AreEqual(9, afterSecond[2].Value!.VariablesReference);
        Assert.AreEqual(secondStop, afterSecond[2].Value!.Generation);
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, afterSecond.Select(watch => watch.Id).ToArray());
    }

    [TestMethod]
    public async Task RefreshAsync_AdapterErrorAndTimeout_AreRecordedPerWatch()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time });
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);
        using var watches = new WatchList(session, Granted, evaluationTimeout: TimeSpan.FromSeconds(5));
        watches.Add("broken");
        watches.Add("hangs()");
        watches.Add("fine");

        var refreshing = watches.RefreshAsync(frame);
        var requests = await ReceiveEvaluationsAsync(adapter, 3);
        await adapter.FailAsync(requests["broken"], null, """{"error":{"id":7,"format":"cannot evaluate '{expression}'","variables":{"expression":"broken"}}}""");
        await adapter.RespondAsync(requests["fine"], """{"result":"ok","variablesReference":0}""");
        // Both answers are handled before the clock moves, so only the unanswered watch runs out of time.
        await adapter.FlushAsync(session);
        time.Advance(TimeSpan.FromSeconds(5));
        var refreshed = (await refreshing.WaitAsync(Patience)).Value;

        Assert.AreEqual(ErrorCodes.ProviderFailure, refreshed[0].Error!.Code);
        Assert.AreEqual("cannot evaluate 'broken'", refreshed[0].Error!.Message);
        Assert.AreEqual(ErrorCodes.Timeout, refreshed[1].Error!.Code);
        Assert.IsNull(refreshed[1].Value);
        Assert.AreEqual("ok", refreshed[2].Value!.Result);
        Assert.IsNull(refreshed[2].Error);
        Assert.IsTrue(refreshed.All(watch => watch.Generation == frame.StopGeneration));
    }

    [TestMethod]
    public async Task Remove_WhileItsEvaluationIsUnderWay_DiscardsTheLateResult()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);
        using var watches = new WatchList(session, Granted);
        var leaving = watches.Add("leaving").Value;
        var staying = watches.Add("staying").Value;

        var refreshing = watches.RefreshAsync(frame);
        var requests = await ReceiveEvaluationsAsync(adapter, 2);
        var removed = watches.Remove(leaving.Id);
        await adapter.RespondAsync(requests["leaving"], """{"result":"late","variablesReference":0}""");
        await adapter.RespondAsync(requests["staying"], """{"result":"2","variablesReference":0}""");
        var refreshed = (await refreshing.WaitAsync(Patience)).Value;

        Assert.IsTrue(removed.IsSuccess, removed.ToString());
        Assert.HasCount(1, refreshed);
        Assert.AreEqual(staying.Id, refreshed[0].Id);
        Assert.AreEqual("2", refreshed[0].Value!.Result);
    }

    [TestMethod]
    public async Task RefreshAsync_ReadOnlyPermission_IsDeniedAndEvaluatesNothing()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);
        var permission = EvaluationPermission.Execute;
        using var watches = new WatchList(session, () => permission);
        watches.Add("account.Close()");
        permission = EvaluationPermission.ReadOnly;

        var denied = await watches.RefreshAsync(frame).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.PermissionDenied, denied.Error!.Code);
        Assert.IsNull(watches.Watches[0].Generation);
        await AssertOnlyInitializeWasSentAsync(session, adapter);
    }

    [TestMethod]
    public async Task RefreshAsync_CancelledByTheCaller_LeavesTheWatchAsItWas()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);
        using var watches = new WatchList(session, Granted);
        watches.Add("value");
        var refreshing = watches.RefreshAsync(frame);
        await adapter.RespondAsync(await adapter.ReceiveAsync("evaluate"), """{"result":"1","variablesReference":0}""");
        await refreshing.WaitAsync(Patience);
        using var cancellation = new CancellationTokenSource();

        var abandoned = watches.RefreshAsync(frame, cancellation.Token);
        await adapter.ReceiveAsync("evaluate");
        await cancellation.CancelAsync();
        var afterwards = (await abandoned.WaitAsync(Patience)).Value;

        // Giving up is not an evaluation outcome: no error replaces what is known.
        Assert.AreEqual("1", afterwards[0].Value!.Result);
        Assert.IsNull(afterwards[0].Error);
    }

    [TestMethod]
    public async Task Resume_CancelsTheEvaluationsOfThatStop_AndTheNextStopEvaluatesAgain()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, """{"supportsCancelRequest":true}""");
        using var watches = new WatchList(session, Granted);
        watches.Add("slow()");

        await adapter.StopAsync(session);
        var abandoned = await adapter.ReceiveAsync("evaluate");
        await ResumeAsync(adapter, session);
        var cancel = await adapter.ReceiveAsync("cancel");
        await adapter.RespondAsync(cancel);
        // The adapter answers the abandoned request anyway; that answer belongs to no stop.
        await adapter.RespondAsync(abandoned, """{"result":"late","variablesReference":0}""");
        await adapter.StopAsync(session);
        var secondStop = session.StopGeneration;
        await adapter.RespondAsync(await adapter.ReceiveAsync("evaluate"), """{"result":"fresh","variablesReference":0}""");
        var refreshed = await WhenAsync(watches, all => all[0].Generation == secondStop);

        // No frame selector: the watch is evaluated in the global scope.
        Assert.AreEqual("""{"expression":"slow()","context":"watch"}""", abandoned.Arguments.GetRawText());
        Assert.AreEqual(abandoned.Seq, cancel.Arguments.GetProperty("requestId").GetInt32());
        Assert.AreEqual("fresh", refreshed[0].Value!.Result);
        Assert.IsNull(refreshed[0].Error);
    }

    [TestMethod]
    public async Task Stop_FrameCannotBeSelected_BecomesTheErrorOfEveryWatchAndKeepsTheirValues()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var noFrames = new OperationError(ErrorCodes.ProviderFailure, "The stopped thread has no stack frames.");
        var selectable = true;
        using var watches = new WatchList(session, Granted, _ => Task.FromResult(selectable
            ? OperationResult.Success<StackFrameHandle?>(new StackFrameHandle(1, 1000, session.StopGeneration))
            : OperationResult<StackFrameHandle?>.Failure(noFrames)));
        watches.Add("count");
        await adapter.StopAsync(session);
        var firstStop = session.StopGeneration;
        await adapter.RespondAsync(await adapter.ReceiveAsync("evaluate"), """{"result":"1","variablesReference":0}""");
        await WhenAsync(watches, all => all[0].Generation == firstStop);

        await ResumeAsync(adapter, session);
        selectable = false;
        await adapter.StopAsync(session);
        var secondStop = session.StopGeneration;
        var refreshed = await WhenAsync(watches, all => all[0].Generation == secondStop);

        Assert.AreSame(noFrames, refreshed[0].Error);
        Assert.AreEqual("1", refreshed[0].Value!.Result);
        Assert.AreEqual(firstStop, refreshed[0].Value!.Generation);
    }

    [TestMethod]
    public async Task Stop_WhenTrustWasRevoked_ShowsTheRefusalAndSendsNoEvaluation()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var permission = EvaluationPermission.Execute;
        using var watches = new WatchList(session, () => permission);
        watches.Add("count");
        permission = EvaluationPermission.ReadOnly;

        await adapter.StopAsync(session);
        var refused = await WhenAsync(watches, all => all.All(watch => watch.Error is not null));

        Assert.AreEqual(ErrorCodes.PermissionDenied, refused[0].Error!.Code);
        Assert.IsNull(refused[0].Value);
        Assert.AreEqual(session.StopGeneration, refused[0].Generation);
        Assert.IsFalse(adapter.ReceivedCommands.Contains("evaluate"));
    }

    [TestMethod]
    public async Task SetFrame_EvaluatesEveryWatchInTheNewFrameOnce()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        using var watches = new WatchList(
            session, Granted, _ => Task.FromResult(OperationResult.Success<StackFrameHandle?>(new StackFrameHandle(1, 1000, session.StopGeneration))));
        watches.Add("count");

        await adapter.StopAsync(session);
        var stop = session.StopGeneration;
        var top = await ReceiveEvaluationsAsync(adapter, 1);
        await adapter.RespondAsync(top["count"], """{"result":"1","variablesReference":0}""");
        await WhenAsync(watches, all => all.All(watch => watch.Generation == stop));

        watches.SetFrame(new StackFrameHandle(1, 2000, stop));
        var caller = await ReceiveEvaluationsAsync(adapter, 1);
        await adapter.RespondAsync(caller["count"], """{"result":"2","variablesReference":0}""");
        var moved = await WhenAsync(watches, all => all[0].Value?.Result == "2");

        Assert.AreEqual("""{"expression":"count","frameId":2000,"context":"watch"}""", caller["count"].Arguments.GetRawText());
        Assert.AreEqual(stop, moved[0].Generation);
    }

    /// <summary>The next <paramref name="count"/> evaluate requests by expression; watches are evaluated concurrently.</summary>
    private static async Task<Dictionary<string, FakeRequest>> ReceiveEvaluationsAsync(FakeDebugAdapter adapter, int count)
    {
        var requests = new Dictionary<string, FakeRequest>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var request = await adapter.ReceiveAsync("evaluate");
            requests.Add(request.Arguments.GetProperty("expression").GetString()!, request);
        }

        return requests;
    }

    /// <summary>The watches as soon as they satisfy <paramref name="condition"/> (now or after a later change).</summary>
    private static async Task<IReadOnlyList<Watch>> WhenAsync(WatchList watches, Func<IReadOnlyList<Watch>, bool> condition)
    {
        var reached = new TaskCompletionSource<IReadOnlyList<Watch>>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            var snapshot = watches.Watches;
            if (condition(snapshot))
            {
                reached.TrySetResult(snapshot);
            }
        }

        watches.Changed += OnChanged;
        try
        {
            OnChanged();
            return await reached.Task.WaitAsync(Patience);
        }
        finally
        {
            watches.Changed -= OnChanged;
        }
    }
}
