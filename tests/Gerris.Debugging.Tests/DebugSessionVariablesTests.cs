using System.Globalization;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-175: named/indexed children, references and paging are mapped; a reference from another stop generation is
/// rejected. G-176: the adapter receives parent reference/name/value and the refreshed value is returned; an
/// adapter without the capability is rejected. G-178: expression/value are passed and the variable cache is
/// invalidated; a missing capability is reported.
/// <para>
/// "Never sent" is shown by the sequence number of the next request the adapter receives: <c>initialize</c> is 1
/// and every request that reaches the adapter takes the next number.
/// </para>
/// </summary>
[TestClass]
public sealed class DebugSessionVariablesTests
{
    private const string Editable = """{"supportsSetVariable":true,"supportsSetExpression":true}""";
    private const int Locals = 1000;
    private const int Globals = 2000;

    [TestMethod]
    public async Task GetVariablesAsync_MapsPlainAndStructuredVariables_WithChildHandlesOfTheStop()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var generation = session.StopGeneration;

        var (result, request) = await ReadAsync(session, adapter, new VariablesHandle(Locals, generation), """
            {"variables":[
              {"name":"point","value":"{x=1, y=2}","type":"Point","presentationHint":{"kind":"property","attributes":["readOnly","static"],"visibility":"private","lazy":true},"evaluateName":"this.point","variablesReference":1001,"namedVariables":2,"indexedVariables":3},
              {"name":"count","value":"41","variablesReference":0}
            ]}
            """);

        Assert.AreEqual("""{"variablesReference":1000}""", request.Arguments.GetRawText());
        AssertMatchesSchema("VariablesArguments", request);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(0, result.Value.Start);
        Assert.IsFalse(result.Value.HasMore);
        Assert.HasCount(2, result.Value.Variables);

        var point = result.Value.Variables[0];
        Assert.AreEqual("point", point.Name);
        Assert.AreEqual("{x=1, y=2}", point.Value);
        Assert.AreEqual("Point", point.Type);
        Assert.AreEqual(new VariablesHandle(1001, generation), point.Children);
        Assert.IsTrue(point.HasChildren);
        Assert.AreEqual(2, point.NamedVariables);
        Assert.AreEqual(3, point.IndexedVariables);
        Assert.AreEqual("this.point", point.EvaluateName);
        Assert.IsNotNull(point.PresentationHint);
        Assert.AreEqual("property", point.PresentationHint.Kind);
        CollectionAssert.AreEqual(new[] { "readOnly", "static" }, point.PresentationHint.Attributes);
        Assert.AreEqual("private", point.PresentationHint.Visibility);
        Assert.AreEqual(true, point.PresentationHint.Lazy);

