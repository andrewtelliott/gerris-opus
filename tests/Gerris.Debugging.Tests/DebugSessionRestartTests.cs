using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;
using Gerris.Debugging.Protocol;
using Gerris.TestKit;
using static Gerris.Debugging.Tests.ManagerTesting;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-164: a restart uses the adapter's <c>restart</c> when it supports it, and otherwise stops and starts again with the
/// same configuration (marked with <c>__restart</c>) and the same breakpoints.
/// </summary>
[TestClass]
public sealed class DebugSessionRestartTests
{
    private const string Main = "/work/main.c";
    private const string Util = "/work/util.c";
    private const string Restartable = """{"supportsConfigurationDoneRequest":true,"supportsRestartRequest":true}""";
    private const string NotRestartable = """{"supportsConfigurationDoneRequest":true}""";

    [TestMethod]
    public async Task RestartAsync_AdapterSupportsRestart_RestartsTheSameSessionWithTheRestartMarker()
    {
        await using var host = new QueuedAdapterHost();
        var adapter = host.Enqueue();
        var starting = host.Manager.StartAsync(Config());
        await PlayStartAsync(adapter, Restartable, breakpoints: false);
        var session = (await starting.WaitAsync(Patience)).Value;

        var restarting = host.Manager.RestartAsync(session.Id);
        var restart = await adapter.ReceiveAsync("restart");
        await adapter.RespondAsync(restart);
        var restarted = await restarting.WaitAsync(Patience);

        Assert.IsTrue(restarted.IsSuccess, restarted.ToString());
        Assert.AreEqual(session.Id, restarted.Value.Id);
        var launched = restart.Arguments.GetProperty("arguments");
        Assert.IsTrue(launched.GetProperty(DebugConfiguration.RestartArgument).GetBoolean());
        Assert.AreEqual("/work/app", launched.GetProperty("program").GetString());
        Assert.AreEqual(DebugSessionState.Running, session.Session.State);
        Assert.AreEqual(1, host.Started);
        Assert.AreEqual(0, host.Released);
    }

    [TestMethod]
    public async Task RestartAsync_WithoutRestartSupport_StartsANewSessionWithTheSameStoreAndFollowsIt()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        await using var host = new QueuedAdapterHost();
        var first = host.Enqueue();
        var second = host.Enqueue();
        var starting = host.Manager.StartAsync(Config(), store);
        await PlayStartAsync(first, NotRestartable, breakpoints: true);
        var session = (await starting.WaitAsync(Patience)).Value;

        var restarting = host.Manager.RestartAsync(session.Id);
        await first.AnswerDisconnectAsync();
        await PlayStartAsync(second, NotRestartable, breakpoints: true);
        var restarted = await restarting.WaitAsync(Patience);
        // Changes of the store after the restart reach the new session, which is the one debugging now.
        store.Add(Main, 9);
        var added = await second.ReceiveAsync("setBreakpoints");
        await second.RespondAsync(added, """{"breakpoints":[{"verified":true,"line":3},{"verified":true,"line":9}]}""");
        await second.FlushAsync(restarted.Value.Session);

