using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-163: the attach request carries the selected process id and follows the adapter's capabilities; a failed
/// attach (error response, timeout, adapter exit, debuggee gone, cancellation) leaves no active session.
/// </summary>
[TestClass]
public sealed class DebugSessionAttachTests
{
    private const int ProcessId = 4242;

    private const string ConfigurationDoneOnly = """{"supportsConfigurationDoneRequest":true}""";

    private const string RichCapabilities =
        """{"supportsConfigurationDoneRequest":true,"supportsFunctionBreakpoints":true,"exceptionBreakpointFilters":[{"filter":"uncaught","label":"Uncaught","default":true}]}""";

    private static readonly DebugAdapterCatalog Adapters = new(
    [
        new DebugAdapterDefinition("fake", "Fake adapter", Launch: [], Attach: [new DebugArgument("justMyCode", DebugArgumentKind.Boolean)]),
    ]);

    private static readonly SourceBreakpoints MainBreakpoints = new(new Source { Path = "/work/main.c" }, [new SourceBreakpoint { Line = 3 }]);

    private static readonly DebugSessionStateChange[] NeverStarted =
    [
        new(DebugSessionState.Starting, DebugSessionState.Terminated, DebugSessionTrigger.Terminated),
    ];

    [TestMethod]
    public void AttachToProcess_SelectedProcess_IsAnAttachConfigurationWithTheProcessIdFirst()
    {
        var built = DebugConfiguration.AttachToProcess("Attach to app", "fake", ProcessId, Adapters, Json("""{"justMyCode":false,"symbolPath":["/sym"]}"""));
        Assert.IsTrue(built.IsSuccess, built.ToString());
        var configuration = built.Value;
        var bare = DebugConfiguration.AttachToProcess("Bare", "fake", 1, Adapters);
        var reparsed = DebugConfiguration.Parse(configuration.ToJson(), Adapters);

        Assert.AreEqual(DebugRequestKind.Attach, configuration.Request);
        Assert.AreEqual(ProcessId, configuration.ProcessId);
        // The adapter-specific arguments pass through verbatim, behind the process id.
        Assert.AreEqual("""{"processId":4242,"justMyCode":false,"symbolPath":["/sym"]}""", configuration.Arguments.GetRawText());
        Assert.AreEqual("""{"name":"Attach to app","type":"fake","request":"attach","processId":4242,"justMyCode":false,"symbolPath":["/sym"]}""", configuration.ToJson());
        Assert.IsTrue(reparsed.IsSuccess, reparsed.ToString());
        Assert.AreEqual(configuration, reparsed.Value);
        Assert.AreEqual(ProcessId, reparsed.Value.ProcessId);
        Assert.IsTrue(bare.IsSuccess, bare.ToString());
        Assert.AreEqual("""{"processId":1}""", bare.Value.Arguments.GetRawText());
    }

    [TestMethod]
    [DataRow(0, "{}", "processId", "invalid_field")]
    [DataRow(-4242, "{}", "processId", "invalid_field")]
    [DataRow(ProcessId, """{"processId":7}""", "processId", "reserved_field")]
    [DataRow(ProcessId, """{"request":"launch"}""", "request", "reserved_field")]
    [DataRow(ProcessId, """{"__restart":true}""", "__restart", "reserved_field")]
    [DataRow(ProcessId, """{"justMyCode":"no"}""", "justMyCode", "invalid_field")]
    [DataRow(ProcessId, """["--flag"]""", "arguments", "not_object")]
    public void AttachToProcess_InvalidProcessIdOrArguments_IsRejected(int processId, string arguments, string field, string reason)
    {
        var result = DebugConfiguration.AttachToProcess("Attach", "fake", processId, Adapters, Json(arguments));

        Assert.IsFalse(result.IsSuccess, "The configuration was accepted.");
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual(reason, result.Error.Details!["reason"], result.Error.Message);
        Assert.AreEqual(field, result.Error.Details["field"], result.Error.Message);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("4242.5")]
    [DataRow("4294967296")]
    [DataRow("\"4242\"")]
    [DataRow("true")]
    [DataRow("null")]
    public void Parse_AttachProcessIdThatIsNotAPositiveInteger_IsRejected(string processId)
    {
        var result = DebugConfiguration.Parse($$"""{"name":"Attach","type":"fake","request":"attach","processId":{{processId}}}""", Adapters);

        Assert.IsFalse(result.IsSuccess, "The configuration was accepted.");
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual("invalid_field", result.Error.Details!["reason"]);
        Assert.AreEqual("processId", result.Error.Details["field"]);
    }