        var count = result.Value.Variables[1];
        Assert.AreEqual("count", count.Name);
        Assert.AreEqual("41", count.Value);
        Assert.IsNull(count.Type);
        Assert.AreEqual(new VariablesHandle(0, generation), count.Children);
        Assert.IsFalse(count.HasChildren);
        Assert.IsNull(count.NamedVariables);
        Assert.IsNull(count.IndexedVariables);
        Assert.IsNull(count.EvaluateName);
        Assert.IsNull(count.PresentationHint);
    }

    [TestMethod]
    [DataRow(VariableFilter.Named, 0, 0, """{"variablesReference":7,"filter":"named"}""")]
    [DataRow(VariableFilter.Indexed, 200, 100, """{"variablesReference":7,"filter":"indexed","start":200,"count":100}""")]
    [DataRow(null, 0, 50, """{"variablesReference":7,"count":50}""")]
    [DataRow(null, 50, 0, """{"variablesReference":7,"start":50}""")]
    public async Task GetVariablesAsync_FilterStartAndCount_AreSentAsTheSpecificationDefinesThem(VariableFilter? filter, int start, int count, string expectedArguments)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);

        var (result, request) = await ReadAsync(
            session, adapter, new VariablesHandle(7, session.StopGeneration), Variables(Variable("a", "1")), filter, start, count);

        Assert.AreEqual(expectedArguments, request.Arguments.GetRawText());
        AssertMatchesSchema("VariablesArguments", request);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(start, result.Value.Start);
        Assert.AreEqual("a", result.Value.Variables.Single().Name);
    }

    [TestMethod]
    public async Task GetVariablesAsync_HugeIndexedArray_IsReadInPagesUntilAShortPage()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var (scope, _) = await ReadAsync(
            session, adapter, new VariablesHandle(Locals, session.StopGeneration),
            """{"variables":[{"name":"samples","value":"int[1000000]","variablesReference":1001,"namedVariables":1,"indexedVariables":1000000}]}""");
        var samples = scope.Value.Variables.Single();

        var (first, firstRequest) = await ReadAsync(
            session, adapter, samples.Children, Variables(Variable("[0]", "10"), Variable("[1]", "11"), Variable("[2]", "12")), VariableFilter.Indexed, 0, 3);
        var (last, lastRequest) = await ReadAsync(
            session, adapter, samples.Children, Variables(Variable("[999999]", "7")), VariableFilter.Indexed, 999_999, 3);
        var (beyond, _) = await ReadAsync(session, adapter, samples.Children, Variables(), VariableFilter.Indexed, 1_000_000, 3);

        Assert.AreEqual(1_000_000, samples.IndexedVariables);
        Assert.AreEqual(1, samples.NamedVariables);
        Assert.AreEqual("""{"variablesReference":1001,"filter":"indexed","count":3}""", firstRequest.Arguments.GetRawText());
        CollectionAssert.AreEqual(new[] { "[0]", "[1]", "[2]" }, first.Value.Variables.Select(v => v.Name).ToArray());
        Assert.IsTrue(first.Value.HasMore);
        Assert.AreEqual("""{"variablesReference":1001,"filter":"indexed","start":999999,"count":3}""", lastRequest.Arguments.GetRawText());
        Assert.AreEqual(999_999, last.Value.Start);
        Assert.AreEqual("7", last.Value.Variables.Single().Value);
        Assert.IsFalse(last.Value.HasMore);
        Assert.IsTrue(beyond.IsSuccess, beyond.ToString());
        Assert.IsEmpty(beyond.Value.Variables);
        Assert.IsFalse(beyond.Value.HasMore);
    }

    [TestMethod]
    [DataRow(2, 2, "v2,v3", true)]
    [DataRow(4, 2, "v4", false)]
    [DataRow(9, 2, "", false)]
    public async Task GetVariablesAsync_AdapterThatIgnoresPaging_IsCutToTheRequestedWindow(int start, int count, string expectedNames, bool expectedMore)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var everything = Variables(Variable("v0", "0"), Variable("v1", "1"), Variable("v2", "2"), Variable("v3", "3"), Variable("v4", "4"));

        var (result, _) = await ReadAsync(session, adapter, new VariablesHandle(Locals, session.StopGeneration), everything, start: start, count: count);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(start, result.Value.Start);
        Assert.AreEqual(expectedNames, string.Join(',', result.Value.Variables.Select(v => v.Name)));
        Assert.AreEqual(expectedMore, result.Value.HasMore);
    }

    [TestMethod]
    public async Task GetVariablesAsync_ZeroReference_HasNoChildrenAndIsNeverSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var generation = session.StopGeneration;
        var (scope, _) = await ReadAsync(session, adapter, new VariablesHandle(Locals, generation), Variables(Variable("count", "41")));
        var leaf = scope.Value.Variables.Single();

        var children = await session.GetVariablesAsync(leaf.Children, VariableFilter.Indexed, 5, 10).WaitAsync(Patience);
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Globals, generation), Variables());

        Assert.IsFalse(leaf.HasChildren);
        Assert.AreEqual(new VariablesHandle(0, generation), leaf.Children);
        Assert.IsTrue(children.IsSuccess, children.ToString());
        Assert.AreEqual(5, children.Value.Start);
        Assert.IsEmpty(children.Value.Variables);
        Assert.IsFalse(children.Value.HasMore);
        Assert.AreEqual(3, next.Seq);
    }

    [TestMethod]
    public async Task GetVariablesAsync_ReferenceFromAnEarlierStop_IsStaleAndNeverSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var firstStop = session.StopGeneration;
        var scope = new VariablesHandle(Locals, firstStop);
        var (before, _) = await ReadAsync(session, adapter, scope, Variables(Variable("point", "{x=1}", 1001)));
        var child = before.Value.Variables.Single().Children;

        await adapter.EventAsync("continued", """{"threadId":1,"allThreadsContinued":true}""");
        await session.WaitForStateAsync(DebugSessionState.Running);
        await adapter.FlushAsync(session);
        var whileRunning = await session.GetVariablesAsync(child);
        await BreakAsync(adapter, session);
        var secondStop = session.StopGeneration;
        var afterNextStop = await session.GetVariablesAsync(child);
        // The scope was read, and cached, in the first stop: that page must not answer for either stop now.
        var cachedInTheFirstStop = await session.GetVariablesAsync(scope);
        // Adapters reuse reference numbers: the same number in the new stop is a different container.
        var (fresh, request) = await ReadAsync(session, adapter, new VariablesHandle(Locals, secondStop), Variables(Variable("point", "{x=5}", 1001)));

        Assert.AreNotEqual(firstStop, secondStop);
        Assert.AreEqual(ErrorCodes.StaleVersion, whileRunning.Error!.Code);
        Assert.AreEqual("stale_reference", whileRunning.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.StaleVersion, afterNextStop.Error!.Code);
        Assert.AreEqual("stale_reference", afterNextStop.Error.Details!["reason"]);
        Assert.AreEqual("1001", afterNextStop.Error.Details["variablesReference"]);
        Assert.AreEqual(firstStop.ToString(CultureInfo.InvariantCulture), afterNextStop.Error.Details["referenceGeneration"]);
        Assert.AreEqual(secondStop.ToString(CultureInfo.InvariantCulture), afterNextStop.Error.Details["stopGeneration"]);
        Assert.AreEqual(ErrorCodes.StaleVersion, cachedInTheFirstStop.Error!.Code);
        Assert.AreEqual(3, request.Seq);
        Assert.IsTrue(fresh.IsSuccess, fresh.ToString());
        Assert.AreEqual("{x=5}", fresh.Value.Variables.Single().Value);
        Assert.AreEqual(new VariablesHandle(1001, secondStop), fresh.Value.Variables.Single().Children);
    }

    [TestMethod]
    public async Task GetVariablesAsync_PageReadBefore_IsAnsweredFromTheCacheUntilInvalidated()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var scope = new VariablesHandle(Locals, session.StopGeneration);
        await ReadAsync(session, adapter, scope, Variables(Variable("count", "41")), count: 10);

        var again = await session.GetVariablesAsync(scope, count: 10).WaitAsync(Patience);
        var (_, otherPageRequest) = await ReadAsync(session, adapter, scope, Variables(), start: 10, count: 10);
        session.InvalidateVariables();
        var (reread, rereadRequest) = await ReadAsync(session, adapter, scope, Variables(Variable("count", "42")), count: 10);

        Assert.IsTrue(again.IsSuccess, again.ToString());
        Assert.AreEqual("41", again.Value.Variables.Single().Value);
        // Requests 1 and 2 are initialize and the first read; the repeated read was not sent, another page was.
        Assert.AreEqual(3, otherPageRequest.Seq);
        Assert.AreEqual(4, rereadRequest.Seq);
        Assert.AreEqual("42", reread.Value.Variables.Single().Value);
    }

    [TestMethod]
    [DataRow("""{}""")]
    [DataRow("""{"variables":[{"name":"a","value":"1"}]}""")]
    [DataRow("""{"variables":[{"name":"a","variablesReference":0}]}""")]
    [DataRow("""{"variables":[{"name":"a","value":"1","variablesReference":-1}]}""")]
    [DataRow("""{"variables":[null]}""")]
    public async Task GetVariablesAsync_ResponseThatViolatesTheSpecification_IsAProviderFailureAndNotCached(string body)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var scope = new VariablesHandle(Locals, session.StopGeneration);

        var (malformed, _) = await ReadAsync(session, adapter, scope, body);
        var (retried, retry) = await ReadAsync(session, adapter, scope, Variables(Variable("a", "1")));

        Assert.AreEqual(ErrorCodes.ProviderFailure, malformed.Error!.Code);
        Assert.AreEqual("malformed_response", malformed.Error.Details!["reason"]);
        Assert.AreEqual("variables", malformed.Error.Details["command"]);
        Assert.AreEqual(3, retry.Seq);
        Assert.IsTrue(retried.IsSuccess, retried.ToString());
    }

    [TestMethod]
    public async Task GetVariablesAsync_AdapterError_IsReturnedAndNotCached()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var scope = new VariablesHandle(Locals, session.StopGeneration);

        var reading = session.GetVariablesAsync(scope);
        await adapter.FailAsync(await adapter.ReceiveAsync("variables"), "the frame was optimized out");
        var failed = await reading.WaitAsync(Patience);
        var (retried, _) = await ReadAsync(session, adapter, scope, Variables(Variable("a", "1")));

        Assert.AreEqual(ErrorCodes.ProviderFailure, failed.Error!.Code);
        Assert.AreEqual("the frame was optimized out", failed.Error.Message);
        Assert.AreEqual("a", retried.Value.Variables.Single().Name);
    }

    [TestMethod]
    [DataRow(-1, 0, 0)]
    [DataRow(Locals, -1, 0)]
    [DataRow(Locals, 0, -1)]
    public async Task GetVariablesAsync_NegativeReferenceStartOrCount_IsInvalidAndNeverSent(int reference, int start, int count)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter);
        var generation = session.StopGeneration;

        var result = await session.GetVariablesAsync(new VariablesHandle(reference, generation), null, start, count);
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Locals, generation), Variables());

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual("invalid_range", result.Error.Details!["reason"]);
        Assert.AreEqual(2, next.Seq);
    }

    [TestMethod]
    public void VariableCache_OverCapacity_StartsOver_AndNeverKeepsAPageLargerThanItself()
    {
        var cache = new VariableCache(capacity: 5);
        var entered = cache.Find(1, 10, null, 0, 0);

        // Each page weighs its variables plus one: the second no longer fits beside the first.
        cache.Store(1, cache.Epoch, 10, null, 0, 0, Page("a", "b"));
        cache.Store(1, cache.Epoch, 11, null, 0, 0, Page("c", "d"));
        cache.Store(1, cache.Epoch, 12, null, 0, 0, Page("e", "f", "g", "h", "i"));

        var kept = cache.Find(1, 11, null, 0, 0);
        Assert.IsNull(entered);
        Assert.IsNull(cache.Find(1, 10, null, 0, 0));
        Assert.IsNotNull(kept);
        Assert.AreEqual("c", kept.Variables[0].Name);
        Assert.IsNull(cache.Find(1, 12, null, 0, 0));
    }

    [TestMethod]
    [DataRow("""{"value":"42","type":"int","variablesReference":0}""", "42", "int", 0, null, null)]
    [DataRow("""{"value":"{x=0, y=0}","type":"Point","variablesReference":1005,"namedVariables":2,"indexedVariables":0}""", "{x=0, y=0}", "Point", 1005, 2, 0)]
    [DataRow("""{"value":"42"}""", "42", null, null, null, null)]
    public async Task SetVariableAsync_SendsParentNameAndValue_AndReturnsTheRefreshedVariable(
        string body, string expectedValue, string? expectedType, int? expectedReference, int? expectedNamed, int? expectedIndexed)
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;

        var setting = session.SetVariableAsync(new VariablesHandle(Locals, generation), "count", "2 * 21");
        var request = await adapter.ReceiveAsync("setVariable");
        await adapter.RespondAsync(request, body);
        var result = await setting.WaitAsync(Patience);

        Assert.AreEqual("""{"variablesReference":1000,"name":"count","value":"2 * 21"}""", request.Arguments.GetRawText());
        AssertMatchesSchema("SetVariableArguments", request);
        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual(expectedValue, result.Value.Value);
        Assert.AreEqual(expectedType, result.Value.Type);
        VariablesHandle? expectedChildren = expectedReference is { } reference ? new VariablesHandle(reference, generation) : null;
        Assert.AreEqual(expectedChildren, result.Value.Children);
        Assert.AreEqual(expectedNamed, result.Value.NamedVariables);
        Assert.AreEqual(expectedIndexed, result.Value.IndexedVariables);
    }

    [TestMethod]
    public async Task SetVariableAsync_Confirmed_DropsTheParentAndTheChangedVariablesChildrenFromTheCache()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;
        var locals = new VariablesHandle(Locals, generation);
        var globals = new VariablesHandle(Globals, generation);
        var (scope, _) = await ReadAsync(session, adapter, locals, Variables(Variable("point", "{x=1}", 1001), Variable("origin", "{x=0}", 1002)));
        var point = scope.Value.Variables[0].Children;
        var origin = scope.Value.Variables[1].Children;
        await ReadAsync(session, adapter, point, Variables(Variable("x", "1")));
        await ReadAsync(session, adapter, origin, Variables(Variable("x", "0")));
        await ReadAsync(session, adapter, globals, Variables(Variable("limit", "9")));

        var setting = session.SetVariableAsync(locals, "point", "origin");
        var set = await adapter.ReceiveAsync("setVariable");
        await adapter.RespondAsync(set, """{"value":"{x=0}","variablesReference":1003}""");
        var result = await setting.WaitAsync(Patience);
        // Containers the change did not touch are still answered from the cache…
        var originAgain = await session.GetVariablesAsync(origin).WaitAsync(Patience);
        var globalsAgain = await session.GetVariablesAsync(globals).WaitAsync(Patience);
        // …the parent and what was below the changed variable are asked for again.
        var (scopeAgain, scopeRequest) = await ReadAsync(session, adapter, locals, Variables(Variable("point", "{x=0}", 1003), Variable("origin", "{x=0}", 1002)));
        var (_, pointRequest) = await ReadAsync(session, adapter, point, Variables());

        Assert.AreEqual(6, set.Seq);
        Assert.AreEqual(new VariablesHandle(1003, generation), result.Value.Children);
        Assert.AreEqual("0", originAgain.Value.Variables.Single().Value);
        Assert.AreEqual("9", globalsAgain.Value.Variables.Single().Value);
        Assert.AreEqual(7, scopeRequest.Seq);
        Assert.AreEqual(Locals, scopeRequest.Arguments.GetProperty("variablesReference").GetInt32());
        Assert.AreEqual(new VariablesHandle(1003, generation), scopeAgain.Value.Variables[0].Children);
        Assert.AreEqual(8, pointRequest.Seq);
        Assert.AreEqual(1001, pointRequest.Arguments.GetProperty("variablesReference").GetInt32());
    }

    [TestMethod]
    public async Task SetVariableAsync_AdapterError_KeepsTheCache()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;
        var locals = new VariablesHandle(Locals, generation);
        await ReadAsync(session, adapter, locals, Variables(Variable("count", "41")));

        var setting = session.SetVariableAsync(locals, "count", "oops");
        await adapter.FailAsync(await adapter.ReceiveAsync("setVariable"), "not an integer");
        var result = await setting.WaitAsync(Patience);
        var cached = await session.GetVariablesAsync(locals).WaitAsync(Patience);
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Globals, generation), Variables());

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("not an integer", result.Error.Message);
        Assert.AreEqual("setVariable", result.Error.Details!["command"]);
        Assert.AreEqual("41", cached.Value.Variables.Single().Value);
        // initialize, the first read, setVariable: the repeated read of the parent was not sent.
        Assert.AreEqual(4, next.Seq);
    }

    [TestMethod]
    public async Task SetVariableAsync_AdapterWithoutTheCapability_IsUnsupportedAndNeverSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, """{"supportsSetExpression":true}""");
        var generation = session.StopGeneration;
        var locals = new VariablesHandle(Locals, generation);
        await ReadAsync(session, adapter, locals, Variables(Variable("count", "41")));

        var result = await session.SetVariableAsync(locals, "count", "42");
        var withStaleParent = await session.SetVariableAsync(new VariablesHandle(Locals, generation - 1), "count", "42");
        var cached = await session.GetVariablesAsync(locals).WaitAsync(Patience);
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Globals, generation), Variables());

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("capability_missing", result.Error.Details!["reason"]);
        Assert.AreEqual("setVariable", result.Error.Details["command"]);
        Assert.AreEqual(DapCapability.SupportsSetVariable, result.Error.Details["capability"]);
        Assert.AreEqual(ErrorCodes.Unsupported, withStaleParent.Error!.Code);
        Assert.AreEqual("41", cached.Value.Variables.Single().Value);
        Assert.AreEqual(3, next.Seq);
    }

    [TestMethod]
    public async Task SetVariableAsync_StaleParentOrUnusableArguments_IsRejectedAndNeverSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;

        var stale = await session.SetVariableAsync(new VariablesHandle(Locals, generation - 1), "count", "1");
        var noContainer = await session.SetVariableAsync(new VariablesHandle(0, generation), "count", "1");
        var noName = await session.SetVariableAsync(new VariablesHandle(Locals, generation), string.Empty, "1");
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Locals, generation), Variables());

        Assert.AreEqual(ErrorCodes.StaleVersion, stale.Error!.Code);
        Assert.AreEqual("stale_reference", stale.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, noContainer.Error!.Code);
        Assert.AreEqual("no_container", noContainer.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, noName.Error!.Code);
        Assert.AreEqual("empty_name", noName.Error.Details!["reason"]);
        Assert.AreEqual(2, next.Seq);
    }

    [TestMethod]
    public async Task SetVariableAsync_ConfirmedAfterTheCallerTimedOut_StillDropsTheParentFromTheCache()
    {
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = await StoppedSessionAsync(adapter, Editable, new DebugSessionOptions { Time = time, RequestTimeout = TimeSpan.FromSeconds(2) });
        var locals = new VariablesHandle(Locals, session.StopGeneration);
        await ReadAsync(session, adapter, locals, Variables(Variable("count", "41")));

        var setting = session.SetVariableAsync(locals, "count", "42");
        var set = await adapter.ReceiveAsync("setVariable");
        time.Advance(TimeSpan.FromSeconds(2));
        var timedOut = await setting.WaitAsync(Patience);
        // The adapter did change the variable; it only answered late.
        await adapter.RespondAsync(set, """{"value":"42"}""");
        await adapter.FlushAsync(session);
        var (reread, _) = await ReadAsync(session, adapter, locals, Variables(Variable("count", "42")));

        Assert.AreEqual(ErrorCodes.Timeout, timedOut.Error!.Code);
        Assert.AreEqual("42", reread.Value.Variables.Single().Value);
    }

    [TestMethod]
    public async Task SetVariableAsync_ConfirmedWithoutTheNewValue_IsAProviderFailure_AndTheParentIsReadAgain()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var locals = new VariablesHandle(Locals, session.StopGeneration);
        await ReadAsync(session, adapter, locals, Variables(Variable("count", "41")));

        var setting = session.SetVariableAsync(locals, "count", "42");
        await adapter.RespondAsync(await adapter.ReceiveAsync("setVariable"), """{"type":"int"}""");
        var result = await setting.WaitAsync(Patience);
        var (reread, _) = await ReadAsync(session, adapter, locals, Variables(Variable("count", "42")));

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("malformed_response", result.Error.Details!["reason"]);
        Assert.AreEqual("setVariable", result.Error.Details["command"]);
        Assert.AreEqual("42", reread.Value.Variables.Single().Value);
    }

    [TestMethod]
    public async Task SetExpressionAsync_SendsExpressionValueAndFrame_AndReturnsTheNewValue()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;

        var inFrame = session.SetExpressionAsync("point.x", "limit * 2", 3, generation);
        var frameRequest = await adapter.ReceiveAsync("setExpression");
        await adapter.RespondAsync(frameRequest, """{"value":"{x=18}","type":"Point","presentationHint":{"kind":"property","attributes":["hasSideEffects"]},"variablesReference":1007,"namedVariables":1}""");
        var structured = await inFrame.WaitAsync(Patience);
        var inGlobalScope = session.SetExpressionAsync("total", "0");
        var globalRequest = await adapter.ReceiveAsync("setExpression");
        await adapter.RespondAsync(globalRequest, """{"value":"0"}""");
        var plain = await inGlobalScope.WaitAsync(Patience);

        Assert.AreEqual("""{"expression":"point.x","value":"limit * 2","frameId":3}""", frameRequest.Arguments.GetRawText());
        Assert.AreEqual("""{"expression":"total","value":"0"}""", globalRequest.Arguments.GetRawText());
        AssertMatchesSchema("SetExpressionArguments", frameRequest);
        AssertMatchesSchema("SetExpressionArguments", globalRequest);
        Assert.IsTrue(structured.IsSuccess, structured.ToString());
        Assert.AreEqual("{x=18}", structured.Value.Value);
        Assert.AreEqual("Point", structured.Value.Type);
        Assert.IsNotNull(structured.Value.PresentationHint);
        Assert.AreEqual("property", structured.Value.PresentationHint.Kind);
        CollectionAssert.AreEqual(new[] { "hasSideEffects" }, structured.Value.PresentationHint.Attributes);
        Assert.AreEqual(new VariablesHandle(1007, generation), structured.Value.Children);
        Assert.AreEqual(1, structured.Value.NamedVariables);
        Assert.IsTrue(plain.IsSuccess, plain.ToString());
        Assert.AreEqual("0", plain.Value.Value);
        Assert.IsNull(plain.Value.Type);
        Assert.IsNull(plain.Value.Children);
        Assert.IsNull(plain.Value.PresentationHint);
    }

    [TestMethod]
    public async Task SetExpressionAsync_Confirmed_DropsEveryCachedVariableOfTheStop()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;
        var locals = new VariablesHandle(Locals, generation);
        var globals = new VariablesHandle(Globals, generation);
        var (scope, _) = await ReadAsync(session, adapter, locals, Variables(Variable("point", "{x=1}", 1001)));
        var point = scope.Value.Variables.Single().Children;
        await ReadAsync(session, adapter, point, Variables(Variable("x", "1")));
        await ReadAsync(session, adapter, globals, Variables(Variable("total", "1")));

        var setting = session.SetExpressionAsync("point.x", "total = 5", 3, generation);
        await adapter.RespondAsync(await adapter.ReceiveAsync("setExpression"), """{"value":"5"}""");
        var result = await setting.WaitAsync(Patience);
        // Each of these waits for the adapter to receive a new request: nothing is answered from the cache.
        var (scopeAgain, _) = await ReadAsync(session, adapter, locals, Variables(Variable("point", "{x=5}", 1001)));
        var (pointAgain, _) = await ReadAsync(session, adapter, point, Variables(Variable("x", "5")));
        var (globalsAgain, last) = await ReadAsync(session, adapter, globals, Variables(Variable("total", "5")));

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual("{x=5}", scopeAgain.Value.Variables.Single().Value);
        Assert.AreEqual("5", pointAgain.Value.Variables.Single().Value);
        Assert.AreEqual("5", globalsAgain.Value.Variables.Single().Value);
        Assert.AreEqual(8, last.Seq);
    }

    [TestMethod]
    public async Task SetExpressionAsync_AdapterError_KeepsTheCache()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;
        var locals = new VariablesHandle(Locals, generation);
        await ReadAsync(session, adapter, locals, Variables(Variable("count", "41")));

        var setting = session.SetExpressionAsync("count + 1", "2", 3, generation);
        await adapter.FailAsync(await adapter.ReceiveAsync("setExpression"), "not an l-value");
        var result = await setting.WaitAsync(Patience);
        var cached = await session.GetVariablesAsync(locals).WaitAsync(Patience);
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Globals, generation), Variables());

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("not an l-value", result.Error.Message);
        Assert.AreEqual("41", cached.Value.Variables.Single().Value);
        Assert.AreEqual(4, next.Seq);
    }

    [TestMethod]
    public async Task SetExpressionAsync_AdapterWithoutTheCapability_IsUnsupportedAndNeverSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, """{"supportsSetVariable":true}""");
        var generation = session.StopGeneration;
        var locals = new VariablesHandle(Locals, generation);
        await ReadAsync(session, adapter, locals, Variables(Variable("count", "41")));

        var result = await session.SetExpressionAsync("count", "42", 3, generation);
        var cached = await session.GetVariablesAsync(locals).WaitAsync(Patience);
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Globals, generation), Variables());

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("capability_missing", result.Error.Details!["reason"]);
        Assert.AreEqual("setExpression", result.Error.Details["command"]);
        Assert.AreEqual(DapCapability.SupportsSetExpression, result.Error.Details["capability"]);
        Assert.AreEqual("41", cached.Value.Variables.Single().Value);
        Assert.AreEqual(3, next.Seq);
    }

    [TestMethod]
    public async Task SetExpressionAsync_FrameFromAnEarlierStopOrEmptyExpression_IsRejectedAndNeverSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = await StoppedSessionAsync(adapter, Editable);
        var generation = session.StopGeneration;

        var staleFrame = await session.SetExpressionAsync("count", "1", 3, generation - 1);
        var noTarget = await session.SetExpressionAsync(" ", "1", 3, generation);
        var noValue = await session.SetExpressionAsync("count", string.Empty, 3, generation);
        var (_, next) = await ReadAsync(session, adapter, new VariablesHandle(Locals, generation), Variables());

        Assert.AreEqual(ErrorCodes.StaleVersion, staleFrame.Error!.Code);
        Assert.AreEqual("stale_frame", staleFrame.Error.Details!["reason"]);
        Assert.AreEqual("3", staleFrame.Error.Details["frameId"]);
        Assert.AreEqual((generation - 1).ToString(CultureInfo.InvariantCulture), staleFrame.Error.Details["frameGeneration"]);
        Assert.AreEqual(generation.ToString(CultureInfo.InvariantCulture), staleFrame.Error.Details["stopGeneration"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, noTarget.Error!.Code);
        Assert.AreEqual("empty_expression", noTarget.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, noValue.Error!.Code);
        Assert.AreEqual(2, next.Seq);
    }

    /// <summary>A session whose adapter reported <paramref name="capabilities"/> and then a breakpoint stop.</summary>
    private static async Task<DebugSession> StoppedSessionAsync(FakeDebugAdapter adapter, string capabilities = "{}", DebugSessionOptions? options = null)
    {
        var session = NewSession(adapter, options);
        await session.HandshakeAsync(adapter, capabilities);
        await BreakAsync(adapter, session);
        return session;
    }

    /// <summary>A breakpoint stop that the session has completely handled, stop generation included.</summary>
    private static async Task BreakAsync(FakeDebugAdapter adapter, DebugSession session)
    {
        await adapter.StopAsync(session);
        await adapter.FlushAsync(session);
    }

    /// <summary>One <c>variables</c> exchange: the adapter answers with <paramref name="responseBody"/>.</summary>
    private static async Task<(OperationResult<VariablesPage> Page, FakeRequest Request)> ReadAsync(
        DebugSession session,
        FakeDebugAdapter adapter,
        VariablesHandle container,
        string responseBody,
        VariableFilter? filter = null,
        int start = 0,
        int count = 0)
    {
        var pending = session.GetVariablesAsync(container, filter, start, count);
        var request = await adapter.ReceiveAsync("variables");
        await adapter.RespondAsync(request, responseBody);
        return (await pending.WaitAsync(Patience), request);
    }

    private static string Variables(params string[] variables) => $$"""{"variables":[{{string.Join(',', variables)}}]}""";

    private static string Variable(string name, string value, int reference = 0) =>
        $$"""{"name":"{{name}}","value":"{{value}}","variablesReference":{{reference}}}""";

    private static VariablesPage Page(params string[] names) =>
        new(0, [.. names.Select(name => new DebugVariable(name, "0", null, new VariablesHandle(0, 1), null, null, null, null))], false);

    /// <summary>Contract: only properties the schema defines, with its JSON types, including the required ones.</summary>
    private static void AssertMatchesSchema(string argumentsDefinition, FakeRequest request)
    {
        var schema = DapSpec.Properties(argumentsDefinition);
        foreach (var argument in request.Arguments.EnumerateObject())
        {
            Assert.IsTrue(schema.TryGetProperty(argument.Name, out var property), $"'{argument.Name}' is not a {argumentsDefinition} property.");
            var expected = property.GetProperty("type").GetString() == "integer" ? JsonValueKind.Number : JsonValueKind.String;
            Assert.AreEqual(expected, argument.Value.ValueKind, argument.Name);
        }

        foreach (var required in DapSpec.Required(argumentsDefinition))
        {
            Assert.IsTrue(request.Arguments.TryGetProperty(required, out _), $"{request.Command} lacks required '{required}'.");
        }
    }
}
