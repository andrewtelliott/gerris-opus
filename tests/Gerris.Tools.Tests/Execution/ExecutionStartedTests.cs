using Gerris.Core.Paths;
using Gerris.TestKit;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>
/// The Started notification of <see cref="ExecutionService"/>: raised once per start, after the operation is findable,
/// and a throwing subscriber does not fail the start. Uses the in-repo fake process.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class ExecutionStartedTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Start_Subscribed_RaisesOnceWithOperationAlreadyFindable()
    {
        using var workspace = TempWorkspace.Create();
        using var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true);
        var raised = new List<(string Id, bool Findable)>();
        service.Started += operation => raised.Add((operation.Id, service.Find(operation.Id).IsSuccess));

        var started = service.Start(Fake("out:x")).Value;
        await started.Completion.WaitAsync(Limit);

        Assert.HasCount(1, raised);
        Assert.AreEqual(started.Id, raised[0].Id);
        Assert.IsTrue(raised[0].Findable, "The operation was not findable when Started was raised.");
    }

    [TestMethod]
    public async Task Start_ThrowingSubscriber_StartSucceedsAndLaterSubscribersStillRun()
    {
        using var workspace = TempWorkspace.Create();
        using var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true);
        var later = 0;
        service.Started += _ => throw new InvalidOperationException("subscriber failure");
        service.Started += _ => later++;

        var result = service.Start(Fake("out:x"));

        Assert.IsTrue(result.IsSuccess, result.Error?.Message);
        Assert.AreEqual(1, later);
        await result.Value.Completion.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task Start_NoSubscriber_StartsAsBefore()
    {
        using var workspace = TempWorkspace.Create();
        using var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true);

        var started = service.Start(Fake("out:x")).Value;

        await started.Completion.WaitAsync(Limit);
        Assert.AreEqual(ExecutionState.Succeeded, started.Snapshot().State);
    }

    private static ExecutionCommand Fake(string argument) =>
        new()
        {
            Id = "run",
            Kind = ExecutionCommandKind.Test,
            Executable = FakeProcess.ExecutablePath,
            Arguments = [argument],
        };
}
