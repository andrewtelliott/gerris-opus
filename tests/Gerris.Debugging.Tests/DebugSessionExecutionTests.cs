using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.ExecutionTesting;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>Shared arrangement for the thread and execution tests (G-169 to G-172).</summary>
internal static class ExecutionTesting
{
    public const string BreakpointOnThread1 = """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""";

    /// <summary>
    /// A session that has started and runs: the adapter received <c>initialize</c> (seq 1), <c>launch</c> (2) and
    /// <c>configurationDone</c> (3), so the next request it sees has seq 4. No stop has happened yet.
    /// </summary>
    public static Task<DebugSession> StartedAsync(FakeDebugAdapter adapter, params string[] capabilities) =>
        StartedAsync(adapter, null, capabilities);

    public static async Task<DebugSession> StartedAsync(FakeDebugAdapter adapter, DebugSessionOptions? options, params string[] capabilities)
    {
        var session = NewSession(adapter, options);
        var starting = session.StartAsync();
        var flags = string.Concat(capabilities.Select(capability => $",\"{capability}\":true"));
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), $$"""{"supportsConfigurationDoneRequest":true{{flags}}}""");
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var started = await starting.WaitAsync(Patience);
        Assert.IsTrue(started.IsSuccess, started.ToString());
        return session;
    }

    /// <summary>The adapter sends an event and the session has handled it.</summary>
    public static async Task EventHandledAsync(this FakeDebugAdapter adapter, DebugSession session, string name, string? body = null)
    {
        await adapter.EventAsync(name, body);
        await adapter.FlushAsync(session);
    }

    /// <summary>Lists the threads; the adapter answers with <paramref name="threads"/> (a JSON array of DAP threads).</summary>
    public static async Task<OperationResult<IReadOnlyList<DebugThread>>> ListThreadsWithAsync(this DebugSession session, FakeDebugAdapter adapter, string threads)
    {
        var listing = session.ListThreadsAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("threads"), $$"""{"threads":{{threads}}}""");
        return await listing.WaitAsync(Patience);
    }

    public static void AssertThreads(IReadOnlyList<DebugThread> actual, params DebugThread[] expected) =>
        CollectionAssert.AreEqual(expected, actual.ToArray(), $"Threads: {string.Join(", ", actual)}");
}

/// <summary>
/// G-170: the fake adapter observes the correct thread for pause and continue, and state follows responses and events.
/// G-171: step into, over and out each map to their DAP request; rejected while the thread is running.
/// G-172: waiting for a stop by sequence cursor loses no stop; timeout, cancellation and the end of the session
/// return predictably.
/// </summary>
[TestClass]
public sealed class DebugSessionExecutionTests
{
    private const string TwoThreads = """[{"id":1,"name":"main"},{"id":2,"name":"worker"}]""";

    [TestMethod]
    public async Task PauseAsync_SendsTheThread_AndOnlyTheStoppedEventStopsTheSession()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await session.ListThreadsWithAsync(adapter, TwoThreads);

