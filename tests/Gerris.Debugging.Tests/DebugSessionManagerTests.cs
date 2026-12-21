using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Tests.Spec;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.ManagerTesting;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// The process boundary of a <see cref="DebugSessionManager"/> under test: one <see cref="FakeDebugAdapter"/> per
/// configuration name, and a record of which adapters were started and released, in order.
/// </summary>
internal sealed class FakeAdapterHost : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, FakeDebugAdapter> _adapters = new(StringComparer.Ordinal);
    private readonly List<string> _started = [];
    private readonly List<string> _released = [];

    public FakeAdapterHost(DebugSessionOptions? options = null, TimeSpan? disconnectTimeout = null)
    {
        Manager = new DebugSessionManager(StartAsync, options, disconnectTimeout);
    }

    public DebugSessionManager Manager { get; }

    /// <summary>Configuration names in the order their adapters were asked for.</summary>
    public List<string> Started
    {
        get
        {
            lock (_gate)
            {
                return [.. _started];
            }
        }
    }

    /// <summary>Configuration names in the order their adapters were released.</summary>
    public List<string> Released
    {
        get
        {
            lock (_gate)
            {
                return [.. _released];
            }
        }
    }

    /// <summary>Installs the adapter for the configuration called <paramref name="configurationName"/>.</summary>
    public FakeDebugAdapter Add(string configurationName)
    {
        var adapter = new FakeDebugAdapter();
        lock (_gate)
        {
            _adapters.Add(configurationName, adapter);
        }

        return adapter;
    }

    public ValueTask<OperationResult<DebugAdapterConnection>> StartAsync(DebugConfiguration configuration, CancellationToken cancellationToken)
    {
        var name = configuration.Name;
        FakeDebugAdapter? adapter;
        lock (_gate)
        {
            _started.Add(name);
            _adapters.TryGetValue(name, out adapter);
        }

        if (adapter is null)
        {
            return ValueTask.FromResult(OperationResult<DebugAdapterConnection>.Failure(ErrorCodes.ProviderUnavailable, $"No debug adapter is installed for '{name}'."));
        }

        return ValueTask.FromResult(OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput, () =>
        {
            lock (_gate)
            {
                _released.Add(name);
            }

            return ValueTask.CompletedTask;
        })));
    }

    /// <summary>Every adapter exits first, so that no session waits for an answer to its disconnect.</summary>
    public async ValueTask DisposeAsync()
    {
        FakeDebugAdapter[] adapters;
        lock (_gate)
        {
            adapters = [.. _adapters.Values];
        }

        foreach (var adapter in adapters)
        {
            adapter.Disconnect();
        }

        await Manager.DisposeAsync().AsTask().WaitAsync(Patience);
    }
}

/// <summary>Shared arrangement for session manager tests.</summary>
internal static class ManagerTesting
{
    public const string ConfigurationDone = """{"supportsConfigurationDoneRequest":true}""";

    public static DebugConfiguration Config(string name) =>
        DebugConfiguration.Parse($$"""{"name":"{{name}}","type":"fake","request":"launch","program":"/work/{{name}}"}""", Catalog).Value;

    /// <summary>
    /// Plays the adapter side of a complete start (as <see cref="SessionTesting.StartWithAsync"/> does), from the
    /// initialize request on; <paramref name="initialize"/> is that request when the test has already taken it.
    /// </summary>
    public static async Task PlayStartAsync(this FakeDebugAdapter adapter, FakeRequest? initialize = null)
    {
        await adapter.RespondAsync(initialize ?? await adapter.ReceiveAsync("initialize"), ConfigurationDone);
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
    }

    public static async Task<ManagedDebugSession> StartSessionAsync(this DebugSessionManager manager, FakeDebugAdapter adapter, string name)
    {
        var starting = manager.StartAsync(Config(name));
        await adapter.PlayStartAsync();
        var started = await starting.WaitAsync(Patience);
        Assert.IsTrue(started.IsSuccess, started.ToString());
        return started.Value;
    }

    /// <summary>The adapter answers the disconnect request that ends its session.</summary>
    public static async Task<FakeRequest> AnswerDisconnectAsync(this FakeDebugAdapter adapter)
    {
        var disconnect = await adapter.ReceiveAsync("disconnect");
        await adapter.RespondAsync(disconnect);
        return disconnect;
    }

