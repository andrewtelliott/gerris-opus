using System.Text.Json;
using System.Text.RegularExpressions;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-160: the fake adapter reports supportsSetVariable and other flags; unsupported operations return structured errors.
/// </summary>
[TestClass]
public sealed partial class DebugSessionInitializeTests
{
    [TestMethod]
    public async Task InitializeAsync_SendsTheClientDescriptionFirst_AndRecordsTheAdapterFlags()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var initializing = session.InitializeAsync();
        var request = await adapter.ReceiveAsync();
        var before = session.Capabilities;
        await adapter.RespondAsync(request, """
            {
              "supportsConfigurationDoneRequest": true,
              "supportsSetVariable": true,
              "supportsStepBack": false,
              "supportsCancelRequest": true,
              "exceptionBreakpointFilters": [{"filter":"uncaught","label":"Uncaught exceptions","default":true}]
            }
            """);
        var result = await initializing.WaitAsync(Patience);

        Assert.AreEqual(1, request.Seq);
        Assert.AreEqual(
            """{"seq":1,"type":"request","command":"initialize","arguments":{"clientID":"gerris","clientName":"Gerris","adapterID":"fake","locale":"en-US","linesStartAt1":true,"columnsStartAt1":true,"pathFormat":"path","supportsVariableType":true,"supportsVariablePaging":true}}""",
            request.Raw);
        // Contract: only properties the schema defines, with the JSON types it defines, including the required ones.
        var schema = DapSpec.Properties("InitializeRequestArguments");
        foreach (var argument in request.Arguments.EnumerateObject())
        {
            Assert.IsTrue(schema.TryGetProperty(argument.Name, out var property), $"'{argument.Name}' is not an InitializeRequestArguments property.");
            var expected = property.GetProperty("type").GetString() == "boolean" ? JsonValueKind.True : JsonValueKind.String;
            Assert.AreEqual(expected, argument.Value.ValueKind, argument.Name);
        }

        foreach (var required in DapSpec.Required("InitializeRequestArguments"))
        {
            Assert.IsTrue(request.Arguments.TryGetProperty(required, out _), $"initialize lacks required '{required}'.");
        }