        var pausing = session.PauseAsync(2);
        var request = await adapter.ReceiveAsync("pause");
        await adapter.RespondAsync(request);
        var paused = await pausing.WaitAsync(Patience);
        var stateAfterResponse = session.State;
        var generationAfterResponse = session.StopGeneration;
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"pause","threadId":2,"allThreadsStopped":true}""");
        var stop = await session.WaitForStopAsync(paused.Value.StopSequence, TimeSpan.Zero);

        Assert.AreEqual("""{"threadId":2}""", request.Arguments.GetRawText());
        AssertMatchesSchema("PauseArguments", request.Arguments);
        Assert.AreEqual(new DebugPause(2, 0L), paused.Value);
        Assert.AreEqual(DebugSessionState.Running, stateAfterResponse);
        Assert.AreEqual(0L, generationAfterResponse);
        Assert.AreEqual("pause", stop.Value.Reason);
        Assert.AreEqual(2, stop.Value.ThreadId);
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        Assert.AreEqual(1L, session.StopGeneration);
        Assert.AreEqual(2, session.SelectedThreadId);
        AssertThreads(session.Threads, new DebugThread(1, "main", true), new DebugThread(2, "worker", true));
    }

    [TestMethod]
    public async Task PauseAsync_WithoutAThread_PausesTheFirstThreadTheAdapterLists()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);

        var pausing = session.PauseAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("threads"), """{"threads":[{"id":5,"name":"main"},{"id":6,"name":"worker"}]}""");
        var request = await adapter.ReceiveAsync("pause");
        await adapter.RespondAsync(request);
        var paused = await pausing.WaitAsync(Patience);

        Assert.AreEqual(5, request.Arguments.GetProperty("threadId").GetInt32());
        Assert.AreEqual(5, paused.Value.ThreadId);
    }

    [TestMethod]
    public async Task PauseAsync_AdapterListsNoThread_ReturnsNoThreadAndSendsNoPause()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);

        var pausing = session.PauseAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("threads"), """{"threads":[]}""");
        var paused = await pausing.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidArgument, paused.Error!.Code);
        Assert.AreEqual("no_thread", paused.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task ContinueAsync_AllThreads_SendsTheThreadAndTheSessionRuns()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await session.ListThreadsWithAsync(adapter, TwoThreads);
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"breakpoint","threadId":2,"allThreadsStopped":true}""");
        var generationWhileStopped = session.StopGeneration;

        var continuing = session.ContinueAsync();
        var request = await adapter.ReceiveAsync("continue");
        await adapter.RespondAsync(request, """{"allThreadsContinued":true}""");
        var resumed = await continuing.WaitAsync(Patience);

        // The thread of the stop is the selected one; singleThread is not sent unless asked for.
        Assert.AreEqual("""{"threadId":2}""", request.Arguments.GetRawText());
        AssertMatchesSchema("ContinueArguments", request.Arguments);
        Assert.AreEqual(new DebugResume(2, true, 1L), resumed.Value);
        Assert.AreEqual(DebugSessionState.Running, session.State);
        Assert.AreEqual(1L, generationWhileStopped);
        Assert.AreEqual(2L, session.StopGeneration);
        AssertThreads(session.Threads, new DebugThread(1, "main", false), new DebugThread(2, "worker", false));
    }

    [TestMethod]
    public async Task ContinueAsync_SingleThread_ResumesOnlyThatThread_WhichCanThenBePaused()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter, DapCapability.SupportsSingleThreadExecutionRequests);
        await session.ListThreadsWithAsync(adapter, TwoThreads);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);

        var continuing = session.ContinueAsync(2, singleThread: true);
        var request = await adapter.ReceiveAsync("continue");
        await adapter.RespondAsync(request, """{"allThreadsContinued":false}""");
        var resumed = await continuing.WaitAsync(Patience);
        var stateAfterContinue = session.State;
        var threadsAfterContinue = session.Threads;
        var generationAfterContinue = session.StopGeneration;
        var pauseOfStoppedThread = await session.PauseAsync(1);
        var pausing = session.PauseAsync(2);
        var pause = await adapter.ReceiveAsync();
        await adapter.RespondAsync(pause);
        var paused = await pausing.WaitAsync(Patience);
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"pause","threadId":2}""");

        Assert.AreEqual("""{"threadId":2,"singleThread":true}""", request.Arguments.GetRawText());
        AssertMatchesSchema("ContinueArguments", request.Arguments);
        Assert.AreEqual(new DebugResume(2, false, 1L), resumed.Value);
        // Thread 1 is still suspended, so the session is; but what was read before the resume is stale.
        Assert.AreEqual(DebugSessionState.Stopped, stateAfterContinue);
        AssertThreads(threadsAfterContinue, new DebugThread(1, "main", true), new DebugThread(2, "worker", false));
        Assert.AreEqual(2L, generationAfterContinue);
        Assert.AreEqual(ErrorCodes.InvalidState, pauseOfStoppedThread.Error!.Code);
        Assert.AreEqual("pause", pause.Command);
        Assert.AreEqual(request.Seq + 1, pause.Seq);
        Assert.AreEqual("""{"threadId":2}""", pause.Arguments.GetRawText());
        Assert.AreEqual(new DebugPause(2, 1L), paused.Value);
        AssertThreads(session.Threads, new DebugThread(1, "main", true), new DebugThread(2, "worker", true));
        Assert.AreEqual(2L, session.StopGeneration);
        Assert.AreEqual(2L, session.StopSequence);
    }

    [TestMethod]
    public async Task ContinueAsync_AdapterRefuses_NothingChanges()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);

        var continuing = session.ContinueAsync(1);
        await adapter.FailAsync(await adapter.ReceiveAsync("continue"), "thread is gone");
        var refused = await continuing.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, refused.Error!.Code);
        Assert.AreEqual("thread is gone", refused.Error.Message);
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        Assert.AreEqual(1L, session.StopGeneration);
        AssertThreads(session.Threads, new DebugThread(1, null, true));
    }

    [TestMethod]
    public async Task ContinuedEvents_ResumeTheirThread_AndTheSessionOnceNoThreadIsStopped()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await session.ListThreadsWithAsync(adapter, TwoThreads);
        // Two threads stop one after the other; neither event speaks for all threads.
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"breakpoint","threadId":1}""");
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"breakpoint","threadId":2}""");
        var generationWithBothStopped = session.StopGeneration;

        await adapter.EventHandledAsync(session, "continued", """{"threadId":1,"allThreadsContinued":false}""");
        var stateAfterFirst = session.State;
        var threadsAfterFirst = session.Threads;
        var generationAfterFirst = session.StopGeneration;
        await adapter.EventHandledAsync(session, "continued", """{"threadId":2,"allThreadsContinued":false}""");
        var stateAfterSecond = session.State;
        var generationAfterSecond = session.StopGeneration;
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);
        // Without allThreadsContinued the event speaks for every thread.
        await adapter.EventHandledAsync(session, "continued", """{"threadId":2}""");

        Assert.AreEqual(1L, generationWithBothStopped);
        Assert.AreEqual(DebugSessionState.Stopped, stateAfterFirst);
        AssertThreads(threadsAfterFirst, new DebugThread(1, "main", false), new DebugThread(2, "worker", true));
        Assert.AreEqual(2L, generationAfterFirst);
        Assert.AreEqual(DebugSessionState.Running, stateAfterSecond);
        Assert.AreEqual(3L, generationAfterSecond);
        Assert.AreEqual(DebugSessionState.Running, session.State);
        Assert.AreEqual(5L, session.StopGeneration);
        AssertThreads(session.Threads, new DebugThread(1, "main", false), new DebugThread(2, "worker", false));
    }

    [TestMethod]
    public async Task ContinueAsync_AnsweredAndStoppedAgainInOnePacket_EndsStoppedAndTheStopIsNotLost()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var continuing = session.ContinueAsync();
        var request = await adapter.ReceiveAsync("continue");
        // The debuggee hits the next breakpoint before the client has even read the continue response.
        await adapter.SendTogetherAsync(
            $$$"""{"seq":$seq,"type":"response","request_seq":{{{request.Seq}}},"success":true,"command":"continue","body":{"allThreadsContinued":true}}""",
            $$"""{"seq":$seq,"type":"event","event":"stopped","body":{{BreakpointOnThread1}}}""");
        var resumed = await continuing.WaitAsync(Patience);
        var stop = await session.WaitForStopAsync(resumed.Value.StopSequence, Patience);

        Assert.AreEqual(new DebugResume(1, true, 1L), resumed.Value);
        Assert.AreEqual(2L, stop.Value.Sequence);
        Assert.AreEqual(1, stop.Value.ThreadId);
        Assert.AreEqual(3L, stop.Value.StopGeneration);
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        Assert.AreEqual(3L, session.StopGeneration);
        AssertThreads(session.Threads, new DebugThread(1, null, true));
        CollectionAssert.AreEqual(
            new[]
            {
                new DebugSessionStateChange(DebugSessionState.Stopped, DebugSessionState.Running, DebugSessionTrigger.Resumed),
                new DebugSessionStateChange(DebugSessionState.Running, DebugSessionState.Stopped, DebugSessionTrigger.Stopped),
            },
            changes);
    }

    [TestMethod]
    public async Task ContinueAsync_StopReportedBeforeTheResponse_IsNotTakenForAStopAfterTheResume()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await session.ListThreadsWithAsync(adapter, TwoThreads);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);

        var continuing = session.ContinueAsync(1);
        var request = await adapter.ReceiveAsync("continue");
        // Another thread reports its stop just before the adapter resumes everything.
        await adapter.SendTogetherAsync(
            """{"seq":$seq,"type":"event","event":"stopped","body":{"reason":"breakpoint","threadId":2,"allThreadsStopped":true}}""",
            $$$"""{"seq":$seq,"type":"response","request_seq":{{{request.Seq}}},"success":true,"command":"continue","body":{}}""");
        var resumed = await continuing.WaitAsync(Patience);
        var afterResume = await session.WaitForStopAsync(resumed.Value.StopSequence, TimeSpan.Zero);
        var earlier = await session.WaitForStopAsync(1, TimeSpan.Zero);

        Assert.AreEqual(new DebugResume(1, true, 2L), resumed.Value);
        Assert.AreEqual(DebugSessionState.Running, session.State);
        AssertThreads(session.Threads, new DebugThread(1, "main", false), new DebugThread(2, "worker", false));
        Assert.AreEqual(ErrorCodes.Timeout, afterResume.Error!.Code);
        // The earlier stop is still there for a caller that asks for it.
        Assert.AreEqual(2L, earlier.Value.Sequence);
        Assert.AreEqual(2, earlier.Value.ThreadId);
        Assert.AreNotEqual(session.StopGeneration, earlier.Value.StopGeneration);
    }

    [TestMethod]
    public async Task RequestAsync_ResumeRequests_UpdateThreadsLikeTheTypedOnes()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter, DapCapability.SupportsSingleThreadExecutionRequests);
        await session.ListThreadsWithAsync(adapter, TwoThreads);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);

        var stepping = session.RequestAsync("next", Json("""{"threadId":1,"singleThread":true}"""));
        await adapter.RespondAsync(await adapter.ReceiveAsync("next"));
        await stepping.WaitAsync(Patience);
        var stateWhileStepping = session.State;
        var threadsWhileStepping = session.Threads;
        var continuing = session.RequestAsync("continue", Json("""{"threadId":2}"""));
        await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), "{}");
        await continuing.WaitAsync(Patience);

        Assert.AreEqual(DebugSessionState.Stopped, stateWhileStepping);
        AssertThreads(threadsWhileStepping, new DebugThread(1, "main", false), new DebugThread(2, "worker", true));
        Assert.AreEqual(DebugSessionState.Running, session.State);
        AssertThreads(session.Threads, new DebugThread(1, "main", false), new DebugThread(2, "worker", false));
        Assert.AreEqual(3L, session.StopGeneration);
    }

    [TestMethod]
    public async Task StopGeneration_ChangesWithTheState_OnEveryEntryIntoAndExitFromStopped()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        var observed = new List<(DebugSessionState State, long Generation)>();
        // Read in the handler: the generation must already match the state that is being announced.
        session.StateChanged += change => observed.Add((change.Current, session.StopGeneration));
        var beforeAnyStop = session.StopGeneration;

        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);
        // A second thread reporting its stop does not end the suspension.
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"breakpoint","threadId":2,"allThreadsStopped":true}""");
        var afterSecondStopEvent = session.StopGeneration;
        await adapter.EventHandledAsync(session, "continued", """{"threadId":1}""");
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"step","threadId":1}""");
        var continuing = session.ContinueAsync(1);
        await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), "{}");
        await continuing.WaitAsync(Patience);
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"exception","threadId":1}""");
        await adapter.EventAsync("terminated");
        await session.WaitForStateAsync(DebugSessionState.Terminated);

        Assert.AreEqual(0L, beforeAnyStop);
        Assert.AreEqual(1L, afterSecondStopEvent);
        CollectionAssert.AreEqual(
            new[]
            {
                (DebugSessionState.Stopped, 1L),
                (DebugSessionState.Running, 2L),
                (DebugSessionState.Stopped, 3L),
                (DebugSessionState.Running, 4L),
                (DebugSessionState.Stopped, 5L),
                (DebugSessionState.Terminated, 6L),
            },
            observed);
        Assert.AreEqual(6L, session.StopGeneration);
    }

    [TestMethod]
    [DataRow("into", "stepIn", "StepInArguments")]
    [DataRow("over", "next", "NextArguments")]
    [DataRow("out", "stepOut", "StepOutArguments")]
    public async Task Step_SendsItsDapRequestForTheThread_AndTheSessionRunsUntilTheStepEnds(string operation, string command, string argumentsDefinition)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"breakpoint","threadId":3,"allThreadsStopped":true}""");

        var stepping = ResumeAsync(session, operation);
        var request = await adapter.ReceiveAsync();
        // "The debug adapter first sends the response and then a `stopped` event (with reason `step`)."
        await adapter.RespondAsync(request);
        var stepped = await stepping.WaitAsync(Patience);
        var stateWhileStepping = session.State;
        var generationWhileStepping = session.StopGeneration;
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"step","threadId":3,"allThreadsStopped":true}""");
        var stop = await session.WaitForStopAsync(stepped.Value.StopSequence, TimeSpan.Zero);

        Assert.AreEqual(command, request.Command);
        Assert.AreEqual("""{"threadId":3}""", request.Arguments.GetRawText());
        AssertMatchesSchema(argumentsDefinition, request.Arguments);
        Assert.AreEqual(new DebugResume(3, true, 1L), stepped.Value);
        Assert.AreEqual(DebugSessionState.Running, stateWhileStepping);
        Assert.AreEqual(2L, generationWhileStepping);
        Assert.AreEqual("step", stop.Value.Reason);
        Assert.AreEqual(3, stop.Value.ThreadId);
        Assert.AreEqual(2L, stop.Value.Sequence);
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        Assert.AreEqual(3L, session.StopGeneration);
    }

    [TestMethod]
    [DataRow("into", "stepIn", "StepInArguments", SteppingGranularity.Statement, "statement")]
    [DataRow("over", "next", "NextArguments", SteppingGranularity.Line, "line")]
    [DataRow("out", "stepOut", "StepOutArguments", SteppingGranularity.Instruction, "instruction")]
    public async Task Step_WithGranularityAndSingleThread_ForwardsBoth_AndTheOtherThreadStaysStopped(
        string operation, string command, string argumentsDefinition, SteppingGranularity granularity, string granularityName)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter, DapCapability.SupportsSteppingGranularity, DapCapability.SupportsSingleThreadExecutionRequests);
        await session.ListThreadsWithAsync(adapter, TwoThreads);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);

        var stepping = ResumeAsync(session, operation, 1, singleThread: true, granularity);
        var request = await adapter.ReceiveAsync();
        await adapter.RespondAsync(request);
        var stepped = await stepping.WaitAsync(Patience);
        var stateWhileStepping = session.State;
        var threadsWhileStepping = session.Threads;
        var generationWhileStepping = session.StopGeneration;
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"step","threadId":1}""");

        Assert.AreEqual(command, request.Command);
        Assert.AreEqual($$"""{"threadId":1,"singleThread":true,"granularity":"{{granularityName}}"}""", request.Arguments.GetRawText());
        AssertMatchesSchema(argumentsDefinition, request.Arguments);
        CollectionAssert.Contains(
            DapSpec.Definitions.GetProperty("SteppingGranularity").GetProperty("enum").EnumerateArray().Select(value => value.GetString()).ToList(),
            granularityName);
        Assert.AreEqual(new DebugResume(1, false, 1L), stepped.Value);
        Assert.AreEqual(DebugSessionState.Stopped, stateWhileStepping);
        AssertThreads(threadsWhileStepping, new DebugThread(1, "main", false), new DebugThread(2, "worker", true));
        Assert.AreEqual(2L, generationWhileStepping);
        AssertThreads(session.Threads, new DebugThread(1, "main", true), new DebugThread(2, "worker", true));
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        Assert.AreEqual(2L, session.StopGeneration);
        Assert.AreEqual(2L, session.StopSequence);
    }

    [TestMethod]
    [DataRow("continue", true, null, "singleThread", DapCapability.SupportsSingleThreadExecutionRequests)]
    [DataRow("over", true, null, "singleThread", DapCapability.SupportsSingleThreadExecutionRequests)]
    [DataRow("into", false, SteppingGranularity.Instruction, "granularity", DapCapability.SupportsSteppingGranularity)]
    [DataRow("out", false, SteppingGranularity.Statement, "granularity", DapCapability.SupportsSteppingGranularity)]
    public async Task ResumeRequest_OptionTheAdapterDoesNotSupport_IsRejectedAndNeverSent(
        string operation, bool singleThread, SteppingGranularity? granularity, string option, string capability)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);

        var rejected = await ResumeAsync(session, operation, 1, singleThread, granularity);
        var plain = ResumeAsync(session, operation, 1);
        var request = await adapter.ReceiveAsync();
        await adapter.RespondAsync(request, "{}");
        var sent = await plain.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Unsupported, rejected.Error!.Code);
        Assert.AreEqual("capability_missing", rejected.Error.Details!["reason"]);
        Assert.AreEqual(option, rejected.Error.Details["option"]);
        Assert.AreEqual(capability, rejected.Error.Details["capability"]);
        Assert.AreEqual(request.Command, rejected.Error.Details["command"]);
        // The same request without the option is the first thing the adapter sees after the start.
        Assert.AreEqual(4, request.Seq);
        Assert.AreEqual("""{"threadId":1}""", request.Arguments.GetRawText());
        Assert.IsTrue(sent.IsSuccess, sent.ToString());
    }

    [TestMethod]
    [DataRow("continue")]
    [DataRow("into")]
    [DataRow("over")]
    [DataRow("out")]
    public async Task ResumeRequest_ForARunningThread_IsRejectedAndNeverSent(string operation)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);

        var whileRunning = await ResumeAsync(session, operation, 1);
        // Only thread 1 stops; thread 2 keeps running.
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"breakpoint","threadId":1}""");
        var runningThread = await ResumeAsync(session, operation, 2);
        var stoppedThread = ResumeAsync(session, operation, 1);
        var request = await adapter.ReceiveAsync();
        await adapter.RespondAsync(request, "{}");
        var sent = await stoppedThread.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, whileRunning.Error!.Code);
        Assert.AreEqual("illegal_in_state", whileRunning.Error.Details!["reason"]);
        Assert.AreEqual("running", whileRunning.Error.Details["state"]);
        Assert.AreEqual(ErrorCodes.InvalidState, runningThread.Error!.Code);
        Assert.AreEqual("thread_running", runningThread.Error.Details!["reason"]);
        Assert.AreEqual("2", runningThread.Error.Details["threadId"]);
        Assert.AreEqual(request.Command, runningThread.Error.Details["command"]);
        // The stopped thread may be resumed, and that request is the first the adapter sees after the start.
        Assert.AreEqual(4, request.Seq);
        Assert.AreEqual(1, request.Arguments.GetProperty("threadId").GetInt32());
        Assert.IsTrue(sent.IsSuccess, sent.ToString());
    }

    [TestMethod]
    public async Task WaitForStopAsync_StopsThatArrivedBetweenCalls_AreHandedOutInOrder()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        // Both stops happen while nobody is waiting.
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"breakpoint","description":"Paused on breakpoint","threadId":1,"allThreadsStopped":true,"hitBreakpointIds":[4,7]}""");
        await adapter.EventHandledAsync(session, "continued", """{"threadId":1}""");
        await adapter.EventHandledAsync(session, "stopped", """{"reason":"exception","text":"NullReferenceException","threadId":2,"preserveFocusHint":true}""");

        var first = await session.WaitForStopAsync(0, TimeSpan.Zero);
        var second = await session.WaitForStopAsync(first.Value.Sequence, TimeSpan.Zero);
        var third = await session.WaitForStopAsync(second.Value.Sequence, TimeSpan.Zero);

        Assert.AreEqual(1L, first.Value.Sequence);
        Assert.AreEqual("breakpoint", first.Value.Reason);
        Assert.AreEqual("Paused on breakpoint", first.Value.Description);
        Assert.AreEqual(1, first.Value.ThreadId);
        Assert.IsTrue(first.Value.AllThreadsStopped);
        Assert.IsFalse(first.Value.PreserveFocusHint);
        Assert.IsNull(first.Value.Text);
        CollectionAssert.AreEqual(new[] { 4, 7 }, first.Value.HitBreakpointIds.ToArray());
        Assert.AreEqual(1L, first.Value.StopGeneration);
        Assert.AreEqual(2L, second.Value.Sequence);
        Assert.AreEqual("exception", second.Value.Reason);
        Assert.AreEqual("NullReferenceException", second.Value.Text);
        Assert.AreEqual(2, second.Value.ThreadId);
        Assert.IsFalse(second.Value.AllThreadsStopped);
        Assert.IsTrue(second.Value.PreserveFocusHint);
        Assert.IsEmpty(second.Value.HitBreakpointIds);
        Assert.AreEqual(session.StopGeneration, second.Value.StopGeneration);
        Assert.AreEqual(ErrorCodes.Timeout, third.Error!.Code);
        Assert.AreEqual("stop_timeout", third.Error.Details!["reason"]);
        Assert.AreEqual(2L, session.StopSequence);
    }

    [TestMethod]
    public async Task WaitForStopAsync_NoStopYet_CompletesEveryWaiterWithTheNextStop()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);

        var waiting = session.WaitForStopAsync(session.StopSequence, Patience);
        var alsoWaiting = session.WaitForStopAsync(0, Timeout.InfiniteTimeSpan);
        await adapter.FlushAsync(session);
        var completedBeforeTheStop = waiting.IsCompleted || alsoWaiting.IsCompleted;
        await adapter.EventAsync("stopped", """{"reason":"entry"}""");
        var stop = await waiting.WaitAsync(Patience);
        var sameStop = await alsoWaiting.WaitAsync(Patience);

        Assert.IsFalse(completedBeforeTheStop);
        Assert.AreEqual(1L, stop.Value.Sequence);
        Assert.AreEqual("entry", stop.Value.Reason);
        // No thread is named: the stop concerns the whole debuggee.
        Assert.IsNull(stop.Value.ThreadId);
        Assert.IsTrue(stop.Value.AllThreadsStopped);
        Assert.AreSame(stop.Value, sameStop.Value);
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        Assert.AreEqual(session.StopGeneration, stop.Value.StopGeneration);
    }

    [TestMethod]
    public async Task WaitForStopAsync_NoStopWithinTheTimeout_TimesOutAndConsumesNothing()
    {
        var time = new FakeTimeProvider();
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter, new DebugSessionOptions { Time = time });

        var waiting = session.WaitForStopAsync(0, TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromMilliseconds(4999));
        var completedEarly = waiting.IsCompleted;
        time.Advance(TimeSpan.FromMilliseconds(1));
        var timedOut = await waiting.WaitAsync(Patience);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);
        var afterwards = await session.WaitForStopAsync(0, TimeSpan.FromSeconds(5));

        Assert.IsFalse(completedEarly);
        Assert.AreEqual(ErrorCodes.Timeout, timedOut.Error!.Code);
        Assert.AreEqual("stop_timeout", timedOut.Error.Details!["reason"]);
        Assert.AreEqual("The debuggee did not stop within 5 s.", timedOut.Error.Message);
        Assert.AreEqual(1L, afterwards.Value.Sequence);
    }

    [TestMethod]
    public async Task WaitForStopAsync_Cancelled_ReturnsCancelledAndConsumesNothing()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        using var cancellation = new CancellationTokenSource();

        var waiting = session.WaitForStopAsync(0, Timeout.InfiniteTimeSpan, cancellation.Token);
        await adapter.FlushAsync(session);
        var completedEarly = waiting.IsCompleted;
        await cancellation.CancelAsync();
        var cancelled = await waiting.WaitAsync(Patience);
        var alreadyCancelled = await session.WaitForStopAsync(0, Timeout.InfiniteTimeSpan, cancellation.Token).WaitAsync(Patience);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);
        // A stop that has arrived needs no waiting, so the cancelled token does not hide it.
        var arrived = await session.WaitForStopAsync(0, Timeout.InfiniteTimeSpan, cancellation.Token).WaitAsync(Patience);

        Assert.IsFalse(completedEarly);
        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error!.Code);
        Assert.AreEqual(ErrorCodes.Cancelled, alreadyCancelled.Error!.Code);
        Assert.AreEqual(1L, arrived.Value.Sequence);
    }

    [TestMethod]
    [DataRow("terminated-event")]
    [DataRow("adapter-exit")]
    [DataRow("adapter-crash")]
    [DataRow("disconnect-request")]
    [DataRow("dispose")]
    public async Task WaitForStopAsync_SessionEnds_FailsWithInvalidStateAtOnce(string ending)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);
        await adapter.EventHandledAsync(session, "continued", """{"threadId":1}""");

        var waiting = session.WaitForStopAsync(session.StopSequence, Timeout.InfiniteTimeSpan);
        switch (ending)
        {
            case "terminated-event":
                await adapter.EventAsync("terminated");
                break;
            case "adapter-exit":
                adapter.Disconnect();
                break;
            case "adapter-crash":
                adapter.Abort();
                break;
            case "disconnect-request":
                var disconnecting = session.RequestAsync("disconnect");
                await adapter.RespondAsync(await adapter.ReceiveAsync("disconnect"));
                await disconnecting.WaitAsync(Patience);
                break;
            default:
                await session.DisposeAsync();
                break;
        }

        var ended = await waiting.WaitAsync(Patience);
        var afterwards = await session.WaitForStopAsync(session.StopSequence, Timeout.InfiniteTimeSpan).WaitAsync(Patience);
        // Not even a stop that did arrive is handed out once the session is over: nothing can be inspected.
        var earlierStop = await session.WaitForStopAsync(0, Timeout.InfiniteTimeSpan).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, ended.Error!.Code);
        Assert.AreEqual("session_terminated", ended.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidState, afterwards.Error!.Code);
        Assert.AreEqual("session_terminated", afterwards.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidState, earlierStop.Error!.Code);
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    public async Task WaitForStopAsync_CursorOlderThanTheRetainedStops_YieldsTheOldestRetained()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        const int total = DebugSession.StopHistoryLimit + 3;
        for (var index = 0; index < total; index++)
        {
            await adapter.EventAsync("stopped", """{"reason":"step","threadId":1}""");
        }

        await adapter.FlushAsync(session);
        var oldest = await session.WaitForStopAsync(0, TimeSpan.Zero);
        var next = await session.WaitForStopAsync(oldest.Value.Sequence, TimeSpan.Zero);
        var latest = await session.WaitForStopAsync(total - 1, TimeSpan.Zero);
        var beyond = await session.WaitForStopAsync(total, TimeSpan.Zero);

        Assert.AreEqual(4L, oldest.Value.Sequence);
        Assert.AreEqual(5L, next.Value.Sequence);
        Assert.AreEqual((long)total, latest.Value.Sequence);
        Assert.AreEqual((long)total, session.StopSequence);
        Assert.AreEqual(ErrorCodes.Timeout, beyond.Error!.Code);
        // One suspension throughout: repeated stop events do not start a new generation.
        Assert.AreEqual(1L, session.StopGeneration);
    }

    [TestMethod]
    [DataRow(-1L, 0, "unknown_sequence")]
    [DataRow(2L, 0, "unknown_sequence")]
    [DataRow(0L, -5, "invalid_timeout")]
    public async Task WaitForStopAsync_CursorOrTimeoutThatCannotBeMet_IsAnInvalidArgument(long afterSequence, int timeoutSeconds, string reason)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StartedAsync(adapter);
        await adapter.EventHandledAsync(session, "stopped", BreakpointOnThread1);

        var result = await session.WaitForStopAsync(afterSequence, TimeSpan.FromSeconds(timeoutSeconds)).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual(reason, result.Error.Details!["reason"]);
    }

    private static Task<OperationResult<DebugResume>> ResumeAsync(
        DebugSession session, string operation, int? threadId = null, bool singleThread = false, SteppingGranularity? granularity = null) =>
        operation switch
        {
            "continue" => session.ContinueAsync(threadId, singleThread),
            "into" => session.StepInAsync(threadId, singleThread, granularity),
            "over" => session.StepOverAsync(threadId, singleThread, granularity),
            "out" => session.StepOutAsync(threadId, singleThread, granularity),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

    /// <summary>
    /// The arguments carry only properties the vendored DAP schema defines for <paramref name="definition"/>, and
    /// every property it requires.
    /// </summary>
    private static void AssertMatchesSchema(string definition, JsonElement arguments)
    {
        var properties = DapSpec.Properties(definition);
        foreach (var property in arguments.EnumerateObject())
        {
            Assert.IsTrue(properties.TryGetProperty(property.Name, out _), $"{definition} has no property '{property.Name}'.");
        }

        foreach (var required in DapSpec.Required(definition))
        {
            Assert.IsTrue(arguments.TryGetProperty(required, out _), $"{definition} requires '{required}'.");
        }
    }
}