    /// <summary>The session answers a <c>threads</c> request through <paramref name="adapter"/>: it is alive and it is that adapter's.</summary>
    public static async Task<string> ThreadsAsync(this ManagedDebugSession session, FakeDebugAdapter adapter, string threadName)
    {
        var asking = session.Session.RequestAsync("threads");
        var request = await adapter.ReceiveAsync();
        Assert.AreEqual("threads", request.Command, $"Unexpected request: {request.Raw}");
        await adapter.RespondAsync(request, $$"""{"threads":[{"id":1,"name":"{{threadName}}"}]}""");
        var answer = await asking.WaitAsync(Patience);
        Assert.IsTrue(answer.IsSuccess, answer.ToString());
        return answer.Value.GetProperty("threads")[0].GetProperty("name").GetString()!;
    }

    /// <summary>Completes when <paramref name="condition"/> holds (now or after a later change of the manager).</summary>
    public static async Task WaitUntilAsync(this DebugSessionManager manager, Func<bool> condition)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            if (condition())
            {
                reached.TrySetResult();
            }
        }

        manager.Changed += OnChanged;
        try
        {
            if (!condition())
            {
                await reached.Task.WaitAsync(Patience);
            }
        }
        finally
        {
            manager.Changed -= OnChanged;
        }
    }

    public static List<string> Describe(this DebugSessionManager manager) =>
        [.. manager.List().Select(s => $"{s.Id} {s.Session.Configuration.Name} {s.Session.State}")];
}

/// <summary>G-181: two fake adapters run independently; terminating one does not stop the other.</summary>
[TestClass]
public sealed class DebugSessionManagerTests
{
    [TestMethod]
    public async Task StartAsync_TwoAdapters_RunAsIndependentSessionsWithStableIds()
    {
        await using var host = new FakeAdapterHost();
        var backendAdapter = host.Add("Backend");
        var frontendAdapter = host.Add("Frontend");
        var manager = host.Manager;

        // Both start at once; the frontend's adapter finishes while the backend's has not answered anything yet.
        var startingBackend = manager.StartAsync(Config("Backend"));
        var startingFrontend = manager.StartAsync(Config("Frontend"));
        var backendInitialize = await backendAdapter.ReceiveAsync("initialize");
        await frontendAdapter.PlayStartAsync();
        var frontend = (await startingFrontend.WaitAsync(Patience)).Value;
        var whileBackendStarts = manager.Describe();
        await backendAdapter.PlayStartAsync(backendInitialize);
        var backend = (await startingBackend.WaitAsync(Patience)).Value;

        // The backend hits a breakpoint; the frontend keeps running, and each session talks to its own adapter.
        await backendAdapter.StopAsync(backend.Session);
        var frontendThread = await frontend.ThreadsAsync(frontendAdapter, "ui");
        var backendThread = await backend.ThreadsAsync(backendAdapter, "worker");

        CollectionAssert.AreEqual(new[] { "debug-1 Backend Starting", "debug-2 Frontend Running" }, whileBackendStarts);
        CollectionAssert.AreEqual(new[] { "debug-1 Backend Stopped", "debug-2 Frontend Running" }, manager.Describe());
        Assert.AreEqual("ui", frontendThread);
        Assert.AreEqual("worker", backendThread);
        Assert.AreSame(backend.Session, manager.Get("debug-1").Value.Session);
        Assert.AreSame(frontend.Session, manager.Get("debug-2").Value.Session);
        Assert.AreEqual("/work/Frontend", frontend.Session.Configuration.Arguments.GetProperty("program").GetString());
        CollectionAssert.AreEqual(new[] { "Backend", "Frontend" }, host.Started);
        Assert.IsEmpty(host.Released);
        // The first session started is the active one until another is chosen.
        Assert.AreEqual("debug-1", manager.Active!.Id);
    }