        Assert.IsEmpty(before.Flags);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreSame(result.Value, session.Capabilities);
        Assert.IsTrue(session.Capabilities.Supports(DapCapability.SupportsSetVariable));
        Assert.IsTrue(session.Capabilities.Supports(DapCapability.SupportsConfigurationDoneRequest));
        Assert.IsFalse(session.Capabilities.Supports(DapCapability.SupportsStepBack));
        Assert.IsFalse(session.Capabilities.Supports(DapCapability.SupportsSetExpression));
        Assert.AreEqual("uncaught", session.Capabilities.ExceptionBreakpointFilters.Single().Filter);
    }

    [TestMethod]
    [DataRow("setExpression", DapCapability.SupportsSetExpression)]
    [DataRow("stepBack", DapCapability.SupportsStepBack)]
    [DataRow("reverseContinue", DapCapability.SupportsStepBack)]
    [DataRow("restartFrame", DapCapability.SupportsRestartFrame)]
    [DataRow("gotoTargets", DapCapability.SupportsGotoTargetsRequest)]
    [DataRow("completions", DapCapability.SupportsCompletionsRequest)]
    [DataRow("readMemory", DapCapability.SupportsReadMemoryRequest)]
    [DataRow("terminate", DapCapability.SupportsTerminateRequest)]
    [DataRow("setExceptionBreakpoints", "exceptionBreakpointFilters")]
    public async Task RequestAsync_OperationTheAdapterDidNotReport_IsUnsupportedAndNeverSent(string command, string capability)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, """{"supportsSetVariable":true,"supportsStepBack":false}""");
        await adapter.StopAsync(session);

        var rejected = await session.RequestAsync(command, Json("""{"threadId":1}"""));
        var supported = session.RequestAsync("setVariable", Json("""{"variablesReference":5,"name":"count","value":"2"}"""));
        var next = await adapter.ReceiveAsync();
        await adapter.RespondAsync(next, """{"value":"2"}""");

        Assert.IsFalse(rejected.IsSuccess);
        Assert.AreEqual(ErrorCodes.Unsupported, rejected.Error.Code);
        Assert.AreEqual("capability_missing", rejected.Error.Details!["reason"]);
        Assert.AreEqual(command, rejected.Error.Details["command"]);
        Assert.AreEqual(capability, rejected.Error.Details["capability"]);
        Assert.AreEqual($"The 'fake' debug adapter does not support '{command}' (capability {capability}).", rejected.Error.Message);
        // The adapter saw nothing between initialize and the supported request.
        Assert.AreEqual("setVariable", next.Command);
        Assert.AreEqual(2, next.Seq);
        Assert.AreEqual("2", (await supported.WaitAsync(Patience)).Value.GetProperty("value").GetString());
    }

    [TestMethod]
    public async Task CapabilitiesEvent_ChangesWhatIsSupported()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        var changes = new List<DebugAdapterCapabilities>();
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.CapabilitiesChanged += capabilities =>
        {
            changes.Add(capabilities);
            if (changes.Count == 2)
            {
                updated.TrySetResult();
            }
        };
        await session.HandshakeAsync(adapter, """{"supportsSetVariable":true,"supportsRestartFrame":true}""");
        await adapter.StopAsync(session);
        var before = await session.RequestAsync("stepBack", Json("""{"threadId":1}"""));

        await adapter.EventAsync("capabilities", """{"capabilities":{"supportsStepBack":true,"supportsRestartFrame":false}}""");
        await updated.Task.WaitAsync(Patience);
        var restartFrame = await session.RequestAsync("restartFrame", Json("""{"frameId":1}"""));
        var stepBack = session.RequestAsync("stepBack", Json("""{"threadId":1}"""));
        await adapter.RespondAsync(await adapter.ReceiveAsync("stepBack"));

        Assert.AreEqual(ErrorCodes.Unsupported, before.Error!.Code);
        Assert.IsTrue((await stepBack.WaitAsync(Patience)).IsSuccess);
        Assert.AreEqual(ErrorCodes.Unsupported, restartFrame.Error!.Code);
        Assert.IsTrue(session.Capabilities.Supports(DapCapability.SupportsSetVariable));
        Assert.AreSame(changes[1], session.Capabilities);
    }

    [TestMethod]
    [DataRow("""{"error":{"id":3,"format":"Adapter licence expired"}}""", null, "request_failed", "Adapter licence expired")]
    [DataRow(null, """{"supportsSetVariable":"yes"}""", "malformed_capabilities", "Capability 'supportsSetVariable' must be a boolean, not String.")]
    public async Task InitializeAsync_RejectedOrMalformed_FailsAndEndsTheSession(string? errorBody, string? capabilities, string reason, string message)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var initializing = session.InitializeAsync();
        var request = await adapter.ReceiveAsync("initialize");
        await (errorBody is null ? adapter.RespondAsync(request, capabilities) : adapter.FailAsync(request, "failed", errorBody));
        var result = await initializing.WaitAsync(Patience);
        var afterwards = await session.RequestAsync("threads").WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual(reason, result.Error.Details!["reason"]);
        Assert.AreEqual(message, result.Error.Message);
        // The session is over: later requests fail locally and the adapter is never contacted again.
        Assert.IsFalse(afterwards.IsSuccess);
        CollectionAssert.AreEqual(new[] { "initialize" }, adapter.ReceivedCommands.ToList());
    }

    [TestMethod]
    public async Task InitializeAsync_AdapterNeverAnswers_TimesOutAndEndsTheSession()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time, RequestTimeout = TimeSpan.FromSeconds(8) });

        var initializing = session.InitializeAsync();
        await adapter.ReceiveAsync("initialize");
        time.Advance(TimeSpan.FromSeconds(8));
        var result = await initializing.WaitAsync(Patience);
        var afterwards = await session.RequestAsync("disconnect").WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
        Assert.AreEqual("The debug adapter did not answer 'initialize' within 8 s.", result.Error.Message);
        // The session is over: nothing else is sent to an adapter that never answered initialize.
        Assert.AreEqual(ErrorCodes.InvalidState, afterwards.Error!.Code);
        Assert.AreEqual("not_initialized", afterwards.Error.Details!["reason"]);
        CollectionAssert.AreEqual(new[] { "initialize" }, adapter.ReceivedCommands.ToList());
    }

    [TestMethod]
    public async Task InitializeAsync_SecondCall_IsRejectedWithoutASecondRequest()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, """{"supportsSetVariable":true}""");

        var second = await session.InitializeAsync().WaitAsync(Patience);
        var following = session.RequestAsync("disconnect");
        var next = await adapter.ReceiveAsync();
        await adapter.RespondAsync(next);
        await following.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, second.Error!.Code);
        Assert.AreEqual("already_initialized", second.Error.Details!["reason"]);
        Assert.AreEqual("disconnect", next.Command);
        Assert.AreEqual(2, next.Seq);
    }

    [TestMethod]
    [DataRow("threads", "not_initialized")]
    [DataRow("setVariable", "not_initialized")]
    [DataRow("disconnect", "not_initialized")]
    [DataRow("initialize", "lifecycle_command")]
    [DataRow("launch", "lifecycle_command")]
    [DataRow("attach", "lifecycle_command")]
    [DataRow("configurationDone", "lifecycle_command")]
    public async Task RequestAsync_BeforeInitializeOrLifecycleCommand_IsRejected(string command, string reason)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var result = await session.RequestAsync(command);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual(reason, result.Error.Details!["reason"]);
    }

    [TestMethod]
    public void CapabilityGatedCommands_MatchTheSpecificationSchema()
    {
        // Every request whose description says "Clients should only call this request if the (corresponding)
        // capability `X` is true" is gated on X, and nothing else is.
        var fromSchema = new Dictionary<string, string>();
        foreach (var definition in DapSpec.Definitions.EnumerateObject().Where(d => d.Name.EndsWith("Request", StringComparison.Ordinal) && d.Name != "Request"))
        {
            var specific = definition.Value.GetProperty("allOf")[1];
            var match = OnlyIfCapability().Match(specific.TryGetProperty("description", out var description) ? description.GetString()! : string.Empty);
            if (match.Success)
            {
                fromSchema[specific.GetProperty("properties").GetProperty("command").GetProperty("enum")[0].GetString()!] = match.Groups[1].Value;
            }
        }

        Assert.HasCount(25, fromSchema);
        CollectionAssert.AreEquivalent(fromSchema.ToList(), DapCommands.CapabilityGated.ToList());
        foreach (var capability in DapCommands.CapabilityGated.Values)
        {
            Assert.Contains(capability, DapCapability.All);
        }

        StringAssert.Contains(
            DapSpec.Message("SetExceptionBreakpointsRequest").GetProperty("description").GetString(),
            "Clients should only call this request if the corresponding capability `exceptionBreakpointFilters` returns one or more filters.");
    }

    [GeneratedRegex("Clients should only call this request if the (?:corresponding )?capability `(\\w+)` is true")]
    private static partial Regex OnlyIfCapability();
}
