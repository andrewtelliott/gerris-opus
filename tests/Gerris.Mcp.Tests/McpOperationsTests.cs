using System.Text.RegularExpressions;
using Gerris.Core.Results;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

[TestClass]
public sealed class McpOperationsTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
    private static readonly Regex Id32 = new("^[0-9A-F]{32}$", RegexOptions.CultureInvariant);

    [TestMethod]
    public async Task Start_CompletedWork_ReturnsIdAndPollReportsResult()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);

        var started = operations.Start("owner", _ => Task.FromResult(Payload(7)));
        var waited = await operations.WaitAsync("owner", started.Value, Guard());

        Assert.IsTrue(started.IsSuccess);
        Assert.IsTrue(Id32.IsMatch(started.Value));
        Assert.AreEqual(McpOperationState.Completed, waited.Value.State);
        Assert.IsNotNull(waited.Value.Result);
        Assert.IsTrue(waited.Value.Result.IsError != true);
        Assert.AreEqual(McpOperationState.Completed, operations.Poll("owner", started.Value).Value.State);
    }

    [TestMethod]
    public async Task Poll_GatedWork_ReportsRunningUntilReleased()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);
        var gate = new TaskCompletionSource<CallToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = operations.Start("owner", ct => gate.Task.WaitAsync(ct)).Value;

        var running = operations.Poll("owner", id);
        gate.SetResult(Payload(1));
        var completed = await operations.WaitAsync("owner", id, Guard());

        Assert.AreEqual(McpOperationState.Running, running.Value.State);
        Assert.IsNull(running.Value.Result);
        Assert.AreEqual(McpOperationState.Completed, completed.Value.State);
    }

    [TestMethod]
    public async Task Cancel_RunningWork_EndsCancelledWithoutResult()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = operations.Start("owner", async ct =>
        {
            observed.SetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return Payload(0);
        }).Value;
        await observed.Task.WaitAsync(Guard());

        var requested = operations.Cancel("owner", id);
        var ended = await operations.WaitAsync("owner", id, Guard());

        Assert.IsTrue(requested.IsSuccess);
        Assert.AreEqual(McpOperationState.Cancelled, ended.Value.State);
        Assert.IsNull(ended.Value.Result);
    }

    [TestMethod]
    public async Task Cancel_CompletedWork_LeavesCompletedState()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);
        var id = operations.Start("owner", _ => Task.FromResult(Payload(2))).Value;
        await operations.WaitAsync("owner", id, Guard());

        var cancelled = operations.Cancel("owner", id);

        Assert.AreEqual(McpOperationState.Completed, cancelled.Value.State);
        Assert.IsNotNull(cancelled.Value.Result);
    }

    [TestMethod]
    public async Task Poll_CompletedOperation_ExpiresAfterRetentionOnInjectedClock()
    {
        var time = new FakeTimeProvider();
        var operations = new McpOperations(time, Retention);
        var id = operations.Start("owner", _ => Task.FromResult(Payload(3))).Value;
        await operations.WaitAsync("owner", id, Guard());

        time.Advance(Retention - TimeSpan.FromSeconds(1));
        var beforeExpiry = operations.Poll("owner", id);
        time.Advance(TimeSpan.FromSeconds(1));
        var afterExpiry = operations.Poll("owner", id);

        Assert.IsTrue(beforeExpiry.IsSuccess);
        Assert.IsFalse(afterExpiry.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, afterExpiry.Error!.Code);
    }

    [TestMethod]
    public async Task Poll_RunningOperation_IsNeverEvictedPastRetention()
    {
        var time = new FakeTimeProvider();
        var operations = new McpOperations(time, Retention);
        var gate = new TaskCompletionSource<CallToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = operations.Start("owner", ct => gate.Task.WaitAsync(ct)).Value;

        time.Advance(TimeSpan.FromDays(1));
        var stillRunning = operations.Poll("owner", id);
        gate.SetResult(Payload(4));
        await operations.WaitAsync("owner", id, Guard());

        Assert.IsTrue(stillRunning.IsSuccess);
        Assert.AreEqual(McpOperationState.Running, stillRunning.Value.State);
    }

    [TestMethod]
    public async Task PollCancelWait_OtherOwner_ReturnNotFoundAndDoNotCancel()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);
        var gate = new TaskCompletionSource<CallToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = operations.Start("owner", ct => gate.Task.WaitAsync(ct)).Value;

        var poll = operations.Poll("intruder", id);
        var cancel = operations.Cancel("intruder", id);
        var wait = await operations.WaitAsync("intruder", id, Guard());
        var owner = operations.Poll("owner", id);
        gate.SetResult(Payload(5));

        Assert.AreEqual(ErrorCodes.NotFound, poll.Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, cancel.Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, wait.Error!.Code);
        Assert.AreEqual(McpOperationState.Running, owner.Value.State);
    }

    [TestMethod]
    public async Task Start_ThrowingWork_BecomesFailedWithSafeError()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);
        var id = operations.Start("owner", _ => throw new InvalidOperationException("boom")).Value;

        var failed = await operations.WaitAsync("owner", id, Guard());

        Assert.AreEqual(McpOperationState.Failed, failed.Value.State);
        Assert.IsTrue(failed.Value.Result!.IsError == true);
        var text = ((TextContentBlock)failed.Value.Result.Content[0]).Text;
        StringAssert.Contains(text, "InvalidOperationException");
        StringAssert.Contains(text, "boom");
        Assert.DoesNotContain("   at ", text);
    }

    [TestMethod]
    public void Start_RegistryFullOfRunningWork_ReturnsLimitExceeded()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);
        var gate = new TaskCompletionSource<CallToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var i = 0; i < McpOperations.MaxOperations; i++)
        {
            operations.Start("owner", ct => gate.Task.WaitAsync(ct));
        }

        var rejected = operations.Start("owner", ct => gate.Task.WaitAsync(ct));
        gate.SetResult(Payload(6));

        Assert.IsFalse(rejected.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, rejected.Error!.Code);
    }

    [TestMethod]
    public void Start_TwoOperations_GetDistinctIds()
    {
        var operations = new McpOperations(new FakeTimeProvider(), Retention);

        var first = operations.Start("owner", _ => Task.FromResult(Payload(8))).Value;
        var second = operations.Start("owner", _ => Task.FromResult(Payload(9))).Value;

        Assert.AreNotEqual(first, second);
    }

    private static CancellationToken Guard() => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private static CallToolResult Payload(int id) => McpResults.Success(new PagedItem(id, "x"), McpPagingTestJson.Default.PagedItem);
}
