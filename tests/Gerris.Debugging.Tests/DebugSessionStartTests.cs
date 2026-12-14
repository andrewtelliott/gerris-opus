using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-162: the fake adapter verifies initialize, launch, breakpoint setup and configurationDone ordering without deadlock.
/// </summary>
[TestClass]
public sealed class DebugSessionStartTests
{
    private static readonly SourceBreakpoints MainBreakpoints = new(
        new Source { Name = "main.c", Path = "/work/main.c" },
        [new SourceBreakpoint { Line = 3 }, new SourceBreakpoint { Line = 9, Condition = "i == 2" }]);

    private static readonly SourceBreakpoints UtilBreakpoints = new(
        new Source { Path = "/work/util.c" },
        [new SourceBreakpoint { Line = 14 }]);

    [TestMethod]
    public async Task StartAsync_AdapterAnswersLaunchOnlyAfterConfigurationDone_FollowsTheSpecificationOrder()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        // The adapter of the specification's sequence diagram: it announces `initialized` once it has the launch
        // request and answers that request only after configurationDone. A client that waited for the launch
        // response before configuring would never get past this point.
        var starting = session.StartAsync([MainBreakpoints, UtilBreakpoints]);
        var initialize = await adapter.ReceiveAsync("initialize");
        await adapter.RespondAsync(initialize, """
            {
              "supportsConfigurationDoneRequest": true,
              "supportsFunctionBreakpoints": true,
              "exceptionBreakpointFilters": [{"filter":"uncaught","label":"Uncaught","default":true},{"filter":"all","label":"All"}]
            }
            """);
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        var main = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(main, """{"breakpoints":[{"id":1,"verified":true,"line":3},{"id":2,"verified":false,"message":"No code at line 9","reason":"pending"}]}""");
        var util = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(util, """{"breakpoints":[{"id":3,"verified":true,"line":15,"source":{"name":"util.c","path":"/work/util.c"}}]}""");
        var functions = await adapter.ReceiveAsync("setFunctionBreakpoints");
        await adapter.RespondAsync(functions, """{"breakpoints":[]}""");
        var exceptions = await adapter.ReceiveAsync("setExceptionBreakpoints");
        await adapter.RespondAsync(exceptions);
        var done = await adapter.ReceiveAsync("configurationDone");
        var completedBeforeLaunchAnswer = starting.IsCompleted;
        var stateBeforeLaunchAnswer = session.State;
        await adapter.RespondAsync(done);
        await adapter.RespondAsync(launch);
        var result = await starting.WaitAsync(Patience);