    [TestMethod]
    public void Parse_ProcessIdIsAnAttachArgumentOnly_OtherConfigurationsKeepTheirMeaning()
    {
        // An attach that selects its target another way (by name, by port) has no process id.
        var byName = DebugConfiguration.Parse("""{"name":"Wait","type":"fake","request":"attach","program":"app","waitFor":true}""", Adapters);
        // On launch, `processId` is whatever the adapter makes of it.
        var launch = DebugConfiguration.Parse("""{"name":"Run","type":"fake","request":"launch","processId":"parent"}""", Adapters);

        Assert.IsTrue(byName.IsSuccess, byName.ToString());
        Assert.IsNull(byName.Value.ProcessId);
        Assert.IsTrue(launch.IsSuccess, launch.ToString());
        Assert.IsNull(launch.Value.ProcessId);
        Assert.AreEqual("""{"processId":"parent"}""", launch.Value.Arguments.GetRawText());
    }

    [TestMethod]
    [DataRow(RichCapabilities, "setBreakpoints setFunctionBreakpoints setExceptionBreakpoints configurationDone")]
    [DataRow("{}", "setBreakpoints setExceptionBreakpoints")]
    public async Task StartAsync_AttachToSelectedProcess_CarriesTheProcessIdAndFollowsTheAdaptersCapabilities(string capabilities, string configuration)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter, configuration: AttachTo());
        var expected = configuration.Split(' ');

        var starting = session.StartAsync([MainBreakpoints]);
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), capabilities);
        var attach = await adapter.ReceiveAsync("attach");
        await adapter.EventAsync("initialized");
        foreach (var command in expected)
        {
            var body = command switch
            {
                "setBreakpoints" => """{"breakpoints":[{"verified":true,"line":3}]}""",
                "setFunctionBreakpoints" => """{"breakpoints":[]}""",
                _ => null,
            };
            await adapter.RespondAsync(await adapter.ReceiveAsync(command), body);
        }

        var completedBeforeTheAttachAnswer = starting.IsCompleted;
        await adapter.RespondAsync(attach);
        var result = await starting.WaitAsync(Patience);
        var threads = session.RequestAsync("threads");
        var next = await adapter.ReceiveAsync("threads");
        await adapter.RespondAsync(next, """{"threads":[]}""");
        await threads.WaitAsync(Patience);

        // The process id and the adapter-specific arguments, sent right after the adapter's capabilities.
        Assert.AreEqual("""{"seq":2,"type":"request","command":"attach","arguments":{"processId":4242,"justMyCode":false}}""", attach.Raw);
        var message = Json(attach.Raw);
        foreach (var required in DapSpec.Message("AttachRequest").GetProperty("required").EnumerateArray())
        {
            Assert.IsTrue(message.TryGetProperty(required.GetString()!, out _), $"attach lacks required '{required}'.");
        }

        // Only the requests the adapter's capabilities call for were sent, and nothing in between.
        CollectionAssert.AreEqual(new[] { "initialize", "attach" }.Concat(expected).Append("threads").ToList(), adapter.ReceivedCommands.ToList());
        Assert.AreEqual(expected.Length + 3, next.Seq);
        Assert.IsFalse(completedBeforeTheAttachAnswer);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(DebugSessionState.Running, session.State);
        Assert.AreEqual(ProcessId, session.Configuration.ProcessId);
        Assert.AreEqual(expected.Contains("configurationDone"), result.Value.Capabilities.Supports(DapCapability.SupportsConfigurationDoneRequest));
        Assert.AreEqual(expected.Contains("setFunctionBreakpoints"), result.Value.Capabilities.Supports(DapCapability.SupportsFunctionBreakpoints));
        Assert.IsTrue(result.Value.Breakpoints.Single().Breakpoints.Single().Verified);
    }

    [TestMethod]
    [DataRow("before_configuration")]
    [DataRow("during_configuration")]
    [DataRow("after_configuration")]
    public async Task StartAsync_AdapterRejectsTheAttach_ReportsTheAdaptersErrorAndLeavesNoActiveSession(string stage)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter, configuration: AttachTo());
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        Task<OperationResult<DebugSessionStart>> starting;
        FakeRequest attach;
        Task<OperationResult<JsonElement>>? open = null;
        if (stage == "before_configuration")
        {
            starting = session.StartAsync();
            await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), ConfigurationDoneOnly);
            attach = await adapter.ReceiveAsync("attach");
        }
        else
        {
            var attaching = await AttachUntilConfigurationAsync(session, adapter);
            (starting, attach, open) = (attaching.Starting, attaching.Attach, attaching.Open);
            if (stage == "after_configuration")
            {
                await adapter.RespondAsync(attaching.ConfigurationDone);
            }
        }

        // During configuration the adapter leaves configurationDone unanswered: the start must not wait for it.
        await adapter.FailAsync(attach, "attach failed", """{"error":{"id":3,"format":"Cannot attach to process {pid}: {why}","variables":{"pid":"4242","why":"Operation not permitted"}}}""");
        var result = await starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("Cannot attach to process 4242: Operation not permitted", result.Error.Message);
        Assert.AreEqual("attach", result.Error.Details!["command"]);
        Assert.AreEqual("attach failed", result.Error.Details["adapterMessage"]);
        CollectionAssert.AreEqual(NeverStarted, changes);
        await AssertNoActiveSessionAsync(session, open);
    }

    [TestMethod]
    public async Task StartAsync_AdapterAcknowledgesTheAttachButNeverSendsInitialized_TimesOutAndLeavesNoActiveSession()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time, StartTimeout = TimeSpan.FromSeconds(20) }, AttachTo());
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var starting = session.StartAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), ConfigurationDoneOnly);
        await adapter.RespondAsync(await adapter.ReceiveAsync("attach"));
        await session.WaitForStateAsync(DebugSessionState.Running);
        time.Advance(TimeSpan.FromSeconds(19));
        var completedEarly = starting.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(1));
        var result = await starting.WaitAsync(Patience);

        Assert.IsFalse(completedEarly);
        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
        Assert.AreEqual("start_timeout", result.Error.Details!["reason"]);
        Assert.AreEqual("The debug adapter did not finish starting (attach) within 20 s.", result.Error.Message);
        // The adapter's acknowledgement made the session running; the failed start ended it.
        CollectionAssert.AreEqual(
            new[]
            {
                new DebugSessionStateChange(DebugSessionState.Starting, DebugSessionState.Running, DebugSessionTrigger.Started),
                new DebugSessionStateChange(DebugSessionState.Running, DebugSessionState.Terminated, DebugSessionTrigger.Terminated),
            },
            changes);
        await AssertNoActiveSessionAsync(session, null);
    }

    [TestMethod]
    public async Task StartAsync_AdapterStopsAnsweringDuringTheAttach_TimesOutAndLeavesNoActiveSession()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time, StartTimeout = TimeSpan.FromSeconds(20) }, AttachTo());
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var attaching = await AttachUntilConfigurationAsync(session, adapter);
        time.Advance(TimeSpan.FromSeconds(20));
        var result = await attaching.Starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
        Assert.AreEqual("start_timeout", result.Error.Details!["reason"]);
        CollectionAssert.AreEqual(NeverStarted, changes);
        await AssertNoActiveSessionAsync(session, attaching.Open);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartAsync_AdapterExitsDuringTheAttach_ReportsTheLostConnectionAndLeavesNoActiveSession(bool crash)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter, configuration: AttachTo());
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var attaching = await AttachUntilConfigurationAsync(session, adapter);
        if (crash)
        {
            adapter.Abort();
        }
        else
        {
            adapter.Disconnect();
        }

        var result = await attaching.Starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("disconnected", result.Error.Details!["reason"]);
        CollectionAssert.AreEqual(NeverStarted, changes);
        await AssertNoActiveSessionAsync(session, attaching.Open);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartAsync_ProcessExitsDuringTheAttach_FailsAtOnceAndLeavesNoActiveSession(bool adapterStillAcknowledges)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter, configuration: AttachTo());
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var attaching = await AttachUntilConfigurationAsync(session, adapter);
        if (adapterStillAcknowledges)
        {
            // The adapter reports the end of debugging and, in the same packet, acknowledges the attach it had begun.
            await adapter.RespondAsync(attaching.ConfigurationDone);
            await adapter.SendTogetherAsync(
                """{"seq":$seq,"type":"event","event":"exited","body":{"exitCode":0}}""",
                """{"seq":$seq,"type":"event","event":"terminated"}""",
                $$$"""{"seq":$seq,"type":"response","request_seq":{{{attaching.Attach.Seq}}},"success":true,"command":"attach"}""");
        }
        else
        {
            // The adapter reports the end of debugging and answers nothing any more: the start must not wait.
            await adapter.EventAsync("exited", """{"exitCode":0}""");
            await adapter.EventAsync("terminated");
        }

        var result = await attaching.Starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("terminated_during_attach", result.Error.Details!["reason"]);
        Assert.AreEqual("4242", result.Error.Details["processId"]);
        Assert.AreEqual("The debug adapter ended debugging before the attach to process 4242 had completed.", result.Error.Message);
        CollectionAssert.AreEqual(NeverStarted, changes);
        await AssertNoActiveSessionAsync(session, attaching.Open);
    }

    [TestMethod]
    public async Task StartAsync_DebuggingEndsRightBehindTheCapabilities_FailsTheAttach()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter, configuration: AttachTo());

        var starting = session.StartAsync();
        var initialize = await adapter.ReceiveAsync("initialize");
        // Whether the session sees the event before or after it sends attach, the attach has failed.
        await adapter.SendTogetherAsync(
            $$$"""{"seq":$seq,"type":"response","request_seq":{{{initialize.Seq}}},"success":true,"command":"initialize","body":{{{ConfigurationDoneOnly}}}}""",
            """{"seq":$seq,"type":"event","event":"terminated"}""");
        var result = await starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("terminated_during_attach", result.Error.Details!["reason"]);
        await AssertNoActiveSessionAsync(session, null);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartAsync_CallerCancelsDuringTheAttach_IsCancelledAndLeavesNoActiveSession(bool duringConfiguration)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter, configuration: AttachTo());
        using var cancellation = new CancellationTokenSource();
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        Task<OperationResult<DebugSessionStart>> starting;
        Task<OperationResult<JsonElement>>? open = null;
        if (duringConfiguration)
        {
            var attaching = await AttachUntilConfigurationAsync(session, adapter, cancellation.Token);
            (starting, open) = (attaching.Starting, attaching.Open);
        }
        else
        {
            // The adapter has the attach request and is silent: no initialized event, no answer.
            starting = session.StartAsync(null, cancellation.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), ConfigurationDoneOnly);
            await adapter.ReceiveAsync("attach");
        }

        await cancellation.CancelAsync();
        var result = await starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        CollectionAssert.AreEqual(NeverStarted, changes);
        await AssertNoActiveSessionAsync(session, open);
    }

    private static DebugConfiguration AttachTo() =>
        DebugConfiguration.AttachToProcess("Attach to app", "fake", ProcessId, Adapters, Json("""{"justMyCode":false}""")).Value;

    /// <summary>
    /// Plays the adapter up to the middle of configuration: it has the attach request and configurationDone and has
    /// answered neither, and one more request (the caller's own, without a time limit) is open.
    /// </summary>
    private static async Task<AttachInProgress> AttachUntilConfigurationAsync(DebugSession session, FakeDebugAdapter adapter, CancellationToken cancellationToken = default)
    {
        var starting = session.StartAsync(null, cancellationToken);
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), ConfigurationDoneOnly);
        var attach = await adapter.ReceiveAsync("attach");
        await adapter.EventAsync("initialized");
        // configurationDone shows that the session has handled the initialized event: configuration requests are legal.
        var configurationDone = await adapter.ReceiveAsync("configurationDone");
        var open = session.RequestAsync("setBreakpoints", Json("""{"source":{"path":"/work/main.c"},"breakpoints":[]}"""), Timeout.InfiniteTimeSpan);
        await adapter.ReceiveAsync("setBreakpoints");
        return new AttachInProgress(starting, attach, configurationDone, open);
    }

    /// <summary>
    /// No active session is left: it is terminated, the request that was open has resolved with the end of the
    /// connection, and nothing can be requested any more.
    /// </summary>
    private static async Task AssertNoActiveSessionAsync(DebugSession session, Task<OperationResult<JsonElement>>? open)
    {
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
        if (open is not null)
        {
            var abandoned = await open.WaitAsync(Patience);
            Assert.IsFalse(abandoned.IsSuccess, "The open request was answered.");
            Assert.AreEqual("disconnected", abandoned.Error!.Details!["reason"]);
        }

        var afterwards = await session.RequestAsync("threads").WaitAsync(Patience);
        Assert.AreEqual(ErrorCodes.InvalidState, afterwards.Error!.Code);
        Assert.AreEqual("terminated", afterwards.Error.Details!["state"]);
    }

    private sealed record AttachInProgress(
        Task<OperationResult<DebugSessionStart>> Starting,
        FakeRequest Attach,
        FakeRequest ConfigurationDone,
        Task<OperationResult<JsonElement>> Open);
}
