using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using static Gerris.Debugging.Tests.ManagerTesting;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>G-182: configured sessions start in order; a partial failure rolls back the sessions and processes the launch owns.</summary>
[TestClass]
public sealed class CompoundLaunchTests
{
    private static CompoundDebugConfiguration Compound(params string[] members) =>
        CompoundDebugConfiguration.Create("Full stack", members).Value;

    [TestMethod]
    public async Task StartCompoundAsync_StartsEachMemberOnlyAfterThePreviousOneHasStarted()
    {
        await using var host = new FakeAdapterHost();
        var backendAdapter = host.Add("Backend");
        var frontendAdapter = host.Add("Frontend");
        var manager = host.Manager;
        var parsed = CompoundDebugConfiguration.Parse("""{"name":"Full stack","configurations":["Backend","Frontend"]}""");
        Assert.IsTrue(parsed.IsSuccess, parsed.ToString());

        // The compound's order decides, not the order in which the configurations are defined.
        var launching = manager.StartCompoundAsync(parsed.Value, [Config("Frontend"), Config("Unrelated"), Config("Backend")]);
        await backendAdapter.RespondAsync(await backendAdapter.ReceiveAsync("initialize"), ConfigurationDone);
        var backendLaunch = await backendAdapter.ReceiveAsync("launch");
        await backendAdapter.EventAsync("initialized");
        await backendAdapter.RespondAsync(await backendAdapter.ReceiveAsync("configurationDone"));
        // The backend has everything but its launch answer: the frontend's adapter has not been started.
        var startedBeforeBackendRuns = host.Started;
        await backendAdapter.RespondAsync(backendLaunch);
        var frontendInitialize = await frontendAdapter.ReceiveAsync("initialize");
        var whileFrontendStarts = manager.Describe();
        await frontendAdapter.PlayStartAsync(frontendInitialize);
        var launched = await launching.WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "Backend" }, startedBeforeBackendRuns);
        CollectionAssert.AreEqual(new[] { "debug-1 Backend Running", "debug-2 Frontend Starting" }, whileFrontendStarts);
        Assert.IsTrue(launched.IsSuccess, launched.ToString());
        CollectionAssert.AreEqual(new[] { "Backend", "Frontend" }, launched.Value.Select(s => s.Session.Configuration.Name).ToList());
        CollectionAssert.AreEqual(new[] { "debug-1", "debug-2" }, launched.Value.Select(s => s.Id).ToList());
        CollectionAssert.AreEqual(new[] { "debug-1 Backend Running", "debug-2 Frontend Running" }, manager.Describe());
        CollectionAssert.AreEqual(new[] { "Backend", "Frontend" }, host.Started);
        Assert.IsEmpty(host.Released);
    }

    [TestMethod]
    public async Task StartCompoundAsync_BreakpointAddedAfterStart_ReachesEveryMembersAdapter()
    {
        await using var host = new FakeAdapterHost();
        var backendAdapter = host.Add("Backend");
        var frontendAdapter = host.Add("Frontend");
        var store = new BreakpointStore(PathRules.Linux);
        var parsed = CompoundDebugConfiguration.Parse("""{"name":"Full stack","configurations":["Backend","Frontend"]}""");
        Assert.IsTrue(parsed.IsSuccess, parsed.ToString());

        var launching = host.Manager.StartCompoundAsync(parsed.Value, [Config("Backend"), Config("Frontend")], store);
        await backendAdapter.PlayStartAsync(await backendAdapter.ReceiveAsync("initialize"));
        await frontendAdapter.PlayStartAsync(await frontendAdapter.ReceiveAsync("initialize"));
        var launched = await launching.WaitAsync(Patience);
        Assert.IsTrue(launched.IsSuccess, launched.ToString());

        store.Add("/work/main.c", 7);
        var backendSet = await backendAdapter.ReceiveAsync("setBreakpoints");
        var frontendSet = await frontendAdapter.ReceiveAsync("setBreakpoints");
        await backendAdapter.RespondAsync(backendSet, """{"breakpoints":[{"id":1,"verified":true,"line":7}]}""");
        await frontendAdapter.RespondAsync(frontendSet, """{"breakpoints":[{"id":2,"verified":true,"line":7}]}""");

        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":7}]}""", backendSet.Arguments.GetRawText());
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":7}]}""", frontendSet.Arguments.GetRawText());
    }

    [TestMethod]
    public async Task StartCompoundAsync_MemberFails_RollsBackItsSessionsNewestFirstAndNamesTheMember()
    {
        await using var host = new FakeAdapterHost();
        var otherAdapter = host.Add("Other");
        var a = host.Add("A");
        var b = host.Add("B");
        var c = host.Add("C");
        var manager = host.Manager;
        // A session that does not belong to the compound launch.
        var other = await manager.StartSessionAsync(otherAdapter, "Other");

        var launching = manager.StartCompoundAsync(Compound("A", "B", "C"), [Config("C"), Config("B"), Config("A")]);
        await a.PlayStartAsync();
        await b.PlayStartAsync();
        await c.RespondAsync(await c.ReceiveAsync("initialize"), ConfigurationDone);
        await c.FailAsync(await c.ReceiveAsync("launch"), "program not found");
        // Rollback: B is asked to disconnect and has not answered. A is untouched until B is completely gone.
        var disconnectB = await b.ReceiveAsync("disconnect");
        var whileBIsEnding = manager.Describe();
        var releasedWhileBIsEnding = host.Released;
        await b.RespondAsync(disconnectB);
        await a.AnswerDisconnectAsync();
        var launched = await launching.WaitAsync(Patience);
        // The next thing the unrelated session's adapter hears is this request, not a disconnect.
        var otherThread = await other.ThreadsAsync(otherAdapter, "main");

        CollectionAssert.AreEqual(new[] { "debug-1 Other Running", "debug-2 A Running", "debug-3 B Running" }, whileBIsEnding);
        CollectionAssert.AreEqual(new[] { "C" }, releasedWhileBIsEnding);
        var error = launched.Error!;
        Assert.AreEqual(ErrorCodes.ProviderFailure, error.Code);
        Assert.AreEqual("Compound 'Full stack' could not start 'C' (3 of 3): program not found", error.Message);
        Assert.AreEqual("Full stack", error.Details!["compound"]);
        Assert.AreEqual("C", error.Details["member"]);
        Assert.AreEqual("2", error.Details["memberIndex"]);
        Assert.AreEqual("2", error.Details["rolledBack"]);
        // The member's own failure is still there.
        Assert.AreEqual("request_failed", error.Details["reason"]);
        Assert.AreEqual("launch", error.Details["command"]);
        CollectionAssert.AreEqual(new[] { "Other", "A", "B", "C" }, host.Started);
        CollectionAssert.AreEqual(new[] { "C", "B", "A" }, host.Released);
        CollectionAssert.AreEqual(new[] { "debug-1 Other Running" }, manager.Describe());
        Assert.AreEqual("main", otherThread);
    }

    [TestMethod]
    public async Task StartCompoundAsync_AdapterOfAMemberExitsWhileItStarts_RollsBackAndLaterMembersAreNeverStarted()
    {
        await using var host = new FakeAdapterHost();
        var a = host.Add("A");
        var b = host.Add("B");
        host.Add("C");
        var manager = host.Manager;

        var launching = manager.StartCompoundAsync(Compound("A", "B", "C"), [Config("A"), Config("B"), Config("C")]);
        await a.PlayStartAsync();
        await b.RespondAsync(await b.ReceiveAsync("initialize"), ConfigurationDone);
        await b.ReceiveAsync("launch");
        b.Abort();
        await a.AnswerDisconnectAsync();
        var launched = await launching.WaitAsync(Patience);

        var error = launched.Error!;
        Assert.AreEqual(ErrorCodes.ProviderFailure, error.Code);
        Assert.AreEqual("disconnected", error.Details!["reason"]);
        Assert.AreEqual("B", error.Details["member"]);
        Assert.AreEqual("1", error.Details["memberIndex"]);
        Assert.AreEqual("1", error.Details["rolledBack"]);
        CollectionAssert.AreEqual(new[] { "A", "B" }, host.Started);
        CollectionAssert.AreEqual(new[] { "B", "A" }, host.Released);
        Assert.IsEmpty(manager.List());
    }

    [TestMethod]
    public async Task StartCompoundAsync_MemberTerminatedWhileItStarts_FailsTheLaunchAndRollsBack()
    {
        await using var host = new FakeAdapterHost();
        var a = host.Add("A");
        var b = host.Add("B");
        var manager = host.Manager;

        var launching = manager.StartCompoundAsync(Compound("A", "B"), [Config("A"), Config("B")]);
        await a.PlayStartAsync();
        await b.RespondAsync(await b.ReceiveAsync("initialize"), ConfigurationDone);
        await b.ReceiveAsync("launch");
        var terminating = manager.TerminateAsync("debug-2");
        await b.AnswerDisconnectAsync();
        await a.AnswerDisconnectAsync();
        var launched = await launching.WaitAsync(Patience);
        var terminated = await terminating.WaitAsync(Patience);

        Assert.IsTrue(terminated.IsSuccess, terminated.ToString());
        var error = launched.Error!;
        Assert.AreEqual(ErrorCodes.Cancelled, error.Code);
        Assert.AreEqual("terminated", error.Details!["reason"]);
        Assert.AreEqual("B", error.Details["member"]);
        CollectionAssert.AreEqual(new[] { "B", "A" }, host.Released);
        Assert.IsEmpty(manager.List());
    }

    [TestMethod]
    public async Task StartCompoundAsync_CancelledWhileAMemberStarts_RollsBackTheMembersAlreadyRunning()
    {
        await using var host = new FakeAdapterHost();
        var a = host.Add("A");
        var b = host.Add("B");
        var manager = host.Manager;
        using var cancellation = new CancellationTokenSource();

        var launching = manager.StartCompoundAsync(Compound("A", "B"), [Config("A"), Config("B")], (IReadOnlyList<SourceBreakpoints>?)null, cancellation.Token);
        await a.PlayStartAsync();
        await b.ReceiveAsync("initialize");
        await cancellation.CancelAsync();
        await a.AnswerDisconnectAsync();
        var launched = await launching.WaitAsync(Patience);

        var error = launched.Error!;
        Assert.AreEqual(ErrorCodes.Cancelled, error.Code);
        Assert.AreEqual("B", error.Details!["member"]);
        Assert.AreEqual("1", error.Details["rolledBack"]);
        CollectionAssert.AreEqual(new[] { "B", "A" }, host.Released);
        Assert.IsEmpty(manager.List());
    }

    [TestMethod]
    public async Task StartCompoundAsync_StartedMemberEndsWhileALaterOneStarts_TheLaunchGoesOn()
    {
        await using var host = new FakeAdapterHost();
        var a = host.Add("A");
        var b = host.Add("B");
        var manager = host.Manager;

        var launching = manager.StartCompoundAsync(Compound("A", "B"), [Config("A"), Config("B")]);
        await a.PlayStartAsync();
        var initializeB = await b.ReceiveAsync("initialize");
        // A's adapter exits once A is up; members are independent sessions from then on.
        a.Disconnect();
        await manager.WaitUntilAsync(() => manager.List().Count == 1);
        await b.PlayStartAsync(initializeB);
        var launched = await launching.WaitAsync(Patience);

        Assert.IsTrue(launched.IsSuccess, launched.ToString());
        CollectionAssert.AreEqual(
            new[] { "A Terminated", "B Running" },
            launched.Value.Select(s => $"{s.Session.Configuration.Name} {s.Session.State}").ToList());
        CollectionAssert.AreEqual(new[] { "debug-2 B Running" }, manager.Describe());
        CollectionAssert.AreEqual(new[] { "A" }, host.Released);
    }

    [TestMethod]
    public async Task StartCompoundAsync_UnknownOrAmbiguousMember_StartsNothing()
    {
        await using var host = new FakeAdapterHost();
        host.Add("A");
        var manager = host.Manager;

        // The first member could be started; the launch is refused as a whole before that.
        var unknown = await manager.StartCompoundAsync(Compound("A", "Missing"), [Config("A"), Config("B")]).WaitAsync(Patience);
        var ambiguous = await manager.StartCompoundAsync(Compound("A"), [Config("A"), Config("B"), Config("A")]).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.NotFound, unknown.Error!.Code);
        Assert.AreEqual("unknown_configuration", unknown.Error.Details!["reason"]);
        Assert.AreEqual("Missing", unknown.Error.Details["member"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, ambiguous.Error!.Code);
        Assert.AreEqual("ambiguous_configuration", ambiguous.Error.Details!["reason"]);
        Assert.AreEqual("A", ambiguous.Error.Details["member"]);
        Assert.IsEmpty(host.Started);
        Assert.IsEmpty(manager.List());
    }

    [TestMethod]
    [DataRow("""{"name":"Full stack","configurations":["A","B","A"]}""", "duplicate_member", "configurations")]
    [DataRow("""{"name":"Full stack","configurations":[]}""", "invalid_field", "configurations")]
    [DataRow("""{"name":"Full stack","configurations":["A"," "]}""", "invalid_field", "configurations")]
    [DataRow("""{"name":"Full stack","configurations":["A",7]}""", "invalid_field", "configurations")]
    [DataRow("""{"name":"Full stack","configurations":"A"}""", "invalid_field", "configurations")]
    [DataRow("""{"name":" ","configurations":["A"]}""", "invalid_field", "name")]
    [DataRow("""{"name":7,"configurations":["A"]}""", "invalid_field", "name")]
    [DataRow("""{"configurations":["A"]}""", "missing_field", "name")]
    [DataRow("""{"name":"Full stack"}""", "missing_field", "configurations")]
    [DataRow("""{"name":"Full stack","configurations":["A"],"stopAll":true}""", "unknown_field", "stopAll")]
    [DataRow("""["A","B"]""", "not_object", "(root)")]
    [DataRow("""{"name":"Full stack","configurations":["A"]""", "invalid_json", "(root)")]
    [DataRow("""{"name":"Full stack","name":"Again","configurations":["A"]}""", "invalid_json", "(root)")]
    public void Parse_InvalidCompound_IsRejectedWithReasonAndField(string json, string reason, string field)
    {
        var parsed = CompoundDebugConfiguration.Parse(json);

        Assert.AreEqual(ErrorCodes.InvalidArgument, parsed.Error!.Code, parsed.ToString());
        Assert.AreEqual(reason, parsed.Error.Details!["reason"], parsed.Error.Message);
        Assert.AreEqual(field, parsed.Error.Details["field"], parsed.Error.Message);
    }

    [TestMethod]
    public void Create_DuplicateMember_NamesItAndCaseDistinguishesMembers()
    {
        var duplicate = CompoundDebugConfiguration.Create("Full stack", ["Backend", "Frontend", "Backend"]);
        var distinct = CompoundDebugConfiguration.Create("Full stack", ["Backend", "backend"]);

        Assert.AreEqual(ErrorCodes.InvalidArgument, duplicate.Error!.Code);
        Assert.AreEqual("duplicate_member", duplicate.Error.Details!["reason"]);
        Assert.AreEqual("Backend", duplicate.Error.Details["member"]);
        Assert.IsTrue(distinct.IsSuccess, distinct.ToString());
        CollectionAssert.AreEqual(new[] { "Backend", "backend" }, distinct.Value.Configurations.ToList());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartCompoundAsync_MemberFails_EndsTheRealAdapterProcessesTheLaunchStarted()
    {
        var adapters = new Dictionary<string, FakeDebugAdapter> { ["Backend"] = new(), ["Frontend"] = new() };
        var processes = new ConcurrentDictionary<string, Process>();
        // Every member owns a real child process, started and ended by DebugAdapterConnection.StartProcess; the
        // DAP conversation itself is played by the in-memory fake, as the fake process does not speak DAP.
        var manager = new DebugSessionManager(async (configuration, cancellationToken) =>
        {
            var started = DebugAdapterConnection.StartProcess(new ProcessSpec(FakeProcess.ExecutablePath, ["pid", "sleep-forever"]));
            if (!started.IsSuccess)
            {
                return started.Error;
            }

            using var output = new StreamReader(started.Value.FromAdapter, leaveOpen: true);
            var pid = int.Parse((await output.ReadLineAsync(cancellationToken))!, CultureInfo.InvariantCulture);
            processes[configuration.Name] = Process.GetProcessById(pid);
            var adapter = adapters[configuration.Name];
            return OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput, started.Value.DisposeAsync));
        });

        try
        {
            var launching = manager.StartCompoundAsync(Compound("Backend", "Frontend"), [Config("Backend"), Config("Frontend")]);
            await adapters["Backend"].PlayStartAsync();
            await adapters["Frontend"].RespondAsync(await adapters["Frontend"].ReceiveAsync("initialize"), ConfigurationDone);
            var aliveWhileFrontendStarts = processes.Values.Count(p => !p.HasExited);
            await adapters["Frontend"].FailAsync(await adapters["Frontend"].ReceiveAsync("launch"), "no browser");
            await adapters["Backend"].AnswerDisconnectAsync();
            var launched = await launching.WaitAsync(Patience);
            foreach (var process in processes.Values)
            {
                await process.WaitForExitAsync().WaitAsync(Patience);
            }

            Assert.AreEqual(2, aliveWhileFrontendStarts);
            Assert.AreEqual("Frontend", launched.Error!.Details!["member"]);
            Assert.HasCount(2, processes);
            Assert.IsTrue(processes["Backend"].HasExited, "The adapter process of the rolled-back member survived.");
            Assert.IsTrue(processes["Frontend"].HasExited, "The adapter process of the failed member survived.");
            Assert.IsEmpty(manager.List());
        }
        finally
        {
            await manager.DisposeAsync();
            foreach (var process in processes.Values)
            {
                process.Dispose();
            }
        }
    }
}
