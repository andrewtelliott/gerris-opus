using Gerris.Core.Results;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-161: legal transitions from starting to running/stopped/terminated; illegal operations are rejected.
/// </summary>
[TestClass]
public sealed class DebugSessionStateTests
{
    private const string ThreadArguments = """{"threadId":1}""";

    [TestMethod]
    [DataRow(DebugSessionState.Starting, DebugSessionTrigger.Started, true, DebugSessionState.Running)]
    [DataRow(DebugSessionState.Starting, DebugSessionTrigger.Stopped, true, DebugSessionState.Stopped)]
    [DataRow(DebugSessionState.Starting, DebugSessionTrigger.Resumed, false, DebugSessionState.Starting)]
    [DataRow(DebugSessionState.Starting, DebugSessionTrigger.Terminated, true, DebugSessionState.Terminated)]
    [DataRow(DebugSessionState.Running, DebugSessionTrigger.Started, false, DebugSessionState.Running)]
    [DataRow(DebugSessionState.Running, DebugSessionTrigger.Stopped, true, DebugSessionState.Stopped)]
    [DataRow(DebugSessionState.Running, DebugSessionTrigger.Resumed, true, DebugSessionState.Running)]
    [DataRow(DebugSessionState.Running, DebugSessionTrigger.Terminated, true, DebugSessionState.Terminated)]
    [DataRow(DebugSessionState.Stopped, DebugSessionTrigger.Started, true, DebugSessionState.Stopped)]
    [DataRow(DebugSessionState.Stopped, DebugSessionTrigger.Stopped, true, DebugSessionState.Stopped)]
    [DataRow(DebugSessionState.Stopped, DebugSessionTrigger.Resumed, true, DebugSessionState.Running)]
    [DataRow(DebugSessionState.Stopped, DebugSessionTrigger.Terminated, true, DebugSessionState.Terminated)]
    [DataRow(DebugSessionState.Terminated, DebugSessionTrigger.Started, false, DebugSessionState.Terminated)]
    [DataRow(DebugSessionState.Terminated, DebugSessionTrigger.Stopped, false, DebugSessionState.Terminated)]
    [DataRow(DebugSessionState.Terminated, DebugSessionTrigger.Resumed, false, DebugSessionState.Terminated)]
    [DataRow(DebugSessionState.Terminated, DebugSessionTrigger.Terminated, false, DebugSessionState.Terminated)]
    public void TryTransition_EveryStateAndTrigger_FollowsTheTable(DebugSessionState state, DebugSessionTrigger trigger, bool legal, DebugSessionState expected)
    {
        var accepted = DebugSessionStateMachine.TryTransition(state, trigger, out var next);

        Assert.AreEqual(legal, accepted);
        Assert.AreEqual(expected, next);
    }

    [TestMethod]
    public async Task State_FollowsAdapterEvents_FromStartingThroughStoppedAndRunningToTerminated()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var created = session.State;
        await session.HandshakeAsync(adapter);
        var initialized = session.State;
        await adapter.StopAsync(session);
        await adapter.EventAsync("continued", """{"threadId":1,"allThreadsContinued":true}""");
        await session.WaitForStateAsync(DebugSessionState.Running);
        await adapter.EventAsync("stopped", """{"reason":"step","threadId":1}""");
        await session.WaitForStateAsync(DebugSessionState.Stopped);
        // The debuggee exiting is not the end of the session; the terminated event is.
        await adapter.EventAsync("exited", """{"exitCode":0}""");
        await adapter.FlushAsync(session);
        var afterExited = session.State;
        await adapter.EventAsync("terminated");
        await session.WaitForStateAsync(DebugSessionState.Terminated);