    [TestMethod]
    public async Task TerminateAsync_OneSession_DisconnectsOnlyItsAdapterAndTheOtherKeepsRunning()
    {
        await using var host = new FakeAdapterHost();
        var backendAdapter = host.Add("Backend");
        var frontendAdapter = host.Add("Frontend");
        var manager = host.Manager;
        var backend = await manager.StartSessionAsync(backendAdapter, "Backend");
        var frontend = await manager.StartSessionAsync(frontendAdapter, "Frontend");

        var terminating = manager.TerminateAsync(backend.Id);
        var disconnect = await backendAdapter.AnswerDisconnectAsync();
        var terminated = await terminating.WaitAsync(Patience);
        // The next thing the frontend's adapter hears is this request: it was never asked to disconnect.
        var frontendThread = await frontend.ThreadsAsync(frontendAdapter, "ui");
        var gone = manager.Get(backend.Id);
        var again = await manager.TerminateAsync(backend.Id).WaitAsync(Patience);
        var activated = manager.Activate(backend.Id);

        Assert.IsTrue(terminated.IsSuccess, terminated.ToString());
        // Contract (DisconnectRequest of the vendored schema): `arguments` is optional, and none are sent, which
        // leaves the adapter its default (terminate a launched debuggee, leave an attached one running).
        var required = DapSpec.Message("DisconnectRequest").GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        CollectionAssert.DoesNotContain(required, "arguments");
        Assert.AreEqual(JsonValueKind.Undefined, disconnect.Arguments.ValueKind, disconnect.Raw);
        Assert.AreEqual(DebugSessionState.Terminated, backend.Session.State);
        CollectionAssert.AreEqual(new[] { "Backend" }, host.Released);
        Assert.AreEqual("ui", frontendThread);
        CollectionAssert.AreEqual(new[] { "debug-2 Frontend Running" }, manager.Describe());
        // The terminated session was the active one; the remaining session takes over.
        Assert.AreEqual(frontend.Id, manager.Active!.Id);
        Assert.AreEqual(ErrorCodes.NotFound, gone.Error!.Code);
        Assert.AreEqual("unknown_session", gone.Error.Details!["reason"]);
        Assert.AreEqual(backend.Id, gone.Error.Details["sessionId"]);
        Assert.AreEqual(ErrorCodes.NotFound, again.Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, activated.Error!.Code);
    }

    [TestMethod]
    public async Task TerminateAsync_AdapterDoesNotAnswerDisconnect_ReleasesTheAdapterWhenTheTimeoutPasses()
    {
        var time = new FakeTimeProvider();
        await using var host = new FakeAdapterHost(new DebugSessionOptions { Time = time }, TimeSpan.FromSeconds(2));
        var adapter = host.Add("Hung");
        var manager = host.Manager;
        var session = await manager.StartSessionAsync(adapter, "Hung");

        var terminating = manager.TerminateAsync(session.Id);
        await adapter.ReceiveAsync("disconnect");
        time.Advance(TimeSpan.FromMilliseconds(1999));
        var completedEarly = terminating.IsCompleted;
        var releasedEarly = host.Released;
        time.Advance(TimeSpan.FromMilliseconds(1));
        var terminated = await terminating.WaitAsync(Patience);

        Assert.IsFalse(completedEarly);
        Assert.IsEmpty(releasedEarly);
        Assert.IsTrue(terminated.IsSuccess, terminated.ToString());
        CollectionAssert.AreEqual(new[] { "Hung" }, host.Released);
        Assert.AreEqual(DebugSessionState.Terminated, session.Session.State);
        Assert.IsEmpty(manager.List());
    }