        Assert.IsTrue(restarted.IsSuccess, restarted.ToString());
        Assert.AreNotEqual(session.Id, restarted.Value.Id);
        Assert.AreEqual(DebugSessionState.Terminated, session.Session.State);
        Assert.AreEqual(2, host.Started);
        Assert.AreEqual(1, host.Released);
        CollectionAssert.AreEqual(new[] { 3, 9 }, Lines(added));
    }

    [TestMethod]
    public async Task RestartAsync_UnknownSession_FailsAsUnknownSession()
    {
        await using var host = new QueuedAdapterHost();

        var restarted = await host.Manager.RestartAsync("debug-404").WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.NotFound, restarted.Error!.Code);
        Assert.AreEqual("unknown_session", restarted.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task RestartAsync_SecondCallWhileRestarting_FailsAsRestartingAndSendsNoSecondRestart()
    {
        await using var host = new QueuedAdapterHost();
        var adapter = host.Enqueue();
        var starting = host.Manager.StartAsync(Config());
        await PlayStartAsync(adapter, Restartable, breakpoints: false);
        var session = (await starting.WaitAsync(Patience)).Value;

        var first = host.Manager.RestartAsync(session.Id);
        var restart = await adapter.ReceiveAsync("restart");
        var second = await host.Manager.RestartAsync(session.Id).WaitAsync(Patience);
        await adapter.RespondAsync(restart);
        var restarted = await first.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, second.Error!.Code);
        Assert.AreEqual("restarting", second.Error.Details!["reason"]);
        Assert.IsTrue(restarted.IsSuccess, restarted.ToString());
        Assert.AreEqual(1, adapter.ReceivedCommands.Count(command => command == "restart"));
        Assert.AreEqual(1, host.Started);
    }

    [TestMethod]
    public async Task RestartAsync_ActiveSessionRestartedWhileAnotherRuns_TheNewSessionBecomesActive()
    {
        await using var host = new QueuedAdapterHost();
        var first = host.Enqueue();
        var second = host.Enqueue();
        var third = host.Enqueue();
        var firstStart = host.Manager.StartAsync(Config());
        await PlayStartAsync(first, NotRestartable, breakpoints: false);
        var active = (await firstStart.WaitAsync(Patience)).Value;
        var secondStart = host.Manager.StartAsync(Config());
        await PlayStartAsync(second, NotRestartable, breakpoints: false);
        await secondStart.WaitAsync(Patience);
        Assert.AreEqual(active.Id, host.Manager.Active?.Id);

        var restarting = host.Manager.RestartAsync(active.Id);
        await first.AnswerDisconnectAsync();
        await PlayStartAsync(third, NotRestartable, breakpoints: false);
        var restarted = await restarting.WaitAsync(Patience);

        Assert.IsTrue(restarted.IsSuccess, restarted.ToString());
        Assert.AreEqual(restarted.Value.Id, host.Manager.Active?.Id);
    }

    [TestMethod]
    public async Task RestartAsync_SessionListedButStillStarting_FailsAsStartingAndStartsNothing()
    {
        await using var host = new QueuedAdapterHost();
        var adapter = host.Enqueue();
        var starting = host.Manager.StartAsync(Config());
        await adapter.ReceiveAsync("initialize");

        var restarted = await host.Manager.RestartAsync("debug-1").WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, restarted.Error!.Code);
        Assert.AreEqual("starting", restarted.Error.Details!["reason"]);
        Assert.AreEqual(1, host.Started);
    }

    [TestMethod]
    public async Task RestartAsync_SessionNotYetConnected_FailsAsUnknownSession()
    {
        var never = new TaskCompletionSource<OperationResult<DebugAdapterConnection>>();
        await using var manager = new DebugSessionManager((_, cancellationToken) => new ValueTask<OperationResult<DebugAdapterConnection>>(never.Task.WaitAsync(cancellationToken)));
        var starting = manager.StartAsync(Config());

        var restarted = await manager.RestartAsync("debug-1").WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.NotFound, restarted.Error!.Code);
        Assert.AreEqual("unknown_session", restarted.Error.Details!["reason"]);
    }

    [TestMethod]
    public void ForRestart_RestartedTwice_MarkerAppearsOnceAndTheArgumentsStay()
    {
        var once = Config().ForRestart();
        var twice = once.ForRestart();

        Assert.AreEqual(1, twice.Arguments.EnumerateObject().Count(p => p.NameEquals(DebugConfiguration.RestartArgument)));
        Assert.IsTrue(twice.Arguments.GetProperty(DebugConfiguration.RestartArgument).GetBoolean());
        Assert.AreEqual("/work/app", twice.Arguments.GetProperty("program").GetString());
        Assert.AreEqual(Config().Name, twice.Name);
    }

    private static DebugConfiguration Config() => DebugConfiguration.Parse("""{"name":"App","type":"fake","request":"launch","program":"/work/app"}""", Catalog).Value;

    /// <summary>
    /// The adapter side of a complete start with the given capabilities; with <paramref name="breakpoints"/>, the
    /// breakpoint at line 3 of <c>main.c</c> is set before <c>configurationDone</c>.
    /// </summary>
    private static async Task PlayStartAsync(FakeDebugAdapter adapter, string capabilities, bool breakpoints)
    {
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), capabilities);
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        if (breakpoints)
        {
            var set = await adapter.ReceiveAsync("setBreakpoints");
            await adapter.RespondAsync(set, """{"breakpoints":[{"verified":true,"line":3}]}""");
        }

        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
    }

    /// <summary>The line numbers of a <c>setBreakpoints</c> request, in the order sent.</summary>
    private static int[] Lines(FakeRequest request) =>
        [.. request.Arguments.GetProperty("breakpoints").EnumerateArray().Select(b => b.GetProperty("line").GetInt32())];

    /// <summary>
    /// A manager whose adapters are the ones queued by <see cref="Enqueue"/>, in the order their sessions start, so that
    /// a restart gets an adapter of its own. Counts the adapters started and released.
    /// </summary>
    private sealed class QueuedAdapterHost : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly Queue<FakeDebugAdapter> _queue = new();
        private readonly List<FakeDebugAdapter> _all = [];
        private int _started;
        private int _released;

        public QueuedAdapterHost()
        {
            Manager = new DebugSessionManager(StartAsync);
        }

        public DebugSessionManager Manager { get; }

        public int Started
        {
            get
            {
                lock (_gate)
                {
                    return _started;
                }
            }
        }

        public int Released
        {
            get
            {
                lock (_gate)
                {
                    return _released;
                }
            }
        }

        public FakeDebugAdapter Enqueue()
        {
            var adapter = new FakeDebugAdapter();
            lock (_gate)
            {
                _queue.Enqueue(adapter);
                _all.Add(adapter);
            }

            return adapter;
        }

        private ValueTask<OperationResult<DebugAdapterConnection>> StartAsync(DebugConfiguration configuration, CancellationToken cancellationToken)
        {
            FakeDebugAdapter adapter;
            lock (_gate)
            {
                _started++;
                adapter = _queue.Dequeue();
            }

            return ValueTask.FromResult(OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput, () =>
            {
                lock (_gate)
                {
                    _released++;
                }

                return ValueTask.CompletedTask;
            })));
        }

        /// <summary>Every adapter exits first, so that no session waits for an answer; then the manager ends.</summary>
        public async ValueTask DisposeAsync()
        {
            FakeDebugAdapter[] adapters;
            lock (_gate)
            {
                adapters = [.. _all];
            }

            foreach (var adapter in adapters)
            {
                adapter.Disconnect();
            }

            await Manager.DisposeAsync().AsTask().WaitAsync(Patience);
        }
    }
}
