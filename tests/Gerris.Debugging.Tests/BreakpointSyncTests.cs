using System.Globalization;
using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using Microsoft.Extensions.Time.Testing;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-166: the complete file breakpoint set is sent on updates; verified and unverified adapter results are retained.
/// G-167: a condition is forwarded when supported; an unsupported condition fails without silently removing it.
/// G-168: the adapter's exception filters are advertised and the selected filters are sent correctly.
/// </summary>
[TestClass]
public sealed class BreakpointSyncTests
{
    private const string Main = "/work/main.c";
    private const string Util = "/work/util.c";

    private const string ConditionCapabilities =
        ""","supportsConditionalBreakpoints":true,"supportsHitConditionalBreakpoints":true,"supportsLogPoints":true""";

    private const string ExceptionFilters =
        ""","exceptionBreakpointFilters":[{"filter":"uncaught","label":"Uncaught","default":true},{"filter":"all","label":"All"},{"filter":"user","label":"User-unhandled","supportsCondition":true,"conditionDescription":"Exception type"}]""";

    [TestMethod]
    public async Task Sync_SendsEachSourcesCompleteEnabledSet_AndKeepsVerifiedAndUnverifiedResults()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Util, 14);
        store.Add(Main, 9);
        store.Add(Main, 3);
        store.Add(Main, 20, enabled: false);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        var syncing = session.SyncBreakpointsAsync();
        var main = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(main, """{"breakpoints":[{"id":1,"verified":true,"line":3},{"id":2,"verified":false,"message":"No code at line 9","reason":"pending"}]}""");
        var util = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(util, """{"breakpoints":[{"id":3,"verified":true,"line":15}]}""");
        var synced = await syncing.WaitAsync(Patience);
        await AssertNothingElseWasSentAsync(session, adapter);

        // One request per source with all of its enabled breakpoints, in line order; the disabled one is left out.
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3},{"line":9}]}""", main.Arguments.GetRawText());
        Assert.AreEqual("""{"source":{"path":"/work/util.c"},"breakpoints":[{"line":14}]}""", util.Arguments.GetRawText());
        AssertFollowsTheSchema(main);
        Assert.IsTrue(synced.IsSuccess, synced.ToString());
        var breakpoints = synced.Value;
        Assert.HasCount(3, breakpoints);
        Assert.IsTrue(breakpoints[0].Verified);
        Assert.AreEqual(1, breakpoints[0].Adapter!.Id);
        Assert.AreEqual(3, breakpoints[0].Line);
        // The unverified breakpoint is kept, with the adapter's explanation.
        Assert.IsFalse(breakpoints[1].Verified);
        Assert.IsNull(breakpoints[1].Error);
        Assert.AreEqual(9, breakpoints[1].Requested.Line);
        Assert.AreEqual(9, breakpoints[1].Line);
        Assert.AreEqual(2, breakpoints[1].Adapter!.Id);
        Assert.AreEqual("No code at line 9", breakpoints[1].Adapter!.Message);
        Assert.AreEqual("pending", breakpoints[1].Adapter!.Reason);
        // The adapter moved the breakpoint: the session reports its line, the store keeps the requested one.
        Assert.IsTrue(breakpoints[2].Verified);
        Assert.AreEqual(15, breakpoints[2].Line);
        Assert.AreEqual(14, breakpoints[2].Requested.Line);
        Assert.IsNotNull(store.Find(Util, 14));
        Assert.IsNull(store.Find(Util, 15));
        Assert.AreEqual(4, store.Count);
        CollectionAssert.AreEqual(breakpoints.ToArray(), session.Breakpoints.ToArray());
    }

    [TestMethod]
    public async Task StoreChange_ResendsTheCompleteSetOfThatFileOnly()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        store.Add(Util, 14);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);
        await SyncAsync(session, adapter, 2);
        var notifications = 0;
        session.BreakpointsChanged += () => Interlocked.Increment(ref notifications);

        store.Add(Main, 30);
        var added = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(added, Verified(3, 30));
        var afterAdd = (await session.WaitForBreakpointSyncAsync().WaitAsync(Patience)).Value;
        store.SetEnabled(Main, 3, false);
        var disabled = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(disabled, Verified(30));
        var afterDisable = (await session.WaitForBreakpointSyncAsync().WaitAsync(Patience)).Value;
        store.SetEnabled(Main, 3, true);
        var enabled = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(enabled, Verified(3, 30));
        store.Remove(Main, 3);
        var removed = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(removed, Verified(30));
        store.Remove(Main, 30);
        var cleared = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(cleared, Verified());
        var afterClear = (await session.WaitForBreakpointSyncAsync().WaitAsync(Patience)).Value;
        await AssertNothingElseWasSentAsync(session, adapter);

        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3},{"line":30}]}""", added.Arguments.GetRawText());
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":30}]}""", disabled.Arguments.GetRawText());
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3},{"line":30}]}""", enabled.Arguments.GetRawText());
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":30}]}""", removed.Arguments.GetRawText());
        // "To clear all breakpoint for a source, specify an empty array."
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[]}""", cleared.Arguments.GetRawText());
        CollectionAssert.AreEqual(new[] { (Main, 3), (Main, 30), (Util, 14) }, Lines(afterAdd));
        CollectionAssert.AreEqual(new[] { (Main, 30), (Util, 14) }, Lines(afterDisable));
        CollectionAssert.AreEqual(new[] { (Util, 14) }, Lines(afterClear));
        Assert.IsTrue(afterClear.Single().Verified);
        Assert.AreEqual(5, notifications);
    }

    [TestMethod]
    public async Task StoreChange_WhileARequestIsInFlight_IsSentAsOneFollowUpWithTheLatestSet()
    {
        var store = new BreakpointStore(PathRules.Linux);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        store.Add(Main, 3);
        var first = await adapter.ReceiveAsync("setBreakpoints");
        // The adapter has not answered yet; the store changes three more times.
        store.Add(Main, 5);
        store.Add(Main, 7);
        store.Remove(Main, 3);
        await adapter.RespondAsync(first, Verified(3));
        var second = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(second, Verified(5, 7));
        var settled = await session.WaitForBreakpointSyncAsync().WaitAsync(Patience);
        await AssertNothingElseWasSentAsync(session, adapter);

        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3}]}""", first.Arguments.GetRawText());
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":5},{"line":7}]}""", second.Arguments.GetRawText());
        Assert.IsTrue(settled.IsSuccess, settled.ToString());
        CollectionAssert.AreEqual(new[] { (Main, 5), (Main, 7) }, Lines(settled.Value));
        Assert.IsTrue(settled.Value.All(b => b.Verified));
    }

    [TestMethod]
    public async Task BreakpointEvents_UpdateTheAdapterResults_AndNeverTheStore()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        store.Add(Main, 9);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        // The adapter answers and, in the same packet, reports that breakpoint 1 got resolved at line 4.
        var syncing = session.SyncBreakpointsAsync();
        var request = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.SendTogetherAsync(
            $$$"""{"seq":$seq,"type":"response","request_seq":{{{request.Seq}}},"success":true,"command":"setBreakpoints","body":{"breakpoints":[{"id":1,"verified":false,"line":3,"message":"Not loaded yet","reason":"pending"},{"id":2,"verified":true,"line":9}]}}""",
            """{"seq":$seq,"type":"event","event":"breakpoint","body":{"reason":"changed","breakpoint":{"id":1,"verified":true,"line":4}}}""");
        await syncing.WaitAsync(Patience);
        await adapter.FlushAsync(session);
        var afterChanged = session.Breakpoints;

        await adapter.EventAsync("breakpoint", """{"reason":"removed","breakpoint":{"id":2,"verified":false}}""");
        await adapter.EventAsync("breakpoint", """{"reason":"new","breakpoint":{"id":7,"verified":false,"line":40,"source":{"path":"/work/other.c"}}}""");
        await adapter.EventAsync("breakpoint", """{"reason":"changed","breakpoint":{"id":7,"verified":true,"line":41,"source":{"path":"/work/other.c"}}}""");
        // Not applicable: an unknown ID, no ID, an unknown reason, no breakpoint.
        await adapter.EventAsync("breakpoint", """{"reason":"changed","breakpoint":{"id":99,"verified":true,"line":1}}""");
        await adapter.EventAsync("breakpoint", """{"reason":"changed","breakpoint":{"verified":false,"line":3}}""");
        await adapter.EventAsync("breakpoint", """{"reason":"renumbered","breakpoint":{"id":1,"verified":false}}""");
        await adapter.EventAsync("breakpoint", """{"reason":"changed"}""");
        await adapter.FlushAsync(session);
        var afterEvents = session.Breakpoints;
        var created = session.AdapterBreakpoints;
        await adapter.EventAsync("breakpoint", """{"reason":"removed","breakpoint":{"id":7,"verified":false}}""");
        await adapter.FlushAsync(session);
        var createdAfterRemoval = session.AdapterBreakpoints;

        // The next request for the source still asks for the lines the user chose.
        store.Add(Main, 12);
        var resent = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(resent, Verified(3, 9, 12));
        await session.WaitForBreakpointSyncAsync().WaitAsync(Patience);

        Assert.IsTrue(afterChanged[0].Verified);
        Assert.AreEqual(4, afterChanged[0].Line);
        Assert.AreEqual(3, afterChanged[0].Requested.Line);
        Assert.IsNull(afterChanged[0].Adapter!.Message);
        Assert.IsTrue(afterChanged[1].Verified);
        // Removed by the adapter: no adapter result any more, but still the user's breakpoint.
        Assert.HasCount(2, afterEvents);
        Assert.IsTrue(afterEvents[0].Verified);
        Assert.AreEqual(9, afterEvents[1].Requested.Line);
        Assert.IsNull(afterEvents[1].Adapter);
        Assert.IsNull(afterEvents[1].Error);
        Assert.IsFalse(afterEvents[1].Verified);
        // Created by the adapter: known to the session only.
        var adapterCreated = created.Single();
        Assert.AreEqual(7, adapterCreated.Id);
        Assert.IsTrue(adapterCreated.Verified);
        Assert.AreEqual(41, adapterCreated.Line);
        Assert.AreEqual("/work/other.c", adapterCreated.Source!.Path);
        Assert.IsEmpty(createdAfterRemoval);
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3},{"line":9},{"line":12}]}""", resent.Arguments.GetRawText());
        Assert.AreEqual(3, store.Count);
        Assert.IsTrue(session.Breakpoints.All(b => b.Verified));
    }

    [TestMethod]
    public async Task Sync_AdapterRejectsOneSource_ReportsItOnThatSourcesBreakpointsAndGoesOn()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        store.Add(Util, 14);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        var syncing = session.SyncBreakpointsAsync();
        await adapter.FailAsync(await adapter.ReceiveAsync("setBreakpoints"), "No debug information for main.c");
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), Verified(14));
        var synced = await syncing.WaitAsync(Patience);

        Assert.IsTrue(synced.IsSuccess, synced.ToString());
        var rejected = synced.Value[0];
        Assert.AreEqual(Main, rejected.Requested.Path);
        Assert.IsNull(rejected.Adapter);
        Assert.IsFalse(rejected.Verified);
        Assert.AreEqual(ErrorCodes.ProviderFailure, rejected.Error!.Code);
        Assert.AreEqual("request_failed", rejected.Error.Details!["reason"]);
        Assert.AreEqual("No debug information for main.c", rejected.Error.Message);
        Assert.IsTrue(synced.Value[1].Verified);
        Assert.AreEqual(2, store.Count);
    }

    [TestMethod]
    [DataRow("""{"breakpoints":[]}""")]
    [DataRow("""{"breakpoints":[{"line":3}]}""")]
    [DataRow("""{"breakpoints":[{"id":1,"verified":true},{"id":2,"verified":true}]}""")]
    public async Task Sync_ResponseDoesNotDescribeTheRequestedBreakpoints_FailsAndKeepsThem(string body)
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        var syncing = session.SyncBreakpointsAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), body);
        var synced = await syncing.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, synced.Error!.Code);
        Assert.AreEqual("malformed_response", synced.Error.Details!["reason"]);
        var breakpoint = session.Breakpoints.Single();
        Assert.IsNull(breakpoint.Adapter);
        Assert.AreEqual(synced.Error, breakpoint.Error);
        Assert.IsNotNull(store.Find(Main, 3));
    }

    [TestMethod]
    public async Task Sync_AdapterAnswersAfterTheTimeout_TimesOutAndThenTakesTheLateAnswer()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        var adapter = new FakeDebugAdapter();
        var time = new FakeTimeProvider();
        await using var session = NewSession(adapter, new DebugSessionOptions { Time = time, RequestTimeout = TimeSpan.FromSeconds(5) });
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        var syncing = session.SyncBreakpointsAsync();
        var request = await adapter.ReceiveAsync("setBreakpoints");
        time.Advance(TimeSpan.FromSeconds(5));
        var timedOut = await syncing.WaitAsync(Patience);
        var whileUnanswered = session.Breakpoints.Single();
        await adapter.RespondAsync(request, Verified(3));
        await adapter.FlushAsync(session);
        var settled = await session.WaitForBreakpointSyncAsync().WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.Timeout, timedOut.Error!.Code);
        Assert.AreEqual(ErrorCodes.Timeout, whileUnanswered.Error!.Code);
        Assert.IsNull(whileUnanswered.Adapter);
        // The adapter did set the breakpoint, so its answer counts although nobody waited for it any more.
        Assert.IsTrue(settled.IsSuccess, settled.ToString());
        Assert.IsTrue(settled.Value.Single().Verified);
        Assert.IsNull(settled.Value.Single().Error);
    }

    [TestMethod]
    public async Task Sync_AdapterExitsBeforeAnswering_FailsWithTheConnectionError()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        store.Add(Util, 14);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        var syncing = session.SyncBreakpointsAsync();
        await adapter.ReceiveAsync("setBreakpoints");
        adapter.Disconnect();
        var synced = await syncing.WaitAsync(Patience);
        // The session has ended: the store can still be used and nothing reaches the session any more.
        var addedAfterwards = store.Add(Main, 30);
        var again = await session.SyncBreakpointsAsync().WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.ProviderFailure, synced.Error!.Code);
        Assert.AreEqual("disconnected", synced.Error.Details!["reason"]);
        Assert.AreEqual(DebugSessionState.Terminated, session.State);
        Assert.IsTrue(addedAfterwards.IsSuccess, addedAfterwards.ToString());
        Assert.AreEqual(ErrorCodes.InvalidState, again.Error!.Code);
        Assert.AreEqual(3, store.Count);
    }

    [TestMethod]
    public async Task Sync_PathsOfOneFileSpelledDifferently_AreOneSourceWithOneRequest()
    {
        var store = new BreakpointStore(PathRules.MacOS);
        store.Add("/work/Main.c", 3);
        store.Add("/WORK/main.c", 9);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        var syncing = session.SyncBreakpointsAsync();
        var request = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(request, Verified(3, 9));
        var synced = await syncing.WaitAsync(Patience);
        store.Add("/Work/MAIN.c", 12);
        var resent = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(resent, Verified(3, 9, 12));
        await session.WaitForBreakpointSyncAsync().WaitAsync(Patience);
        await AssertNothingElseWasSentAsync(session, adapter);

        Assert.AreEqual("""{"source":{"path":"/work/Main.c"},"breakpoints":[{"line":3},{"line":9}]}""", request.Arguments.GetRawText());
        Assert.IsTrue(synced.IsSuccess, synced.ToString());
        Assert.HasCount(2, synced.Value);
        Assert.AreEqual("""{"source":{"path":"/work/Main.c"},"breakpoints":[{"line":3},{"line":9},{"line":12}]}""", resent.Arguments.GetRawText());
    }

    [TestMethod]
    public async Task StoreChange_BeforeTheAdapterAcceptsConfiguration_WaitsForSync()
    {
        var store = new BreakpointStore(PathRules.Linux);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);

        var withoutStore = await session.SyncBreakpointsAsync().WaitAsync(Patience);
        session.UseBreakpoints(store);
        store.Add(Main, 3);
        var beforeStart = await session.WaitForBreakpointSyncAsync().WaitAsync(Patience);
        var syncBeforeStart = await session.SyncBreakpointsAsync().WaitAsync(Patience);
        // The start sequence receives exactly its own requests: nothing was sent for the early change.
        await StartAsync(session, adapter);
        var syncing = session.SyncBreakpointsAsync();
        var request = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(request, Verified(3));
        var synced = await syncing.WaitAsync(Patience);

        Assert.AreEqual(ErrorCodes.InvalidState, withoutStore.Error!.Code);
        Assert.AreEqual("no_breakpoint_store", withoutStore.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidState, beforeStart.Error!.Code);
        Assert.AreEqual("not_initialized", beforeStart.Error.Details!["reason"]);
        Assert.AreEqual("not_initialized", syncBeforeStart.Error!.Details!["reason"]);
        Assert.AreEqual(4, request.Seq);
        Assert.IsTrue(synced.IsSuccess, synced.ToString());
        Assert.IsTrue(synced.Value.Single().Verified);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.UseBreakpoints(new BreakpointStore(PathRules.Linux)));
    }

    [TestMethod]
    public async Task Sync_ConditionHitConditionAndLogMessage_AreForwardedWhenTheAdapterSupportsThem()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        store.Add(Main, 9, condition: "i == 2", hitCondition: "5", logMessage: "i={i}");
        store.Add(Main, 12, hitCondition: "% 3");
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter, ConditionCapabilities);

        var syncing = session.SyncBreakpointsAsync();
        var request = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(request, Verified(3, 9, 12));
        var synced = await syncing.WaitAsync(Patience);

        Assert.AreEqual(
            """{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3},{"line":9,"condition":"i == 2","hitCondition":"5","logMessage":"i={i}"},{"line":12,"hitCondition":"% 3"}]}""",
            request.Arguments.GetRawText());
        AssertFollowsTheSchema(request);
        Assert.IsTrue(synced.IsSuccess, synced.ToString());
        Assert.IsTrue(synced.Value.All(b => b.Verified && b.Error is null));
        Assert.AreEqual("i == 2", synced.Value[1].Requested.Condition);
    }

    [TestMethod]
    public async Task Sync_ConditionTheAdapterCannotHonor_FailsThatBreakpointAndKeepsItInTheStore()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        store.Add(Main, 9, condition: "i == 2");
        store.Add(Main, 12, hitCondition: "5");
        store.Add(Main, 15, logMessage: "i={i}");
        store.Add("/work/only.c", 5, logMessage: "here");
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);

        // Only the plain breakpoint is sent; a source with nothing sendable gets no request at all.
        var syncing = session.SyncBreakpointsAsync();
        var request = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(request, Verified(3));
        var synced = await syncing.WaitAsync(Patience);
        await AssertNothingElseWasSentAsync(session, adapter);
        // Dropping the condition makes the breakpoint sendable.
        store.SetConditions(Main, 9, null, null, null);
        var resent = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(resent, Verified(3, 9));
        var settled = await session.WaitForBreakpointSyncAsync().WaitAsync(Patience);

        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3}]}""", request.Arguments.GetRawText());
        Assert.IsTrue(synced.IsSuccess, synced.ToString());
        Assert.HasCount(5, synced.Value);
        Assert.IsTrue(synced.Value[0].Verified);
        AssertUnsupported(synced.Value[1], 9, DapCapability.SupportsConditionalBreakpoints);
        AssertUnsupported(synced.Value[2], 12, DapCapability.SupportsHitConditionalBreakpoints);
        AssertUnsupported(synced.Value[3], 15, DapCapability.SupportsLogPoints);
        AssertUnsupported(synced.Value[4], 5, DapCapability.SupportsLogPoints);
        // Nothing was removed or stripped of its condition.
        Assert.AreEqual(5, store.Count);
        Assert.AreEqual("5", store.Find(Main, 12)!.HitCondition);
        Assert.AreEqual("i={i}", store.Find(Main, 15)!.LogMessage);
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3},{"line":9}]}""", resent.Arguments.GetRawText());
        Assert.IsTrue(settled.Value[1].Verified);
        Assert.IsNull(settled.Value[1].Error);
        AssertUnsupported(settled.Value[2], 12, DapCapability.SupportsHitConditionalBreakpoints);
    }

    [TestMethod]
    public async Task CapabilitiesEvent_AddsConditionSupport_SendsTheBreakpointThatWasHeldBack()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        store.Add(Main, 9, condition: "i == 2");
        store.Add(Util, 14);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        await StartAsync(session, adapter);
        var syncing = session.SyncBreakpointsAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), Verified(3));
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), Verified(14));
        var before = (await syncing.WaitAsync(Patience)).Value;

        // A change of other capabilities sends nothing; the one the breakpoint waits for resends its source only.
        await adapter.EventAsync("capabilities", """{"capabilities":{"supportsRestartRequest":true}}""");
        await adapter.EventAsync("capabilities", """{"capabilities":{"supportsConditionalBreakpoints":true}}""");
        var resent = await adapter.ReceiveAsync("setBreakpoints");
        await adapter.RespondAsync(resent, Verified(3, 9));
        var after = await session.WaitForBreakpointSyncAsync().WaitAsync(Patience);
        await AssertNothingElseWasSentAsync(session, adapter);

        AssertUnsupported(before[1], 9, DapCapability.SupportsConditionalBreakpoints);
        Assert.AreEqual("""{"source":{"path":"/work/main.c"},"breakpoints":[{"line":3},{"line":9,"condition":"i == 2"}]}""", resent.Arguments.GetRawText());
        Assert.IsTrue(after.IsSuccess, after.ToString());
        Assert.IsTrue(after.Value[1].Verified);
        Assert.IsNull(after.Value[1].Error);
    }

    [TestMethod]
    public async Task SetExceptionBreakpoints_SelectedFilters_AreSentByIdWithConditionsAsFilterOptions()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await StartAsync(session, adapter, ExceptionFilters + ""","supportsExceptionFilterOptions":true""");

        var advertised = session.Capabilities.ExceptionBreakpointFilters;
        var setting = session.SetExceptionBreakpointsAsync(Select(("user", "ex is IOException"), ("all", null)));
        var request = await adapter.ReceiveAsync("setExceptionBreakpoints");
        await adapter.RespondAsync(request, """{"breakpoints":[{"id":7,"verified":true},{"id":8,"verified":false,"message":"Unknown type IOException"}]}""");
        var set = await setting.WaitAsync(Patience);
        var selected = session.ExceptionBreakpoints;
        await adapter.EventAsync("breakpoint", """{"reason":"changed","breakpoint":{"id":8,"verified":true}}""");
        await adapter.FlushAsync(session);
        var afterEvent = session.ExceptionBreakpoints;

        CollectionAssert.AreEqual(new[] { "uncaught", "all", "user" }, advertised.Select(f => f.Filter).ToArray());
        Assert.IsTrue(advertised[0].Default);
        Assert.IsTrue(advertised[2].SupportsCondition);
        Assert.AreEqual("Exception type", advertised[2].ConditionDescription);
        Assert.AreEqual("""{"filters":["all"],"filterOptions":[{"filterId":"user","condition":"ex is IOException"}]}""", request.Arguments.GetRawText());
        foreach (var required in DapSpec.Required("SetExceptionBreakpointsArguments"))
        {
            Assert.IsTrue(request.Arguments.TryGetProperty(required, out _), required);
        }

        foreach (var required in DapSpec.Required("ExceptionFilterOptions"))
        {
            Assert.IsTrue(request.Arguments.GetProperty("filterOptions")[0].TryGetProperty(required, out _), required);
        }

        // Results come back as `filters` first, then `filterOptions`; they are reported in selection order.
        Assert.IsTrue(set.IsSuccess, set.ToString());
        Assert.HasCount(2, set.Value);
        Assert.AreEqual("user", set.Value[0].Selection.FilterId);
        Assert.AreEqual(8, set.Value[0].Adapter!.Id);
        Assert.IsFalse(set.Value[0].Adapter!.Verified);
        Assert.AreEqual("Unknown type IOException", set.Value[0].Adapter!.Message);
        Assert.AreEqual("all", set.Value[1].Selection.FilterId);
        Assert.AreEqual(7, set.Value[1].Adapter!.Id);
        Assert.IsTrue(set.Value[1].Adapter!.Verified);
        CollectionAssert.AreEqual(set.Value.ToArray(), selected.ToArray());
        Assert.IsTrue(afterEvent[0].Adapter!.Verified);
        Assert.IsTrue(afterEvent[1].Adapter!.Verified);
    }

    [TestMethod]
    public async Task SetExceptionBreakpoints_SelectionTheAdapterCannotTake_IsRejectedAndNothingIsSent()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await StartAsync(session, adapter, ExceptionFilters + ""","supportsExceptionFilterOptions":true""");

        var unknown = await session.SetExceptionBreakpointsAsync(Select(("all", null), ("thrown", null))).WaitAsync(Patience);
        var duplicate = await session.SetExceptionBreakpointsAsync(Select(("all", null), ("all", null))).WaitAsync(Patience);
        var unconditional = await session.SetExceptionBreakpointsAsync(Select(("all", "ex is IOException"))).WaitAsync(Patience);
        await AssertNothingElseWasSentAsync(session, adapter);

        Assert.AreEqual(ErrorCodes.InvalidArgument, unknown.Error!.Code);
        Assert.AreEqual("unknown_filter", unknown.Error.Details!["reason"]);
        Assert.AreEqual("thrown", unknown.Error.Details["filter"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, duplicate.Error!.Code);
        Assert.AreEqual("duplicate_filter", duplicate.Error.Details!["reason"]);
        // ExceptionBreakpointsFilter.supportsCondition: "If false or missing, a condition can not be set."
        Assert.AreEqual(ErrorCodes.Unsupported, unconditional.Error!.Code);
        Assert.AreEqual("condition_unsupported", unconditional.Error.Details!["reason"]);
        Assert.IsEmpty(session.ExceptionBreakpoints);
    }

    [TestMethod]
    public async Task SetExceptionBreakpoints_AdapterWithoutFilterOptions_RejectsConditionsAndSendsPlainFilters()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await StartAsync(session, adapter, ExceptionFilters);

        var conditional = await session.SetExceptionBreakpointsAsync(Select(("user", "ex is IOException"))).WaitAsync(Patience);
        var setting = session.SetExceptionBreakpointsAsync(Select(("user", null), ("uncaught", null)));
        var request = await adapter.ReceiveAsync("setExceptionBreakpoints");
        // The response body is optional.
        await adapter.RespondAsync(request);
        var set = await setting.WaitAsync(Patience);
        var rejecting = session.SetExceptionBreakpointsAsync(Select(("all", null)));
        await adapter.FailAsync(await adapter.ReceiveAsync("setExceptionBreakpoints"), "Not while running");
        var rejected = await rejecting.WaitAsync(Patience);
        var afterRejection = session.ExceptionBreakpoints;
        var clearing = session.SetExceptionBreakpointsAsync([]);
        var clear = await adapter.ReceiveAsync("setExceptionBreakpoints");
        await adapter.RespondAsync(clear, """{"breakpoints":[]}""");
        var cleared = await clearing.WaitAsync(Patience);

        // Never sent without its condition.
        Assert.AreEqual(ErrorCodes.Unsupported, conditional.Error!.Code);
        Assert.AreEqual("capability_missing", conditional.Error.Details!["reason"]);
        Assert.AreEqual(DapCapability.SupportsExceptionFilterOptions, conditional.Error.Details["capability"]);
        Assert.AreEqual("""{"filters":["user","uncaught"]}""", request.Arguments.GetRawText());
        Assert.IsTrue(set.IsSuccess, set.ToString());
        CollectionAssert.AreEqual(new[] { "user", "uncaught" }, set.Value.Select(b => b.Selection.FilterId).ToArray());
        Assert.IsTrue(set.Value.All(b => b.Adapter is null));
        // A rejected request leaves the selection as the adapter last accepted it.
        Assert.AreEqual(ErrorCodes.ProviderFailure, rejected.Error!.Code);
        CollectionAssert.AreEqual(new[] { "user", "uncaught" }, afterRejection.Select(b => b.Selection.FilterId).ToArray());
        Assert.AreEqual("""{"filters":[]}""", clear.Arguments.GetRawText());
        Assert.IsTrue(cleared.IsSuccess, cleared.ToString());
        Assert.IsEmpty(session.ExceptionBreakpoints);
    }

    [TestMethod]
    public async Task SetExceptionBreakpoints_AdapterAdvertisesNoFilters_IsUnsupported()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await StartAsync(session, adapter);

        var result = await session.SetExceptionBreakpointsAsync(Select(("uncaught", null))).WaitAsync(Patience);
        await AssertNothingElseWasSentAsync(session, adapter);

        Assert.IsEmpty(session.Capabilities.ExceptionBreakpointFilters);
        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("capability_missing", result.Error.Details!["reason"]);
        Assert.AreEqual("exceptionBreakpointFilters", result.Error.Details["capability"]);
    }

    [TestMethod]
    public async Task Start_StoredBreakpoint_RecordsItsVerifiedStatusFromTheStartRequest()
    {
        var store = new BreakpointStore(PathRules.Linux);
        store.Add(Main, 3);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        session.UseBreakpoints(store);
        var notifications = 0;
        session.BreakpointsChanged += () => Interlocked.Increment(ref notifications);

        var starting = session.StartAsync(DebugSession.SourceBreakpointsOf(store));
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), Verified(3));
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var started = await starting.WaitAsync(Patience);
        Assert.IsTrue(started.IsSuccess, started.ToString());

        // The status comes from the start's own setBreakpoints answer: no second request is sent.
        await AssertNothingElseWasSentAsync(session, adapter);
        var breakpoints = session.Breakpoints;
        Assert.HasCount(1, breakpoints);
        Assert.IsTrue(breakpoints[0].Verified);
        Assert.AreEqual(3, breakpoints[0].Line);
        Assert.AreEqual(3, breakpoints[0].Adapter!.Id);
        Assert.AreNotEqual(0, Volatile.Read(ref notifications));
    }

    /// <summary>
    /// Plays the adapter side of a start for an adapter with <c>supportsConfigurationDoneRequest</c> plus
    /// <paramref name="capabilities"/> (JSON members, each with a leading comma). Fails when the client sends
    /// anything but the start sequence.
    /// </summary>
    private static async Task StartAsync(DebugSession session, FakeDebugAdapter adapter, string capabilities = "")
    {
        var starting = session.StartAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), $$"""{"supportsConfigurationDoneRequest":true{{capabilities}}}""");
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        if (capabilities.Contains("exceptionBreakpointFilters", StringComparison.Ordinal))
        {
            // The start sequence enables the adapter's default filters.
            await adapter.RespondAsync(await adapter.ReceiveAsync("setExceptionBreakpoints"));
        }

        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var started = await starting.WaitAsync(Patience);
        Assert.IsTrue(started.IsSuccess, started.ToString());
    }

    /// <summary>Runs a full synchronization in which the adapter verifies every breakpoint of every source as requested.</summary>
    private static async Task SyncAsync(DebugSession session, FakeDebugAdapter adapter, int sources)
    {
        var syncing = session.SyncBreakpointsAsync();
        for (var i = 0; i < sources; i++)
        {
            var request = await adapter.ReceiveAsync("setBreakpoints");
            await adapter.RespondAsync(request, Verified([.. request.Arguments.GetProperty("breakpoints").EnumerateArray().Select(b => b.GetProperty("line").GetInt32())]));
        }

        var synced = await syncing.WaitAsync(Patience);
        Assert.IsTrue(synced.IsSuccess, synced.ToString());
    }

    /// <summary>
    /// The client's requests are numbered in the order they are written, so a request the adapter receives next
    /// proves that nothing was sent before it.
    /// </summary>
    private static async Task AssertNothingElseWasSentAsync(DebugSession session, FakeDebugAdapter adapter)
    {
        var probing = session.RequestAsync("threads");
        await adapter.RespondAsync(await adapter.ReceiveAsync("threads"), """{"threads":[]}""");
        var probe = await probing.WaitAsync(Patience);
        Assert.IsTrue(probe.IsSuccess, probe.ToString());
    }

    /// <summary>A <c>setBreakpoints</c> response body that verifies one breakpoint per line, with the line as its ID.</summary>
    private static string Verified(params int[] lines) =>
        $$"""{"breakpoints":[{{string.Join(',', lines.Select(line => string.Create(CultureInfo.InvariantCulture, $$"""{"id":{{line}},"verified":true,"line":{{line}}}""")))}}]}""";

    private static ExceptionFilterSelection[] Select(params (string FilterId, string? Condition)[] filters) =>
        [.. filters.Select(f => new ExceptionFilterSelection(f.FilterId, f.Condition))];

    private static (string Path, int Line)[] Lines(IReadOnlyList<SessionBreakpoint> breakpoints) =>
        [.. breakpoints.Select(b => (b.Requested.Path, b.Requested.Line))];

    private static void AssertUnsupported(SessionBreakpoint breakpoint, int line, string capability)
    {
        Assert.AreEqual(line, breakpoint.Requested.Line);
        Assert.IsNull(breakpoint.Adapter);
        Assert.IsFalse(breakpoint.Verified);
        Assert.AreEqual(ErrorCodes.Unsupported, breakpoint.Error!.Code);
        Assert.AreEqual("capability_missing", breakpoint.Error.Details!["reason"]);
        Assert.AreEqual(capability, breakpoint.Error.Details["capability"]);
    }

    /// <summary>Contract: the request has the schema's required arguments and only properties the schema defines.</summary>
    private static void AssertFollowsTheSchema(FakeRequest setBreakpoints)
    {
        foreach (var required in DapSpec.Required("SetBreakpointsArguments"))
        {
            Assert.IsTrue(setBreakpoints.Arguments.TryGetProperty(required, out _), required);
        }

        var defined = DapSpec.Properties("SourceBreakpoint");
        foreach (var breakpoint in setBreakpoints.Arguments.GetProperty("breakpoints").EnumerateArray())
        {
            Assert.AreEqual(JsonValueKind.Number, breakpoint.GetProperty("line").ValueKind);
            foreach (var property in breakpoint.EnumerateObject())
            {
                Assert.IsTrue(defined.TryGetProperty(property.Name, out _), property.Name);
            }
        }
    }
}
