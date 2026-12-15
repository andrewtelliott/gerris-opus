using System.Text.Json;
using System.Text.Json.Nodes;
using Gerris.Core.Results;
using Gerris.Debugging.Tests.Spec;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-173: frame paging preserves order, source location and thread identity.
/// G-174: locals/globals and expensive scope flags are preserved; a stale frame is rejected.
/// </summary>
[TestClass]
public sealed class DebugSessionStackTests
{
    private const string DelayedLoading = """{"supportsDelayedStackTraceLoading":true}""";

    [TestMethod]
    public async Task StackTraceAsync_AdapterWithDelayedLoading_RequestsEachPageAndKeepsFrameOrder()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, DelayedLoading);
        await BreakAsync(adapter, session);

        var (first, firstRequest) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(10, "leaf")}},{{Frame(11, "helper")}}],"totalFrames":5}""", threadId: 7, levels: 2);
        var (second, secondRequest) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(12, "work")}},{{Frame(13, "run")}}],"totalFrames":5}""", threadId: 7, startFrame: 2, levels: 2);
        var (third, thirdRequest) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(14, "main")}}],"totalFrames":5}""", threadId: 7, startFrame: 4, levels: 2);

        // "if omitted frames start at 0": the first page does not need startFrame.
        Assert.AreEqual("""{"threadId":7,"levels":2}""", firstRequest.Arguments.GetRawText());
        Assert.AreEqual("""{"threadId":7,"startFrame":2,"levels":2}""", secondRequest.Arguments.GetRawText());
        Assert.AreEqual("""{"threadId":7,"startFrame":4,"levels":2}""", thirdRequest.Arguments.GetRawText());
        AssertMatchesSchema("StackTraceArguments", firstRequest);
        AssertMatchesSchema("StackTraceArguments", thirdRequest);
        var pages = new[] { first.Value, second.Value, third.Value };
        var frames = pages.SelectMany(page => page.Frames).ToArray();
        CollectionAssert.AreEqual(new[] { "leaf", "helper", "work", "run", "main" }, frames.Select(frame => frame.Name).ToArray());
        CollectionAssert.AreEqual(new[] { 10, 11, 12, 13, 14 }, frames.Select(frame => frame.Handle.FrameId).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 2, 4 }, pages.Select(page => page.StartFrame).ToArray());
        CollectionAssert.AreEqual(new long?[] { 5, 5, 5 }, pages.Select(page => page.TotalFrames).ToArray());
        // The last page is shorter than requested: the end of the stack.
        CollectionAssert.AreEqual(new[] { true, true, false }, pages.Select(page => page.HasMore).ToArray());
    }

    [TestMethod]
    public async Task StackTraceAsync_AdapterWithoutDelayedLoading_RequestsTheWholeStackAndCutsThePageFromIt()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await BreakAsync(adapter, session);
        var stack = $$"""{"stackFrames":[{{Frame(10, "leaf")}},{{Frame(11, "helper")}},{{Frame(12, "run")}},{{Frame(13, "main")}}]}""";

        var (middle, middleRequest) = await StackTraceAsync(session, adapter, stack, startFrame: 1, levels: 2);
        var (last, lastRequest) = await StackTraceAsync(session, adapter, stack, startFrame: 3, levels: 2);
        var (beyond, _) = await StackTraceAsync(session, adapter, stack, startFrame: 9, levels: 2);
        var (whole, _) = await StackTraceAsync(session, adapter, stack);

        // Without the capability the adapter may ignore startFrame/levels, so they are not sent.
        Assert.AreEqual("""{"threadId":1}""", middleRequest.Arguments.GetRawText());
        Assert.AreEqual("""{"threadId":1}""", lastRequest.Arguments.GetRawText());
        CollectionAssert.AreEqual(new[] { "helper", "run" }, middle.Value.Frames.Select(frame => frame.Name).ToArray());
        Assert.AreEqual(1, middle.Value.StartFrame);
        Assert.AreEqual(4L, middle.Value.TotalFrames);
        Assert.IsTrue(middle.Value.HasMore);
        CollectionAssert.AreEqual(new[] { "main" }, last.Value.Frames.Select(frame => frame.Name).ToArray());
        Assert.IsFalse(last.Value.HasMore);
        Assert.IsTrue(beyond.IsSuccess, beyond.ToString());
        Assert.IsEmpty(beyond.Value.Frames);
        Assert.AreEqual(4L, beyond.Value.TotalFrames);
        Assert.IsFalse(beyond.Value.HasMore);
        CollectionAssert.AreEqual(new[] { 10, 11, 12, 13 }, whole.Value.Frames.Select(frame => frame.Handle.FrameId).ToArray());
        Assert.IsFalse(whole.Value.HasMore);
    }

    [TestMethod]
    public async Task StackTraceAsync_EndOfStack_IsAShortPageTheReportedTotalOrAnEmptyPage()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, DelayedLoading);
        await BreakAsync(adapter, session);

        // No totalFrames: "a client is expected to request frames until a request returns less frames than requested".
        var (unknownTotal, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(10, "leaf")}},{{Frame(11, "helper")}}]}""", levels: 2);
        var (reachesTotal, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(12, "run")}},{{Frame(13, "main")}}],"totalFrames":4}""", startFrame: 2, levels: 2);
        var (pastTheEnd, pastTheEndRequest) = await StackTraceAsync(session, adapter, """{"stackFrames":[],"totalFrames":4}""", startFrame: 4, levels: 2);
        // "If the array has length zero, there are no stack frames available."
        var (emptyStack, _) = await StackTraceAsync(session, adapter, """{"stackFrames":[]}""", threadId: 2);

        Assert.IsNull(unknownTotal.Value.TotalFrames);
        Assert.IsTrue(unknownTotal.Value.HasMore);
        Assert.HasCount(2, reachesTotal.Value.Frames);
        Assert.IsFalse(reachesTotal.Value.HasMore);
        Assert.AreEqual("""{"threadId":1,"startFrame":4,"levels":2}""", pastTheEndRequest.Arguments.GetRawText());
        Assert.IsTrue(pastTheEnd.IsSuccess, pastTheEnd.ToString());
        Assert.IsEmpty(pastTheEnd.Value.Frames);
        Assert.AreEqual(4, pastTheEnd.Value.StartFrame);
        Assert.AreEqual(4L, pastTheEnd.Value.TotalFrames);
        Assert.IsFalse(pastTheEnd.Value.HasMore);
        Assert.IsTrue(emptyStack.IsSuccess, emptyStack.ToString());
        Assert.IsEmpty(emptyStack.Value.Frames);
        Assert.IsNull(emptyStack.Value.TotalFrames);
        Assert.IsFalse(emptyStack.Value.HasMore);
    }

    [TestMethod]
    public async Task StackTraceAsync_MapsSourceLocationAndPresentationHint_AndIgnoresPositionsOfFramesWithoutSource()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await BreakAsync(adapter, session);

        var (page, _) = await StackTraceAsync(session, adapter, """
            {"stackFrames":[
              {"id":1000,"name":"compute(int)","source":{"name":"math.c","path":"/work/src/math.c"},"line":42,"column":9,"endLine":42,"endColumn":17,"presentationHint":"normal"},
              {"id":1001,"name":"memcpy","source":{"name":"memcpy (disassembly)","sourceReference":17},"line":6,"column":0,"presentationHint":"subtle"},
              {"id":1002,"name":"[async boundary]","line":0,"column":0,"presentationHint":"label"},
              {"id":1003,"name":"start","line":7,"column":3}
            ]}
            """);

        Assert.IsTrue(page.IsSuccess, page.ToString());
        var frames = page.Value.Frames;
        Assert.HasCount(4, frames);
        Assert.AreEqual("compute(int)", frames[0].Name);
        Assert.AreEqual("/work/src/math.c", frames[0].Source!.Path);
        Assert.AreEqual("math.c", frames[0].Source!.Name);
        // The client declares linesStartAt1/columnsStartAt1, so the adapter's 1-based positions are kept as they are.
        Assert.AreEqual(42, frames[0].Line);
        Assert.AreEqual(9, frames[0].Column);
        Assert.AreEqual("normal", frames[0].PresentationHint);
        // A source the adapter serves itself has a name and a reference but no path; column 0 is "not known".
        Assert.IsNull(frames[1].Source!.Path);
        Assert.AreEqual("memcpy (disassembly)", frames[1].Source!.Name);
        Assert.AreEqual(17, frames[1].Source!.SourceReference);
        Assert.AreEqual(6, frames[1].Line);
        Assert.IsNull(frames[1].Column);
        Assert.AreEqual("subtle", frames[1].PresentationHint);
        Assert.IsNull(frames[2].Source);
        Assert.IsNull(frames[2].Line);
        Assert.IsNull(frames[2].Column);
        Assert.AreEqual("label", frames[2].PresentationHint);
        // "If the source attribute is missing … `line` is 0 and should be ignored by the client", whatever was sent.
        Assert.IsNull(frames[3].Source);
        Assert.IsNull(frames[3].Line);
        Assert.IsNull(frames[3].Column);
        Assert.IsNull(frames[3].PresentationHint);
    }

    [TestMethod]
    public async Task StackTraceAsync_InterleavedThreads_FramesKeepTheThreadAndStopTheyWereRequestedFor()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await BreakAsync(adapter, session);

        var worker = session.StackTraceAsync(3);
        var workerRequest = await adapter.ReceiveAsync("stackTrace");
        var main = session.StackTraceAsync(8);
        var mainRequest = await adapter.ReceiveAsync("stackTrace");
        // Answered in reverse order: each response belongs to the thread of its own request.
        await adapter.RespondAsync(mainRequest, $$"""{"stackFrames":[{{Frame(2000, "main")}}]}""");
        await adapter.RespondAsync(workerRequest, $$"""{"stackFrames":[{{Frame(1000, "poll")}},{{Frame(1001, "worker_main")}}]}""");
        var workerPage = await worker.WaitAsync(Patience);
        var mainPage = await main.WaitAsync(Patience);

        Assert.AreEqual(3, workerRequest.Arguments.GetProperty("threadId").GetInt32());
        Assert.AreEqual(8, mainRequest.Arguments.GetProperty("threadId").GetInt32());
        var generation = session.StopGeneration;
        CollectionAssert.AreEqual(
            new[] { new StackFrameHandle(3, 1000, generation), new StackFrameHandle(3, 1001, generation) },
            workerPage.Value.Frames.Select(frame => frame.Handle).ToArray());
        CollectionAssert.AreEqual(
            new[] { new StackFrameHandle(8, 2000, generation) },
            mainPage.Value.Frames.Select(frame => frame.Handle).ToArray());
        Assert.AreEqual("main", mainPage.Value.Frames[0].Name);
    }

    [TestMethod]
    public async Task StackTraceAsync_NegativeRangeOrSessionNotStopped_IsRejectedWithoutContactingTheAdapter()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter, DelayedLoading);

        var notStopped = await session.StackTraceAsync(1);
        await BreakAsync(adapter, session);
        var negativeStart = await session.StackTraceAsync(1, startFrame: -1);
        var negativeLevels = await session.StackTraceAsync(1, levels: -1);
        var (accepted, request) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(10, "main")}}]}""");

        Assert.AreEqual(ErrorCodes.InvalidState, notStopped.Error!.Code);
        Assert.AreEqual("illegal_in_state", notStopped.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, negativeStart.Error!.Code);
        Assert.AreEqual("invalid_range", negativeStart.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, negativeLevels.Error!.Code);
        Assert.IsTrue(accepted.IsSuccess, accepted.ToString());
        // initialize was request 1: nothing was sent for the three rejected calls.
        Assert.AreEqual(2, request.Seq);
    }

    [TestMethod]
    public async Task StackTraceAndScopes_AdapterFailureOrBodyWithoutTheList_AreErrorsNotEmptyResults()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await BreakAsync(adapter, session);

        var failing = session.StackTraceAsync(9);
        await adapter.FailAsync(await adapter.ReceiveAsync("stackTrace"), "thread 9 has exited");
        var failed = await failing.WaitAsync(Patience);
        var (noList, _) = await StackTraceAsync(session, adapter, """{"frames":[]}""");
        var (nullFrame, _) = await StackTraceAsync(session, adapter, """{"stackFrames":[null]}""");
        var (page, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(10, "main")}}]}""");
        var handle = page.Value.Frames[0].Handle;
        var failingScopes = session.ScopesAsync(handle);
        await adapter.FailAsync(await adapter.ReceiveAsync("scopes"), "frame is gone");
        var failedScopes = await failingScopes.WaitAsync(Patience);
        var noBody = session.ScopesAsync(handle);
        await adapter.RespondAsync(await adapter.ReceiveAsync("scopes"));
        var scopesWithoutBody = await noBody.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, failed.Error!.Code);
        Assert.AreEqual("request_failed", failed.Error.Details!["reason"]);
        Assert.AreEqual("thread 9 has exited", failed.Error.Message);
        Assert.AreEqual(ErrorCodes.ProviderFailure, noList.Error!.Code);
        Assert.AreEqual("malformed_response", noList.Error.Details!["reason"]);
        Assert.AreEqual("stackTrace", noList.Error.Details["command"]);
        Assert.AreEqual("malformed_response", nullFrame.Error!.Details!["reason"]);
        Assert.AreEqual("request_failed", failedScopes.Error!.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.ProviderFailure, scopesWithoutBody.Error!.Code);
        Assert.AreEqual("malformed_response", scopesWithoutBody.Error.Details!["reason"]);
        Assert.AreEqual("scopes", scopesWithoutBody.Error.Details["command"]);
    }

    [TestMethod]
    public async Task Responses_MissingAPropertyTheSpecificationRequires_AreMalformed()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await BreakAsync(adapter, session);
        var (page, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(10, "main")}}]}""");
        var handle = page.Value.Frames[0].Handle;

        foreach (var required in DapSpec.Required("StackFrame"))
        {
            var frame = JsonNode.Parse(Frame(10, "main"))!.AsObject();
            Assert.IsTrue(frame.Remove(required), required);
            var (result, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{frame.ToJsonString()}}]}""");

            Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error?.Code, $"StackFrame without '{required}'");
            Assert.AreEqual("malformed_response", result.Error!.Details!["reason"], required);
        }

        foreach (var required in DapSpec.Required("Scope"))
        {
            var scope = JsonNode.Parse("""{"name":"Locals","variablesReference":2001,"expensive":false}""")!.AsObject();
            Assert.IsTrue(scope.Remove(required), required);
            var pending = session.ScopesAsync(handle);
            await adapter.RespondAsync(await adapter.ReceiveAsync("scopes"), $$"""{"scopes":[{{scope.ToJsonString()}}]}""");
            var result = await pending.WaitAsync(Patience);

            Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error?.Code, $"Scope without '{required}'");
            Assert.AreEqual("malformed_response", result.Error!.Details!["reason"], required);
        }
    }

    [TestMethod]
    public async Task ScopesAsync_PreservesLocalsGlobalsRegistersCountsAndExpensiveFlags()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await BreakAsync(adapter, session);
        var (page, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(1000, "compute")}},{{Frame(1001, "main")}}]}""", threadId: 4);
        var compute = page.Value.Frames[0].Handle;
        var main = page.Value.Frames[1].Handle;

        var pending = session.ScopesAsync(main);
        var request = await adapter.ReceiveAsync("scopes");
        await adapter.RespondAsync(request, """
            {"scopes":[
              {"name":"Locals","presentationHint":"locals","variablesReference":2001,"namedVariables":4,"expensive":false},
              {"name":"Globals","variablesReference":2002,"namedVariables":310,"expensive":true},
              {"name":"Registers","presentationHint":"registers","variablesReference":2003,"indexedVariables":32,"expensive":true}
            ]}
            """);
        var scopes = await pending.WaitAsync(Patience);
        var pendingEmpty = session.ScopesAsync(compute);
        var emptyRequest = await adapter.ReceiveAsync("scopes");
        // "If the array has length zero, there are no scopes available."
        await adapter.RespondAsync(emptyRequest, """{"scopes":[]}""");
        var empty = await pendingEmpty.WaitAsync(Patience);

        Assert.AreEqual("""{"frameId":1001}""", request.Arguments.GetRawText());
        Assert.AreEqual("""{"frameId":1000}""", emptyRequest.Arguments.GetRawText());
        AssertMatchesSchema("ScopesArguments", request);
        Assert.IsTrue(scopes.IsSuccess, scopes.ToString());
        CollectionAssert.AreEqual(
            new[]
            {
                new DebugScope(main, "Locals", 2001, Expensive: false, NamedVariables: 4, IndexedVariables: null, PresentationHint: "locals"),
                new DebugScope(main, "Globals", 2002, Expensive: true, NamedVariables: 310, IndexedVariables: null, PresentationHint: null),
                new DebugScope(main, "Registers", 2003, Expensive: true, NamedVariables: null, IndexedVariables: 32, PresentationHint: "registers"),
            },
            scopes.Value.ToArray());
        Assert.AreEqual(4, scopes.Value[0].Frame.ThreadId);
        Assert.IsTrue(empty.IsSuccess, empty.ToString());
        Assert.IsEmpty(empty.Value);
    }

    [TestMethod]
    public async Task ScopesAsync_FrameFromAnEarlierStop_IsStaleAndNeverReachesTheAdapter()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);
        await BreakAsync(adapter, session);
        var (earlier, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(1000, "main")}}]}""");
        var stale = earlier.Value.Frames[0].Handle;

        await adapter.EventAsync("continued", """{"threadId":1,"allThreadsContinued":true}""");
        await session.WaitForStateAsync(DebugSessionState.Running);
        await adapter.FlushAsync(session);
        var whileRunning = await session.ScopesAsync(stale);
        await BreakAsync(adapter, session);
        var afterNextStop = await session.ScopesAsync(stale);
        // The adapter reuses frame id 1000 in the new stop; only the handle of the new stop reaches it.
        var (current, _) = await StackTraceAsync(session, adapter, $$"""{"stackFrames":[{{Frame(1000, "main")}}]}""");
        var fresh = current.Value.Frames[0].Handle;
        var pending = session.ScopesAsync(fresh);
        var request = await adapter.ReceiveAsync();
        await adapter.RespondAsync(request, """{"scopes":[{"name":"Locals","variablesReference":3001,"expensive":false}]}""");
        var scopes = await pending.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.StaleVersion, whileRunning.Error!.Code);
        Assert.AreEqual("stale_frame", whileRunning.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.StaleVersion, afterNextStop.Error!.Code);
        Assert.AreEqual("stale_frame", afterNextStop.Error.Details!["reason"]);
        Assert.AreEqual("1000", afterNextStop.Error.Details["frameId"]);
        Assert.AreNotEqual(stale, fresh);
        Assert.AreEqual(session.StopGeneration, fresh.StopGeneration);
        Assert.IsTrue(scopes.IsSuccess, scopes.ToString());
        Assert.AreEqual(3001, scopes.Value.Single().VariablesReference);
        CollectionAssert.AreEqual(new[] { "initialize", "stackTrace", "stackTrace", "scopes" }, adapter.ReceivedCommands.ToArray());
    }

    /// <summary>A stack frame with every property the specification requires and a source.</summary>
    private static string Frame(int id, string name) =>
        $$"""{"id":{{id}},"name":"{{name}}","source":{"name":"main.c","path":"/work/main.c"},"line":{{id}},"column":1}""";

    /// <summary>A breakpoint stop that the session has completely handled, stop generation included.</summary>
    private static async Task BreakAsync(FakeDebugAdapter adapter, DebugSession session)
    {
        await adapter.StopAsync(session);
        await adapter.FlushAsync(session);
    }

    /// <summary>One <c>stackTrace</c> exchange: the adapter answers with <paramref name="responseBody"/>.</summary>
    private static async Task<(OperationResult<StackTracePage> Page, FakeRequest Request)> StackTraceAsync(
        DebugSession session,
        FakeDebugAdapter adapter,
        string responseBody,
        int threadId = 1,
        int startFrame = 0,
        int levels = 0)
    {
        var pending = session.StackTraceAsync(threadId, startFrame, levels);
        var request = await adapter.ReceiveAsync("stackTrace");
        await adapter.RespondAsync(request, responseBody);
        return (await pending.WaitAsync(Patience), request);
    }

    /// <summary>Contract: only properties the schema defines (all integers here), including the required ones.</summary>
    private static void AssertMatchesSchema(string argumentsDefinition, FakeRequest request)
    {
        var schema = DapSpec.Properties(argumentsDefinition);
        foreach (var argument in request.Arguments.EnumerateObject())
        {
            Assert.IsTrue(schema.TryGetProperty(argument.Name, out var property), $"'{argument.Name}' is not a {argumentsDefinition} property.");
            Assert.AreEqual("integer", property.GetProperty("type").GetString(), argument.Name);
            Assert.AreEqual(JsonValueKind.Number, argument.Value.ValueKind, argument.Name);
        }

        foreach (var required in DapSpec.Required(argumentsDefinition))
        {
            Assert.IsTrue(request.Arguments.TryGetProperty(required, out _), $"{request.Command} lacks required '{required}'.");
        }
    }
}
