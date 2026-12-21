using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using Gerris.Tools.Testing;
using Gerris.Tools.Tests.Execution;

namespace Gerris.Tools.Tests.Testing;

/// <summary>
/// G-211/G-223: <see cref="TestRunService"/> is the one place test runs start, so a run started through it is listed,
/// announced once after it is startable, and its results directory is removed when its owner releases it. Uses the
/// in-repo fake process as the runner, so no test framework is needed.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class TestRunServiceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Start_RunStartedBeforeSubscription_ListedOnceAndAnnouncedOnlyForLaterRuns()
    {
        using var workspace = TempWorkspace.Create();
        using var execution = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true);
        using var runs = new TestRunService(execution);
        var first = runs.Start(Profile(), null, false, false).Value;
        var announced = new List<string>();
        runs.Started += run => announced.Add(run.Execution.Id);

        var second = runs.Start(Profile(), null, false, false).Value;

        Assert.HasCount(1, announced);
        Assert.AreEqual(second.Run.Execution.Id, announced[0]);
        var listed = runs.List().Select(run => run.Execution.Id).ToList();
        CollectionAssert.AreEquivalent(new[] { first.Run.Execution.Id, second.Run.Execution.Id }, listed);
        await first.Run.Execution.Completion.WaitAsync(Limit);
        await second.Run.Execution.Completion.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task Start_ThrowingSubscriber_StartStillSucceeds()
    {
        using var workspace = TempWorkspace.Create();
        using var execution = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true);
        using var runs = new TestRunService(execution);
        runs.Started += _ => throw new InvalidOperationException("subscriber failure");

        var result = runs.Start(Profile(), null, false, false);

        Assert.IsTrue(result.IsSuccess, result.Error?.Message);
        await result.Value.Run.Execution.Completion.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task Release_FinishedRun_RemovesItFromListAndDeletesResultsDirectory()
    {
        using var workspace = TempWorkspace.Create();
        using var execution = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true);
        using var runs = new TestRunService(execution);
        var handle = runs.Start(Profile(), null, false, false).Value;
        await handle.Run.Execution.Completion.WaitAsync(Limit);
        Assert.IsTrue(Directory.Exists(handle.ResultsDirectory));

        handle.Release();

        Assert.IsEmpty(runs.List());
        Assert.IsFalse(Directory.Exists(handle.ResultsDirectory));
    }

    [TestMethod]
    public void Dispose_RunStillRunning_StopsItAndLaterStartFailsInvalidState()
    {
        using var workspace = TempWorkspace.Create();
        using var execution = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true);
        var runs = new TestRunService(execution);
        var handle = runs.Start(Profile(), null, false, false).Value;

        runs.Dispose();

        Assert.IsTrue(handle.Run.Execution.Completion.Wait(Limit), "Disposing the service did not stop the run.");
        Assert.IsEmpty(runs.List());
        var late = runs.Start(Profile(), null, false, false);
        Assert.IsFalse(late.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidState, late.Error!.Code);
    }

    private static TestRunnerProfile Profile() =>
        new("npm:fake", TestRunnerKind.Npm, "package.json", FakeProcess.ExecutablePath, ["out:passed"], null);
}