        CollectionAssert.AreEqual(
            new[] { "initialize", "launch", "setBreakpoints", "setBreakpoints", "setFunctionBreakpoints", "setExceptionBreakpoints", "configurationDone" },
            adapter.ReceivedCommands.ToList());
        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4, 5, 6, 7 }, adapter.Received.Select(r => r.Seq).ToList());
        Assert.AreEqual("""{"seq":2,"type":"request","command":"launch","arguments":{"program":"/work/app"}}""", launch.Raw);
        Assert.AreEqual(
            """{"seq":3,"type":"request","command":"setBreakpoints","arguments":{"source":{"name":"main.c","path":"/work/main.c"},"breakpoints":[{"line":3},{"line":9,"condition":"i == 2"}]}}""",
            main.Raw);
        Assert.AreEqual("""{"source":{"path":"/work/util.c"},"breakpoints":[{"line":14}]}""", util.Arguments.GetRawText());
        Assert.AreEqual("""{"breakpoints":[]}""", functions.Arguments.GetRawText());
        // Only the filter the adapter marks as default is enabled.
        Assert.AreEqual("""{"filters":["uncaught"]}""", exceptions.Arguments.GetRawText());
        Assert.AreEqual("""{"seq":7,"type":"request","command":"configurationDone"}""", done.Raw);
        // Contract: the schema's required argument properties are present.
        AssertHasRequired("SetBreakpointsArguments", main);
        AssertHasRequired("SetFunctionBreakpointsArguments", functions);
        AssertHasRequired("SetExceptionBreakpointsArguments", exceptions);

        Assert.IsFalse(completedBeforeLaunchAnswer);
        Assert.AreEqual(DebugSessionState.Starting, stateBeforeLaunchAnswer);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(DebugSessionState.Running, session.State);
        Assert.AreSame(session.Capabilities, result.Value.Capabilities);
        Assert.HasCount(2, result.Value.Breakpoints);
        var mainResult = result.Value.Breakpoints[0];
        Assert.AreEqual("/work/main.c", mainResult.Source.Path);
        Assert.IsNull(mainResult.Error);
        Assert.HasCount(2, mainResult.Breakpoints);
        Assert.IsTrue(mainResult.Breakpoints[0].Verified);
        Assert.AreEqual(3, mainResult.Breakpoints[0].Line);
        Assert.IsFalse(mainResult.Breakpoints[1].Verified);
        Assert.AreEqual("No code at line 9", mainResult.Breakpoints[1].Message);
        Assert.AreEqual("pending", mainResult.Breakpoints[1].Reason);
        var utilBreakpoint = result.Value.Breakpoints[1].Breakpoints.Single();
        Assert.AreEqual(3, utilBreakpoint.Id);
        Assert.AreEqual(15, utilBreakpoint.Line);
        Assert.AreEqual("/work/util.c", utilBreakpoint.Source!.Path);
    }

    [TestMethod]
    public async Task StartAsync_AdapterIsReadyAndAnswersLaunchAtOnce_StillConfiguresBeforeCompleting()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        // The opposite adapter style: `initialized` comes right behind the initialize response, in the same
        // packet, and the launch request is answered before any configuration.
        var starting = session.StartAsync([UtilBreakpoints]);
        var initialize = await adapter.ReceiveAsync("initialize");
        await adapter.SendTogetherAsync(
            $$$"""{"seq":$seq,"type":"response","request_seq":{{{initialize.Seq}}},"success":true,"command":"initialize","body":{"supportsConfigurationDoneRequest":true}}""",
            """{"seq":$seq,"type":"event","event":"initialized"}""");
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.RespondAsync(launch);
        await session.WaitForStateAsync(DebugSessionState.Running);
        var breakpoints = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(breakpoints, """{"breakpoints":[{"verified":true,"line":14}]}""");
        var done = await adapter.ReceiveAsync("configurationDone");
        var completedBeforeConfigurationDone = starting.IsCompleted;
        await adapter.RespondAsync(done);
        var result = await starting.WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "initialize", "launch", "setBreakpoints", "configurationDone" }, adapter.ReceivedCommands.ToList());
        Assert.IsFalse(completedBeforeConfigurationDone);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.IsTrue(result.Value.Breakpoints.Single().Breakpoints.Single().Verified);
        Assert.AreEqual(DebugSessionState.Running, session.State);
    }

    [TestMethod]
    public async Task StartAsync_AdapterWithoutConfigurationDone_EndsConfigurationWithSetExceptionBreakpoints()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var starting = session.StartAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), "{}");
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        var exceptions = await adapter.ReceiveAsync("setExceptionBreakpoints");
        await adapter.RespondAsync(exceptions);
        await adapter.RespondAsync(launch);
        var result = await starting.WaitAsync(Patience);
        var threads = session.RequestAsync("threads");
        var next = await adapter.ReceiveAsync();
        await adapter.RespondAsync(next, """{"threads":[]}""");
        await threads.WaitAsync(Patience);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual("""{"filters":[]}""", exceptions.Arguments.GetRawText());
        // Neither configurationDone nor setFunctionBreakpoints was sent to an adapter that reported neither.
        CollectionAssert.AreEqual(new[] { "initialize", "launch", "setExceptionBreakpoints", "threads" }, adapter.ReceivedCommands.ToList());
        Assert.AreEqual(4, next.Seq);
    }

    [TestMethod]
    public async Task StartAsync_AttachConfiguration_SendsAttachWithItsArguments()
    {
        var adapter = new FakeDebugAdapter();
        var configuration = DebugConfiguration.Parse("""{"name":"Attach","type":"fake","request":"attach","pid":4242,"waitFor":true}""", Catalog).Value;
        await using var session = NewSession(adapter, configuration: configuration);

        var result = await session.StartWithAsync(adapter);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual("""{"seq":2,"type":"request","command":"attach","arguments":{"pid":4242,"waitFor":true}}""", adapter.Received[1].Raw);
        CollectionAssert.AreEqual(new[] { "initialize", "attach", "configurationDone" }, adapter.ReceivedCommands.ToList());
        Assert.AreEqual(DebugSessionState.Running, session.State);
    }

    [TestMethod]
    public async Task StartAsync_StoppedOnEntryBeforeTheLaunchAnswer_IsStoppedNotRunning()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter, configuration: Launch(""","stopOnEntry":true"""));
        var changes = new List<DebugSessionStateChange>();
        session.StateChanged += changes.Add;

        var result = await session.StartWithAsync(adapter, () => adapter.StopAsync(session));

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(DebugSessionState.Stopped, session.State);
        CollectionAssert.AreEqual(
            new[] { new DebugSessionStateChange(DebugSessionState.Starting, DebugSessionState.Stopped, DebugSessionTrigger.Stopped) },
            changes);
        Assert.AreEqual("""{"program":"/work/app","stopOnEntry":true}""", adapter.Received[1].Arguments.GetRawText());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartAsync_LaunchRejected_FailsAtOnceAndEndsTheSession(bool afterConfiguration)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var starting = session.StartAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        var launch = await adapter.ReceiveAsync("launch");
        if (afterConfiguration)
        {
            await adapter.EventAsync("initialized");
            await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        }

        // Without the initialized event the client must not keep waiting for it once the launch has failed.
        await adapter.FailAsync(launch, "launch failed", """{"error":{"id":2,"format":"Program '{path}' was not found","variables":{"path":"/work/app"}}}""");
        var result = await starting.WaitAsync(Patience);
        var afterwards = await session.RequestAsync("threads");

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("Program '/work/app' was not found", result.Error.Message);
        Assert.AreEqual("launch", result.Error.Details!["command"]);
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
        Assert.AreEqual(ErrorCodes.InvalidState, afterwards.Error!.Code);
    }

    [TestMethod]
    public async Task StartAsync_AdapterRejectsOneSourcesBreakpoints_StartsAndReportsThatSource()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var starting = session.StartAsync([MainBreakpoints, UtilBreakpoints]);
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.FailAsync(await adapter.ReceiveAsync("setBreakpoints"), "source not found");
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), """{"breakpoints":[{"verified":true,"line":14}]}""");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var result = await starting.WaitAsync(Patience);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(DebugSessionState.Running, session.State);
        var rejected = result.Value.Breakpoints[0];
        Assert.AreEqual("/work/main.c", rejected.Source.Path);
        Assert.IsEmpty(rejected.Breakpoints);
        Assert.AreEqual(ErrorCodes.ProviderFailure, rejected.Error!.Code);
        Assert.AreEqual("source not found", rejected.Error.Message);
        Assert.IsNull(result.Value.Breakpoints[1].Error);
        Assert.IsTrue(result.Value.Breakpoints[1].Breakpoints.Single().Verified);
    }

    [TestMethod]
    [DataRow("""{"breakpoints":[]}""")]
    [DataRow("""{"breakpoints":[{"line":14}]}""")]
    [DataRow("""{"breakpoints":null}""")]
    [DataRow("""[]""")]
    public async Task StartAsync_SetBreakpointsResponseViolatesTheSpecification_Fails(string body)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var starting = session.StartAsync([UtilBreakpoints]);
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), body);
        var result = await starting.WaitAsync(Patience);

        // One breakpoint was requested: the response must hold exactly one Breakpoint with its required `verified`.
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("malformed_response", result.Error.Details!["reason"]);
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartAsync_AdapterExitsMidSequence_FailsAndEndsTheSession(bool duringConfiguration)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var starting = session.StartAsync([UtilBreakpoints]);
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        await adapter.ReceiveAsync("launch");
        if (duringConfiguration)
        {
            await adapter.EventAsync("initialized");
            await adapter.ReceiveAsync("setBreakpoints");
        }

        adapter.Disconnect();
        var result = await starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("disconnected", result.Error.Details!["reason"]);
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    public async Task StartAsync_AdapterNeverBecomesReady_TimesOutAndEndsTheSession()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time, StartTimeout = TimeSpan.FromSeconds(20) });

        var starting = session.StartAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        await adapter.ReceiveAsync("launch");
        time.Advance(TimeSpan.FromSeconds(19));
        var completedEarly = starting.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(1));
        var result = await starting.WaitAsync(Patience);

        Assert.IsFalse(completedEarly);
        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
        Assert.AreEqual("start_timeout", result.Error.Details!["reason"]);
        Assert.AreEqual("The debug adapter did not finish starting (launch) within 20 s.", result.Error.Message);
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    public async Task StartAsync_CallerCancelsWhileWaitingForTheAdapter_IsCancelledAndEndsTheSession()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        using var cancellation = new CancellationTokenSource();

        var starting = session.StartAsync(null, cancellation.Token);
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.ReceiveAsync("configurationDone");
        await cancellation.CancelAsync();
        var result = await starting.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
    }

    [TestMethod]
    public async Task StartAsync_SecondCall_IsRejectedAndTheRunningSessionIsUntouched()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        var first = await session.StartWithAsync(adapter);

        var second = await session.StartAsync().WaitAsync(Patience);
        var threads = session.RequestAsync("threads");
        var next = await adapter.ReceiveAsync();
        await adapter.RespondAsync(next, """{"threads":[{"id":1,"name":"main"}]}""");
        var answered = await threads.WaitAsync(Patience);

        Assert.IsTrue(first.IsSuccess, first.ToString());
        Assert.AreEqual(ErrorCodes.InvalidState, second.Error!.Code);
        Assert.AreEqual("already_initialized", second.Error.Details!["reason"]);
        Assert.AreEqual(DebugSessionState.Running, session.State);
        Assert.AreEqual("threads", next.Command);
        Assert.IsTrue(answered.IsSuccess, answered.ToString());
    }

    [TestMethod]
    public async Task StartAsync_SourceWithoutIdentityOrListedTwice_IsRejectedBeforeAnythingIsSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var unidentified = await session.StartAsync([new SourceBreakpoints(new Source { Name = "main.c" }, [new SourceBreakpoint { Line = 1 }])]);
        var duplicated = await session.StartAsync([UtilBreakpoints, MainBreakpoints, UtilBreakpoints]);
        // Nothing was sent, so the session can still be started: its first request is initialize.
        var started = await session.StartWithAsync(adapter);

        Assert.AreEqual(ErrorCodes.InvalidArgument, unidentified.Error!.Code);
        Assert.AreEqual("invalid_source", unidentified.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, duplicated.Error!.Code);
        Assert.AreEqual("duplicate_source", duplicated.Error.Details!["reason"]);
        Assert.IsTrue(started.IsSuccess, started.ToString());
        Assert.AreEqual(1, adapter.Received[0].Seq);
    }

    private static void AssertHasRequired(string argumentsDefinition, FakeRequest request)
    {
        foreach (var required in DapSpec.Required(argumentsDefinition))
        {
            Assert.IsTrue(request.Arguments.TryGetProperty(required, out _), $"{request.Command} lacks required '{required}'.");
        }
    }
}