        Assert.AreEqual(DebugSessionState.Starting, created);
        Assert.AreEqual(DebugSessionState.Starting, initialized);
        Assert.AreEqual(DebugSessionState.Stopped, afterExited);
        CollectionAssert.AreEqual(
            new[]
            {
                new DebugSessionStateChange(DebugSessionState.Starting, DebugSessionState.Stopped, DebugSessionTrigger.Stopped),
                new DebugSessionStateChange(DebugSessionState.Stopped, DebugSessionState.Running, DebugSessionTrigger.Resumed),
                new DebugSessionStateChange(DebugSessionState.Running, DebugSessionState.Stopped, DebugSessionTrigger.Stopped),
                new DebugSessionStateChange(DebugSessionState.Stopped, DebugSessionState.Terminated, DebugSessionTrigger.Terminated),
            },
            changes);
    }

    [TestMethod]
    [DataRow("continue")]
    [DataRow("next")]
    [DataRow("stepIn")]
    [DataRow("stepOut")]
    public async Task ResumeRequest_AnsweredAndImmediatelyStoppedAgain_PassesThroughRunningInOrder(string command)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await adapter.StopAsync(session);
        var changes = new List<DebugSessionStateChange>();
        var stoppedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += change =>
        {
            changes.Add(change);
            if (changes.Count == 2)
            {
                stoppedAgain.TrySetResult();
            }
        };

        var resuming = session.RequestAsync(command, Json(ThreadArguments));
        var request = await adapter.ReceiveAsync(command);
        // The response and the stop arrive in one packet. Applying "running" after the stop would leave a stopped
        // debuggee looking as if it were running.
        await adapter.SendTogetherAsync(
            $$$"""{"seq":$seq,"type":"response","request_seq":{{{request.Seq}}},"success":true,"command":"{{{command}}}"}""",
            """{"seq":$seq,"type":"event","event":"stopped","body":{"reason":"step","threadId":1}}""");
        var result = await resuming.WaitAsync(Patience);
        await stoppedAgain.Task.WaitAsync(Patience);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        CollectionAssert.AreEqual(
            new[]
            {
                new DebugSessionStateChange(DebugSessionState.Stopped, DebugSessionState.Running, DebugSessionTrigger.Resumed),
                new DebugSessionStateChange(DebugSessionState.Running, DebugSessionState.Stopped, DebugSessionTrigger.Stopped),
            },
            changes);
    }

    [TestMethod]
    public async Task Continue_ThatFailsOrLeavesThreadsStopped_KeepsTheSessionStopped()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await adapter.StopAsync(session);

        var failing = session.RequestAsync("continue", Json(ThreadArguments));
        await adapter.FailAsync(await adapter.ReceiveAsync("continue"), "thread is gone");
        var failed = await failing.WaitAsync(Patience);
        var afterFailure = session.State;

        var partial = session.RequestAsync("continue", Json("""{"threadId":1,"singleThread":true}"""));
        await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), """{"allThreadsContinued":false}""");
        var partiallyResumed = await partial.WaitAsync(Patience);
        var afterPartialResponse = session.State;

        await adapter.EventAsync("continued", """{"threadId":2,"allThreadsContinued":false}""");
        await adapter.FlushAsync(session);
        var afterPartialEvent = session.State;

        Assert.AreEqual(ErrorCodes.ProviderFailure, failed.Error!.Code);
        Assert.AreEqual(DebugSessionState.Stopped, afterFailure);
        Assert.IsTrue(partiallyResumed.IsSuccess, partiallyResumed.ToString());
        Assert.AreEqual(DebugSessionState.Stopped, afterPartialResponse);
        Assert.AreEqual(DebugSessionState.Stopped, afterPartialEvent);
    }

    [TestMethod]
    [DataRow(DebugSessionState.Starting, "threads")]
    [DataRow(DebugSessionState.Starting, "continue")]
    [DataRow(DebugSessionState.Starting, "pause")]
    [DataRow(DebugSessionState.Starting, "stackTrace")]
    [DataRow(DebugSessionState.Starting, "evaluate")]
    [DataRow(DebugSessionState.Running, "continue")]
    [DataRow(DebugSessionState.Running, "next")]
    [DataRow(DebugSessionState.Running, "stepIn")]
    [DataRow(DebugSessionState.Running, "stepOut")]
    [DataRow(DebugSessionState.Running, "stackTrace")]
    [DataRow(DebugSessionState.Running, "scopes")]
    [DataRow(DebugSessionState.Running, "variables")]
    [DataRow(DebugSessionState.Running, "setVariable")]
    [DataRow(DebugSessionState.Stopped, "pause")]
    [DataRow(DebugSessionState.Terminated, "threads")]
    [DataRow(DebugSessionState.Terminated, "continue")]
    [DataRow(DebugSessionState.Terminated, "pause")]
    [DataRow(DebugSessionState.Terminated, "evaluate")]
    [DataRow(DebugSessionState.Terminated, "setBreakpoints")]
    public async Task RequestAsync_IllegalInTheCurrentState_IsRejectedAndNeverSent(DebugSessionState state, string command)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, """{"supportsSetVariable":true}""");
        await DriveToAsync(session, adapter, state);

        var result = await session.RequestAsync(command, Json(ThreadArguments));
        // disconnect is legal in every state, including after the terminated event; it shows what the adapter saw.
        var disconnecting = session.RequestAsync("disconnect");
        var next = await adapter.ReceiveAsync();
        await adapter.RespondAsync(next);
        var disconnected = await disconnecting.WaitAsync(Patience);

        var stateName = state.ToString().ToLowerInvariant();
        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidState, result.Error.Code);
        Assert.AreEqual("illegal_in_state", result.Error.Details!["reason"]);
        Assert.AreEqual(command, result.Error.Details["command"]);
        Assert.AreEqual(stateName, result.Error.Details["state"]);
        Assert.AreEqual($"'{command}' is not allowed while the debug session is {stateName}.", result.Error.Message);
        Assert.AreEqual("disconnect", next.Command);
        Assert.AreEqual(2, next.Seq);
        Assert.IsTrue(disconnected.IsSuccess, disconnected.ToString());
    }

    [TestMethod]
    [DataRow(DebugSessionState.Running, "pause")]
    [DataRow(DebugSessionState.Running, "threads")]
    [DataRow(DebugSessionState.Running, "evaluate")]
    [DataRow(DebugSessionState.Stopped, "continue")]
    [DataRow(DebugSessionState.Stopped, "next")]
    [DataRow(DebugSessionState.Stopped, "stackTrace")]
    [DataRow(DebugSessionState.Stopped, "variables")]
    [DataRow(DebugSessionState.Stopped, "setVariable")]
    [DataRow(DebugSessionState.Stopped, "threads")]
    [DataRow(DebugSessionState.Stopped, "evaluate")]
    public async Task RequestAsync_LegalInTheCurrentState_ReachesTheAdapter(DebugSessionState state, string command)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, """{"supportsSetVariable":true}""");
        await DriveToAsync(session, adapter, state);

        var pending = session.RequestAsync(command, Json(ThreadArguments));
        var request = await adapter.ReceiveAsync();
        await adapter.RespondAsync(request, "{}");
        var result = await pending.WaitAsync(Patience);

        Assert.AreEqual(command, request.Command);
        Assert.IsTrue(result.IsSuccess, result.ToString());
    }

    [TestMethod]
    public async Task ConfigurationRequest_NeedsTheInitializedEvent_ThenIsLegalWhileStarting()
    {
        const string arguments = """{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3}]}""";
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);

        var early = await session.RequestAsync("setBreakpoints", Json(arguments));
        await adapter.EventAsync("initialized");
        await adapter.FlushAsync(session);
        var pending = session.RequestAsync("setBreakpoints", Json(arguments));
        var request = await adapter.ReceiveAsync();
        await adapter.RespondAsync(request, """{"breakpoints":[{"verified":true,"line":3}]}""");
        var accepted = await pending.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, early.Error!.Code);
        Assert.AreEqual("not_configurable", early.Error.Details!["reason"]);
        Assert.AreEqual("setBreakpoints", request.Command);
        Assert.AreEqual(2, request.Seq);
        Assert.IsTrue(accepted.IsSuccess, accepted.ToString());
        Assert.AreEqual(DebugSessionState.Starting, session.State);
    }

    [TestMethod]
    [DataRow(DebugSessionState.Starting)]
    [DataRow(DebugSessionState.Running)]
    [DataRow(DebugSessionState.Stopped)]
    public async Task Disconnect_Answered_TerminatesTheSession(DebugSessionState state)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await DriveToAsync(session, adapter, state);

        var disconnecting = session.RequestAsync("disconnect", Json("""{"restart":false}"""));
        await adapter.RespondAsync(await adapter.ReceiveAsync("disconnect"));
        var disconnected = await disconnecting.WaitAsync(Patience);
        var afterwards = await session.RequestAsync("threads");

        Assert.IsTrue(disconnected.IsSuccess, disconnected.ToString());
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
        Assert.AreEqual("illegal_in_state", afterwards.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task AdapterExit_TerminatesTheSession_AndLaterRequestsResolve()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await DriveToAsync(session, adapter, DebugSessionState.Running);
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var pending = session.RequestAsync("threads");
        await adapter.ReceiveAsync("threads");
        adapter.Disconnect();
        var interrupted = await pending.WaitAsync(Patience);
        var disconnect = await session.RequestAsync("disconnect").WaitAsync(Patience);
        var threads = await session.RequestAsync("threads").WaitAsync(Patience);

        // The connection reports the session as terminated before it resolves the requests it interrupts.
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
        CollectionAssert.AreEqual(
            new[] { new DebugSessionStateChange(DebugSessionState.Running, DebugSessionState.Terminated, DebugSessionTrigger.Terminated) },
            changes);
        Assert.AreEqual("disconnected", interrupted.Error!.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.ProviderFailure, disconnect.Error!.Code);
        Assert.AreEqual("end_of_stream", disconnect.Error.Details!["cause"]);
        Assert.AreEqual(ErrorCodes.InvalidState, threads.Error!.Code);
    }

    [TestMethod]
    public async Task DisposeAsync_TerminatesTheSession()
    {
        var adapter = new FakeDebugAdapter();
        var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await adapter.StopAsync(session);

        await session.DisposeAsync().AsTask().WaitAsync(Patience);
        var afterwards = await session.RequestAsync("continue", Json(ThreadArguments));

        Assert.AreEqual(DebugSessionState.Terminated, session.State);
        Assert.AreEqual(ErrorCodes.InvalidState, afterwards.Error!.Code);
    }

    [TestMethod]
    public async Task Terminated_IsFinal_LaterAdapterEventsChangeNothing()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await DriveToAsync(session, adapter, DebugSessionState.Terminated);
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        await adapter.EventAsync("stopped", """{"reason":"pause","threadId":1}""");
        await adapter.EventAsync("continued", ThreadArguments);
        await adapter.FlushAsync(session);

        Assert.AreEqual(DebugSessionState.Terminated, session.State);
        Assert.IsEmpty(changes);
    }

    [TestMethod]
    public async Task ResumeRequest_AnsweredAfterTheCallerTimedOut_StillUpdatesTheState()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time });
        await session.HandshakeAsync(adapter);
        await adapter.StopAsync(session);

        var resuming = session.RequestAsync("continue", Json(ThreadArguments), TimeSpan.FromSeconds(2));
        var request = await adapter.ReceiveAsync("continue");
        time.Advance(TimeSpan.FromSeconds(2));
        var timedOut = await resuming.WaitAsync(Patience);
        var afterTimeout = session.State;
        // The adapter did resume the debuggee; it only answered late.
        await adapter.RespondAsync(request, """{"allThreadsContinued":true}""");
        await session.WaitForStateAsync(DebugSessionState.Running);

        Assert.AreEqual(ErrorCodes.Timeout, timedOut.Error!.Code);
        Assert.AreEqual(DebugSessionState.Stopped, afterTimeout);
    }

    private static async Task DriveToAsync(DebugSession session, FakeDebugAdapter adapter, DebugSessionState state)
    {
        switch (state)
        {
            case DebugSessionState.Stopped:
                await adapter.StopAsync(session);
                break;
            case DebugSessionState.Running:
                await adapter.StopAsync(session);
                await adapter.EventAsync("continued", ThreadArguments);
                await session.WaitForStateAsync(DebugSessionState.Running);
                break;
            case DebugSessionState.Terminated:
                await adapter.EventAsync("terminated");
                await session.WaitForStateAsync(DebugSessionState.Terminated);
                break;
        }
    }
}
