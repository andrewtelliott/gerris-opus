using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>G-164/G-195: ending a debugging session obeys ownership, and every reference handed out before it is invalid.</summary>
[TestClass]
public sealed class DebugSessionStopTests
{
    private const string Terminating = """{"supportsConfigurationDoneRequest":true,"supportsTerminateRequest":true,"supportTerminateDebuggee":true}""";

    private static readonly DebugConfiguration Attached = DebugConfiguration.Parse("""{"name":"Attach","type":"fake","request":"attach","pid":42}""", Catalog).Value;

    [TestMethod]
    public async Task EndDebuggingAsync_LaunchedWithTerminateSupport_TerminatesThenDisconnectsAndTerminatesTheDebuggee()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Launch(), Terminating);

        var ending = session.EndDebuggingAsync(Patience);
        var terminate = await adapter.ReceiveAsync("terminate");
        await adapter.RespondAsync(terminate);
        await adapter.EventAsync("terminated");
        var disconnect = await adapter.ReceiveAsync("disconnect");
        await adapter.RespondAsync(disconnect);
        await ending.WaitAsync(Patience);

        Assert.AreEqual("""{"terminateDebuggee":true}""", disconnect.Arguments.GetRawText());
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    public async Task EndDebuggingAsync_TerminateAnsweredThenTerminatedEvent_DisconnectsOnlyAfterTheEvent()
    {
        // The timeout is never advanced, so the only thing that can send the disconnect is the terminated event.
        var time = new FakeTimeProvider();
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Launch(), Terminating, new DebugSessionOptions { Time = time });

        var ending = session.EndDebuggingAsync(TimeSpan.FromSeconds(2));
        await adapter.RespondAsync(await adapter.ReceiveAsync("terminate"));
        await adapter.EventAsync("terminated");
        var disconnect = await adapter.ReceiveAsync("disconnect");
        await adapter.RespondAsync(disconnect);
        await ending.WaitAsync(Patience);

        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    public async Task EndDebuggingAsync_TerminateAnsweredWithoutTerminatedEvent_EscalatesWithDisconnectAfterTheTimeout()
    {
        var time = new SignallingTimeProvider();
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Launch(), Terminating, new DebugSessionOptions { Time = time });

        var ending = session.EndDebuggingAsync(TimeSpan.FromSeconds(2));
        var terminate = await adapter.ReceiveAsync("terminate");
        time.ForgetTimers();
        await adapter.RespondAsync(terminate);
        // The answer is handled on another thread: the clock may only move once the wait for the event has its timer.
        await time.TimerCreatedAsync();
        time.Advance(TimeSpan.FromMilliseconds(1999));
        var completedEarly = ending.IsCompleted;
        time.Advance(TimeSpan.FromMilliseconds(1));
        var disconnect = await adapter.ReceiveAsync("disconnect");
        await adapter.RespondAsync(disconnect);
        await ending.WaitAsync(Patience);

        Assert.IsFalse(completedEarly);
        Assert.AreEqual("""{"terminateDebuggee":true}""", disconnect.Arguments.GetRawText());
    }

    [TestMethod]
    public async Task EndDebuggingAsync_TerminateAnsweredThenConnectionCloses_CompletesWithoutWaitingForTheTimeout()
    {
        var time = new FakeTimeProvider();
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Launch(), Terminating, new DebugSessionOptions { Time = time });

        var ending = session.EndDebuggingAsync(TimeSpan.FromSeconds(2));
        await adapter.RespondAsync(await adapter.ReceiveAsync("terminate"));
        adapter.Disconnect();
        await ending.WaitAsync(Patience);

        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    public async Task EndDebuggingAsync_LaunchedWithoutTerminateSupport_DisconnectsWithoutArgumentsAndNoTerminate()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Launch(), "{}");

        var ending = session.EndDebuggingAsync(Patience);
        var disconnect = await adapter.ReceiveAsync("disconnect");
        await adapter.RespondAsync(disconnect);
        await ending.WaitAsync(Patience);

        Assert.AreEqual(JsonValueKind.Undefined, disconnect.Arguments.ValueKind, disconnect.Raw);
        CollectionAssert.DoesNotContain(adapter.ReceivedCommands.ToList(), "terminate");
    }

    [TestMethod]
    public async Task EndDebuggingAsync_Attached_DisconnectsLeavingTheDebuggeeRunning()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Attached, Terminating);

        var ending = session.EndDebuggingAsync(Patience);
        var disconnect = await adapter.ReceiveAsync("disconnect");
        await adapter.RespondAsync(disconnect);
        await ending.WaitAsync(Patience);

        Assert.AreEqual("""{"terminateDebuggee":false}""", disconnect.Arguments.GetRawText());
        CollectionAssert.DoesNotContain(adapter.ReceivedCommands.ToList(), "terminate");
    }

    [TestMethod]
    public async Task EndDebuggingAsync_AdapterNeverAnswers_CompletesWithinTheTimeoutsAndInvalidatesTheFrames()
    {
        var time = new FakeTimeProvider();
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Launch(), Terminating, new DebugSessionOptions { Time = time });
        var frame = new StackFrameHandle(1, 1000, session.StopGeneration);

        var ending = session.EndDebuggingAsync(TimeSpan.FromSeconds(2));
        await adapter.ReceiveAsync("terminate");
        time.Advance(TimeSpan.FromMilliseconds(1999));
        var completedEarly = ending.IsCompleted;
        time.Advance(TimeSpan.FromMilliseconds(1));
        await adapter.ReceiveAsync("disconnect");
        time.Advance(TimeSpan.FromSeconds(2));
        await ending.WaitAsync(Patience);
        var stale = await session.ScopesAsync(frame);

        Assert.IsFalse(completedEarly);
        Assert.AreEqual(ErrorCodes.StaleVersion, stale.Error!.Code);
        Assert.AreEqual("stale_frame", stale.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task EndDebuggingAsync_DisconnectUnanswered_InvalidatesTheFrameReferencesBeforeTheAnswer()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Launch(), "{}");
        var frame = new StackFrameHandle(1, 1000, session.StopGeneration);

        var ending = session.EndDebuggingAsync(Patience);
        var disconnect = await adapter.ReceiveAsync("disconnect");
        var whilePending = await session.ScopesAsync(frame);
        await adapter.RespondAsync(disconnect);
        await ending.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.StaleVersion, whilePending.Error!.Code);
        Assert.AreEqual("stale_frame", whilePending.Error.Details!["reason"]);
    }

    /// <summary>A fake clock that signals each timer created on it, so that a test never advances past one not yet registered.</summary>
    private sealed class SignallingTimeProvider : FakeTimeProvider
    {
        private readonly SemaphoreSlim _created = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _created.Release();
            return timer;
        }

        public void ForgetTimers()
        {
            while (_created.Wait(0))
            {
            }
        }

        public async Task TimerCreatedAsync() => Assert.IsTrue(await _created.WaitAsync(Patience), "No timer was created.");
    }

    /// <summary>A session that has completed its initialize exchange and is stopped at a breakpoint.</summary>
    private static async Task<DebugSession> StoppedSessionAsync(FakeDebugAdapter adapter, DebugConfiguration configuration, string capabilities, DebugSessionOptions? options = null)
    {
        var session = NewSession(adapter, options, configuration);
        await session.HandshakeAsync(adapter, capabilities);
        await adapter.StopAsync(session);
        await adapter.FlushAsync(session);
        return session;
    }
}
