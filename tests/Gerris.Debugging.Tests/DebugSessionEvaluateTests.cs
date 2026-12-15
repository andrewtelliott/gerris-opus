using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Tests.Spec;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-177: context and frame are forwarded; read-only permission cannot evaluate arbitrary expressions.
/// </summary>
[TestClass]
public sealed class DebugSessionEvaluateTests
{
    private const string ContextCapabilities = """{"supportsEvaluateForHovers":true,"supportsClipboardContext":true}""";

    [TestMethod]
    [DataRow(EvaluateContext.Watch, "watch")]
    [DataRow(EvaluateContext.Repl, "repl")]
    [DataRow(EvaluateContext.Hover, "hover")]
    [DataRow(EvaluateContext.Clipboard, "clipboard")]
    [DataRow(EvaluateContext.Variables, "variables")]
    public async Task EvaluateAsync_InAFrame_ForwardsExpressionFrameAndContext(EvaluateContext context, string wireContext)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, ContextCapabilities);
        var frame = await BreakAsync(adapter, session, frameId: 1003);

        var evaluating = session.EvaluateAsync("items[i].name", context, EvaluationPermission.Execute, frame);
        var request = await adapter.ReceiveAsync("evaluate");
        await adapter.RespondAsync(request, """{"result":"ada","variablesReference":0}""");
        var result = await evaluating.WaitAsync(Patience);

        Assert.AreEqual($$"""{"expression":"items[i].name","frameId":1003,"context":"{{wireContext}}"}""", request.Arguments.GetRawText());
        Assert.AreEqual("ada", result.Value.Result);
        // Contract: only properties EvaluateArguments defines, with its JSON types, and one of its context values.
        var schema = DapSpec.Properties("EvaluateArguments");
        foreach (var argument in request.Arguments.EnumerateObject())
        {
            Assert.IsTrue(schema.TryGetProperty(argument.Name, out var property), $"'{argument.Name}' is not an EvaluateArguments property.");
            var expected = property.GetProperty("type").GetString() == "integer" ? JsonValueKind.Number : JsonValueKind.String;
            Assert.AreEqual(expected, argument.Value.ValueKind, argument.Name);
        }

        var contexts = schema.GetProperty("context").GetProperty("_enum").EnumerateArray().Select(value => value.GetString()).ToArray();
        CollectionAssert.Contains(contexts, wireContext);
        Assert.HasCount(Enum.GetValues<EvaluateContext>().Length, contexts);
    }

    [TestMethod]
    public async Task EvaluateAsync_WithoutAFrame_EvaluatesInTheGlobalScopeOfARunningSession()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.StartWithAsync(adapter);

        var evaluating = session.EvaluateAsync("counter", EvaluateContext.Repl, EvaluationPermission.Execute);
        var request = await adapter.ReceiveAsync("evaluate");
        await adapter.RespondAsync(request, """{"result":"3","variablesReference":0}""");
        var result = await evaluating.WaitAsync(Patience);

        // "If not specified, the expression is evaluated in the global scope."
        Assert.AreEqual("""{"expression":"counter","context":"repl"}""", request.Arguments.GetRawText());
        Assert.AreEqual(DebugSessionState.Running, session.State);
        Assert.AreEqual("3", result.Value.Result);
    }

    [TestMethod]
    public async Task EvaluateAsync_StructuredResult_KeepsEveryResponseMemberAndTheStopItBelongsTo()
    {
        const string Body = """{"result":"Point","type":"struct Point","presentationHint":{"kind":"data","attributes":["readOnly"]},"variablesReference":12,"namedVariables":2,"indexedVariables":0,"memoryReference":"0x16fdff0a0","valueLocationReference":5}""";
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);

        var evaluating = session.EvaluateAsync("origin", EvaluateContext.Variables, EvaluationPermission.Execute, frame);
        await adapter.RespondAsync(await adapter.ReceiveAsync("evaluate"), Body);
        var result = (await evaluating.WaitAsync(Patience)).Value;

        // The fixture is a response the schema allows, with every member it defines.
        var schema = DapSpec.Message("EvaluateResponse").GetProperty("properties").GetProperty("body").GetProperty("properties");
        CollectionAssert.AreEquivalent(
            schema.EnumerateObject().Select(property => property.Name).ToArray(),
            SessionTesting.Json(Body).EnumerateObject().Select(member => member.Name).ToArray());
        Assert.AreEqual("Point", result.Result);
        Assert.AreEqual("struct Point", result.Type);
        Assert.AreEqual("data", result.PresentationHint!.Kind);
        CollectionAssert.AreEqual(new[] { "readOnly" }, result.PresentationHint.Attributes);
        Assert.AreEqual(12, result.VariablesReference);
        Assert.AreEqual(2, result.NamedVariables);
        Assert.AreEqual(0, result.IndexedVariables);
        Assert.AreEqual("0x16fdff0a0", result.MemoryReference);
        Assert.AreEqual(5, result.ValueLocationReference);
        // Children are read with the variables request "as long as execution remains suspended".
        Assert.AreEqual(session.StopGeneration, result.Generation);
        Assert.AreEqual(new VariablesHandle(12, frame.StopGeneration), result.Children);
    }

    [TestMethod]
    [DataRow(EvaluateContext.Watch)]
    [DataRow(EvaluateContext.Repl)]
    [DataRow(EvaluateContext.Hover)]
    [DataRow(EvaluateContext.Clipboard)]
    [DataRow(EvaluateContext.Variables)]
    public async Task EvaluateAsync_ReadOnlyPermission_IsDeniedAndNeverReachesTheAdapter(EvaluateContext context)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, ContextCapabilities);
        var frame = await BreakAsync(adapter, session);

        var inFrame = await session.EvaluateAsync("account.Close()", context, EvaluationPermission.ReadOnly, frame).WaitAsync(Patience);
        // A permission the caller never set must not allow execution either.
        var unset = await session.EvaluateAsync("account.Close()", context, default).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.PermissionDenied, inFrame.Error!.Code);
        Assert.AreEqual("execution_not_permitted", inFrame.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.PermissionDenied, unset.Error!.Code);
        await AssertOnlyInitializeWasSentAsync(session, adapter);
    }

    [TestMethod]
    public async Task EvaluateAsync_FrameFromAnEarlierStop_IsStaleAndNeverReachesTheAdapter()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var earlier = await BreakAsync(adapter, session);

        await ResumeAsync(adapter, session);
        var whileRunning = await session.EvaluateAsync("x", EvaluateContext.Watch, EvaluationPermission.Execute, earlier).WaitAsync(Patience);
        var current = await BreakAsync(adapter, session);
        var afterNextStop = await session.EvaluateAsync("x", EvaluateContext.Watch, EvaluationPermission.Execute, earlier).WaitAsync(Patience);
        var evaluating = session.EvaluateAsync("x", EvaluateContext.Watch, EvaluationPermission.Execute, current);
        var request = await adapter.ReceiveAsync("evaluate");
        await adapter.RespondAsync(request, """{"result":"1","variablesReference":0}""");
        var fresh = await evaluating.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.StaleVersion, whileRunning.Error!.Code);
        Assert.AreEqual("stale_frame", whileRunning.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.StaleVersion, afterNextStop.Error!.Code);
        // The first request after initialize is the evaluation in the current frame.
        Assert.AreEqual(2, request.Seq);
        Assert.IsTrue(fresh.IsSuccess, fresh.ToString());
        Assert.AreEqual(current.StopGeneration, fresh.Value.Generation);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" \t")]
    public async Task EvaluateAsync_EmptyExpression_IsInvalidAndNeverReachesTheAdapter(string expression)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);

        var result = await session.EvaluateAsync(expression, EvaluateContext.Repl, EvaluationPermission.Execute, frame).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual("empty_expression", result.Error.Details!["reason"]);
        await AssertOnlyInitializeWasSentAsync(session, adapter);
    }

    [TestMethod]
    [DataRow(EvaluateContext.Hover, "supportsEvaluateForHovers")]
    [DataRow(EvaluateContext.Clipboard, "supportsClipboardContext")]
    public async Task EvaluateAsync_ContextTheAdapterDidNotReport_IsUnsupportedAndNeverReachesTheAdapter(EvaluateContext context, string capability)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);

        var result = await session.EvaluateAsync("x", context, EvaluationPermission.Execute, frame).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("capability_missing", result.Error.Details!["reason"]);
        Assert.AreEqual(capability, result.Error.Details["capability"]);
        await AssertOnlyInitializeWasSentAsync(session, adapter);
    }

    [TestMethod]
    public async Task EvaluateAsync_BeforeTheDebuggeeStarted_IsInvalidState()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);

        var result = await session.EvaluateAsync("x", EvaluateContext.Repl, EvaluationPermission.Execute).WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual("starting", result.Error.Details!["state"]);
    }

    [TestMethod]
    public async Task EvaluateAsync_AdapterRejectsTheExpression_ReturnsTheAdaptersError()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);

        var evaluating = session.EvaluateAsync("nope + 1", EvaluateContext.Repl, EvaluationPermission.Execute, frame);
        await adapter.FailAsync(await adapter.ReceiveAsync("evaluate"), null, """{"error":{"id":3,"format":"use of undeclared identifier '{name}'","variables":{"name":"nope"}}}""");
        var result = await evaluating.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("request_failed", result.Error.Details!["reason"]);
        Assert.AreEqual("use of undeclared identifier 'nope'", result.Error.Message);
    }

    [TestMethod]
    [DataRow("""{"result":"1"}""")]
    [DataRow("""{"variablesReference":0}""")]
    [DataRow("""{"result":null,"variablesReference":0}""")]
    [DataRow("""{"result":"1","variablesReference":"none"}""")]
    [DataRow("null")]
    public async Task EvaluateAsync_ResponseWithoutTheRequiredMembers_IsAProviderFailure(string body)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);

        var evaluating = session.EvaluateAsync("x", EvaluateContext.Watch, EvaluationPermission.Execute, frame);
        await adapter.RespondAsync(await adapter.ReceiveAsync("evaluate"), body);
        var result = await evaluating.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("malformed_response", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task EvaluateAsync_AdapterDoesNotAnswerWithinTheCallersLimit_TimesOut()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time });
        await session.HandshakeAsync(adapter);
        var frame = await BreakAsync(adapter, session);

        var evaluating = session.EvaluateAsync("spin()", EvaluateContext.Repl, EvaluationPermission.Execute, frame, TimeSpan.FromSeconds(2));
        await adapter.ReceiveAsync("evaluate");
        time.Advance(TimeSpan.FromSeconds(1.9));
        var stillPending = !evaluating.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(0.1));
        var result = await evaluating.WaitAsync(Patience);

        Assert.IsTrue(stillPending);
        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
    }

    /// <summary>The adapter reports a stop; returns a frame of that stop as a stack trace would.</summary>
    internal static async Task<StackFrameHandle> BreakAsync(FakeDebugAdapter adapter, DebugSession session, int frameId = 1000)
    {
        await adapter.StopAsync(session);
        return new StackFrameHandle(1, frameId, session.StopGeneration);
    }

    /// <summary>The adapter reports that every thread continued and the session has seen it.</summary>
    internal static async Task ResumeAsync(FakeDebugAdapter adapter, DebugSession session)
    {
        await adapter.EventAsync("continued", """{"threadId":1,"allThreadsContinued":true}""");
        await session.WaitForStateAsync(DebugSessionState.Running);
    }

    /// <summary>
    /// For a session that was only initialized (<c>seq</c> 1): the next request the adapter sees is the marker
    /// sent here, with <c>seq</c> 2, so nothing was sent in between.
    /// </summary>
    internal static async Task AssertOnlyInitializeWasSentAsync(DebugSession session, FakeDebugAdapter adapter)
    {
        var marker = session.RequestAsync("threads");
        var next = await adapter.ReceiveAsync();
        await adapter.RespondAsync(next, """{"threads":[]}""");
        await marker.WaitAsync(Patience);

        Assert.AreEqual("threads", next.Command, next.Raw);
        Assert.AreEqual(2, next.Seq, next.Raw);
    }
}
