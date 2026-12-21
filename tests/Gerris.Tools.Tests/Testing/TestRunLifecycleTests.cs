using System.Collections.Concurrent;
using Gerris.Core.Paths;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using Gerris.Tools.Tests.Execution;

namespace Gerris.Tools.Tests.Testing;

/// <summary>
/// G-221: a test run's status transitions through <see cref="ExecutionService"/>, and cancelling a run keeps the output
/// it already produced. Uses the in-repo fake process, so no runner is needed.
/// </summary>
[TestClass]
public sealed class TestRunLifecycleTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_CompletedRun_NotifiesChangesAndEndsSucceededWithOutput()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var changes = new ConcurrentQueue<ExecutionState>();
        // The program waits first, so the subscription below is in place before it ends.
        var operation = service.Start(Fake(["sleep:500", "out:passed"])).Value;
        operation.Changed += () => changes.Enqueue(operation.Snapshot().State);

        await operation.Completion.WaitAsync(Limit);

        var snapshot = operation.Snapshot();
        Assert.AreEqual(ExecutionState.Succeeded, snapshot.State);
        Assert.AreEqual(0, snapshot.ExitCode);
        Assert.AreEqual("passed\n", Text(snapshot));
        Assert.IsTrue(changes.Contains(ExecutionState.Succeeded), "The final transition was not announced.");
        Assert.IsFalse(changes.Contains(ExecutionState.Cancelled));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stop_RunWithStdoutBeforeStop_KeepsStdoutAndEndsCancelled()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var operation = service.Start(Fake(["out:partial", "sleep-forever"])).Value;
        await ExecutionWait.UntilAsync(operation, s => s.Output.Entries.Count > 0);

        Assert.IsTrue(service.Stop(operation.Id).IsSuccess);
        await operation.Completion.WaitAsync(Limit);

        var snapshot = operation.Snapshot();
        Assert.AreEqual(ExecutionState.Cancelled, snapshot.State);
        Assert.IsNull(snapshot.ExitCode);
        Assert.AreEqual("partial\n", Text(snapshot));
    }

    private static ExecutionService NewService(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.Root).Value, _ => true);

    private static ExecutionCommand Fake(string[] arguments) =>
        new()
        {
            Id = "run",
            Kind = ExecutionCommandKind.Test,
            Executable = FakeProcess.ExecutablePath,
            Arguments = arguments,
        };

    private static string Text(ExecutionSnapshot snapshot) =>
        string.Concat(snapshot.Output.Entries.Where(e => e.Channel == "stdout").Select(e => e.Text));
}