    [TestMethod]
    public async Task TerminateAsync_WhileTheSessionIsStarting_FailsTheStartAndReleasesTheAdapter()
    {
        await using var host = new FakeAdapterHost();
        var adapter = host.Add("Slow");
        var manager = host.Manager;

        var starting = manager.StartAsync(Config("Slow"));
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), ConfigurationDone);
        await adapter.ReceiveAsync("launch");
        // The session is addressable while it starts: the adapter never gets as far as answering launch.
        var listed = manager.Describe();
        var terminating = manager.TerminateAsync("debug-1");
        await adapter.AnswerDisconnectAsync();
        var terminated = await terminating.WaitAsync(Patience);
        var started = await starting.WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "debug-1 Slow Starting" }, listed);
        Assert.IsTrue(terminated.IsSuccess, terminated.ToString());
        Assert.AreEqual(ErrorCodes.Cancelled, started.Error!.Code);
        Assert.AreEqual("terminated", started.Error.Details!["reason"]);
        CollectionAssert.AreEqual(new[] { "Slow" }, host.Released);
        Assert.IsEmpty(manager.List());
        Assert.IsNull(manager.Active);
    }

    [TestMethod]
    public async Task AdapterExit_OfOneSession_RemovesItReleasesItsAdapterAndLeavesTheOther()
    {
        await using var host = new FakeAdapterHost();
        var backendAdapter = host.Add("Backend");
        var frontendAdapter = host.Add("Frontend");
        var manager = host.Manager;
        var backend = await manager.StartSessionAsync(backendAdapter, "Backend");
        var frontend = await manager.StartSessionAsync(frontendAdapter, "Frontend");
        var activated = manager.Activate(frontend.Id);
        var activeBefore = manager.Active!.Id;

        // The frontend's adapter crashes.
        frontendAdapter.Abort();
        await manager.WaitUntilAsync(() => manager.List().Count == 1);
        var backendThread = await backend.ThreadsAsync(backendAdapter, "worker");

        Assert.IsTrue(activated.IsSuccess, activated.ToString());
        Assert.AreEqual(frontend.Id, activeBefore);
        Assert.AreEqual(DebugSessionState.Terminated, frontend.Session.State);
        CollectionAssert.AreEqual(new[] { "Frontend" }, host.Released);
        CollectionAssert.AreEqual(new[] { "debug-1 Backend Running" }, manager.Describe());
        Assert.AreEqual("worker", backendThread);
        Assert.AreEqual(ErrorCodes.NotFound, manager.Get(frontend.Id).Error!.Code);
        Assert.AreEqual(backend.Id, manager.Active!.Id);
    }

    [TestMethod]
    public async Task TerminatedEvent_EndsTheSession_TheAdapterIsToldToDisconnectAndReleased()
    {
        await using var host = new FakeAdapterHost();
        var adapter = host.Add("Short");
        var manager = host.Manager;
        var session = await manager.StartSessionAsync(adapter, "Short");

        // The debuggee ran to completion: the adapter reports it and stays up until it is told to disconnect.
        await adapter.EventAsync("terminated");
        await adapter.AnswerDisconnectAsync();
        await manager.WaitUntilAsync(() => manager.List().Count == 0);

        Assert.AreEqual(DebugSessionState.Terminated, session.Session.State);
        CollectionAssert.AreEqual(new[] { "Short" }, host.Released);
        Assert.IsNull(manager.Active);
    }

    [TestMethod]
    public async Task StartAsync_FailedStarts_ReleaseTheirAdapterLeaveNoSessionAndNeverReuseAnId()
    {
        await using var host = new FakeAdapterHost();
        var brokenAdapter = host.Add("Broken");
        var goodAdapter = host.Add("Good");
        var manager = host.Manager;

        // No adapter can be started for the first configuration; the second one's adapter refuses to launch.
        var unavailable = await manager.StartAsync(Config("Missing")).WaitAsync(Patience);
        var starting = manager.StartAsync(Config("Broken"));
        await brokenAdapter.RespondAsync(await brokenAdapter.ReceiveAsync("initialize"), ConfigurationDone);
        await brokenAdapter.FailAsync(await brokenAdapter.ReceiveAsync("launch"), "program not found");
        var refused = await starting.WaitAsync(Patience);
        var afterFailures = manager.Describe();
        var activeAfterFailures = manager.Active;
        var releasedAfterFailures = host.Released;
        var good = await manager.StartSessionAsync(goodAdapter, "Good");

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, unavailable.Error!.Code);
        Assert.AreEqual(ErrorCodes.ProviderFailure, refused.Error!.Code);
        Assert.AreEqual("program not found", refused.Error.Message);
        Assert.IsEmpty(afterFailures);
        Assert.IsNull(activeAfterFailures);
        CollectionAssert.AreEqual(new[] { "Broken" }, releasedAfterFailures);
        Assert.AreEqual("debug-3", good.Id);
        Assert.AreEqual("debug-3", manager.Active!.Id);
    }

    [TestMethod]
    public async Task DisposeAsync_TerminatesEverySessionAndStartsNothingAfterwards()
    {
        await using var host = new FakeAdapterHost();
        var backendAdapter = host.Add("Backend");
        var frontendAdapter = host.Add("Frontend");
        host.Add("Late");
        var manager = host.Manager;
        var backend = await manager.StartSessionAsync(backendAdapter, "Backend");
        var frontend = await manager.StartSessionAsync(frontendAdapter, "Frontend");

        var disposing = manager.DisposeAsync().AsTask();
        // Both adapters are asked before either has answered: one slow adapter does not hold up the other.
        var backendDisconnect = await backendAdapter.ReceiveAsync("disconnect");
        var frontendDisconnect = await frontendAdapter.ReceiveAsync("disconnect");
        await frontendAdapter.RespondAsync(frontendDisconnect);
        await backendAdapter.RespondAsync(backendDisconnect);
        await disposing.WaitAsync(Patience);
        var late = await manager.StartAsync(Config("Late")).WaitAsync(Patience);

        Assert.AreEqual(DebugSessionState.Terminated, backend.Session.State);
        Assert.AreEqual(DebugSessionState.Terminated, frontend.Session.State);
        CollectionAssert.AreEquivalent(new[] { "Backend", "Frontend" }, host.Released);
        Assert.IsEmpty(manager.List());
        Assert.IsNull(manager.Active);
        Assert.AreEqual(ErrorCodes.InvalidState, late.Error!.Code);
        Assert.AreEqual("disposed", late.Error.Details!["reason"]);
        // No adapter was started for the refused session.
        CollectionAssert.AreEqual(new[] { "Backend", "Frontend" }, host.Started);
    }

    [TestMethod]
    public async Task DisposeAsync_WhileAnAdapterIsStillBeingStarted_ReleasesTheAdapterThatComesUpLate()
    {
        var adapter = new FakeDebugAdapter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var comesUp = new TaskCompletionSource<OperationResult<DebugAdapterConnection>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = 0;
        var manager = new DebugSessionManager(async (_, _) =>
        {
            entered.TrySetResult();
            return await comesUp.Task;
        });

        var starting = manager.StartAsync(Config("Slow"));
        await entered.Task.WaitAsync(Patience);
        var disposing = manager.DisposeAsync().AsTask();
        var disposedBeforeTheAdapterCameUp = disposing.IsCompleted;
        comesUp.SetResult(OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput, () =>
        {
            Interlocked.Increment(ref released);
            return ValueTask.CompletedTask;
        })));
        var started = await starting.WaitAsync(Patience);
        await disposing.WaitAsync(Patience);

        // Disposal waits for the adapter that is on its way, so that it cannot be left behind.
        Assert.IsFalse(disposedBeforeTheAdapterCameUp);
        Assert.AreEqual(ErrorCodes.Cancelled, started.Error!.Code);
        Assert.AreEqual("terminated", started.Error.Details!["reason"]);
        Assert.AreEqual(1, released);
        Assert.IsEmpty(manager.List());
    }

    [TestMethod]
    public async Task TerminateAllAsync_SessionStillStartingAndOneLive_EndsBothAndReleasesBothAdapters()
    {
        await using var host = new FakeAdapterHost();
        var live = host.Add("Live");
        var mute = host.Add("Mute");
        var manager = host.Manager;
        var running = await manager.StartSessionAsync(live, "Live");
        // The adapter gets the initialize request and never answers it: the session is still starting.
        var starting = manager.StartAsync(Config("Mute"));
        await mute.ReceiveAsync("initialize");

        var terminating = manager.TerminateAllAsync();
        await live.AnswerDisconnectAsync();
        await terminating.WaitAsync(Patience);
        var started = await starting.WaitAsync(Patience);

        Assert.IsEmpty(manager.List());
        Assert.AreEqual(DebugSessionState.Terminated, running.Session.State);
        Assert.AreEqual(ErrorCodes.Cancelled, started.Error!.Code);
        Assert.AreEqual("terminated", started.Error.Details!["reason"]);
        CollectionAssert.AreEquivalent(new[] { "Live", "Mute" }, host.Released);
    }

    [TestMethod]
    public async Task Events_SessionStartsAndEnds_PublishesRunningThenTerminatedWithSessionId()
    {
        await using var host = new FakeAdapterHost();
        var live = host.Add("Live");
        var manager = host.Manager;
        var running = await manager.StartSessionAsync(live, "Live");
        var ending = manager.TerminateAsync(running.Id);
        await live.AnswerDisconnectAsync();
        await ending.WaitAsync(Patience);

        var page = manager.Events.Read(0, 10);

        CollectionAssert.AreEqual(
            new[] { (running.Id, DebugSessionState.Running), (running.Id, DebugSessionState.Terminated) },
            page.Events.Select(e => (e.Payload.SessionId, e.Payload.State)).ToArray());
        Assert.AreEqual(page.Events[1].Sequence, page.NextCursor);
        Assert.IsEmpty(manager.Events.Read(page.NextCursor, 10).Events);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartProcess_RealProcess_ConnectsItsStdioDiscardsStderrAndDisposeEndsIt()
    {
        // 1 MB on stderr comes first: unless stderr is read, the child blocks on the full pipe and never gets to
        // print its process id.
        var started = DebugAdapterConnection.StartProcess(new ProcessSpec(FakeProcess.ExecutablePath, ["flood:1000000:err", "pid", "echo"]));
        Assert.IsTrue(started.IsSuccess, started.ToString());
        var connection = started.Value;
        Process? process = null;
        try
        {
            using var output = new StreamReader(connection.FromAdapter, leaveOpen: true);
            var pid = int.Parse((await output.ReadLineAsync().WaitAsync(Patience))!, CultureInfo.InvariantCulture);
            process = Process.GetProcessById(pid);
            await connection.ToAdapter.WriteAsync("ping\n"u8.ToArray());
            await connection.ToAdapter.FlushAsync();
            var echoed = await output.ReadLineAsync().WaitAsync(Patience);

            await connection.DisposeAsync().AsTask().WaitAsync(Patience);
            await process.WaitForExitAsync().WaitAsync(Patience);

            Assert.AreEqual("echo:ping", echoed);
            Assert.IsTrue(process.HasExited);
        }
        finally
        {
            await connection.DisposeAsync();
            process?.Dispose();
        }
    }
}
