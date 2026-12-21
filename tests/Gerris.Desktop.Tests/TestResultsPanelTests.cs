using Avalonia.Controls;
using Gerris.Desktop.Testing;
using Gerris.Engine;
using Gerris.TestKit;
using Gerris.Tools.Testing;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-223: the test panel shows the status of the shared test run service, invokes the shared run command, and cancels a
/// running run. Runs use an in-repo fake test profile, so no real test runner starts.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class TestResultsPanelTests
{
    private const string InitialStatus = "No test run has started yet.";

    [TestMethod]
    public void RunButton_NoTestProject_InvokesSharedRunCommandAndShowsReason()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));
        UiSession.Run(() => Assert.AreEqual(InitialStatus, Status(panel)));

        UiSession.Run(() => ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "TestRun")));

        ExecutionPanelKit.WaitUntil(() => Status(panel) != InitialStatus, "The run command did not report back to the panel.");
        Assert.IsEmpty(kit.Engine.TestRuns!.List());
    }

    [TestMethod]
    public void RunStartedThroughSharedService_ShowsPassed()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));

        Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("out:passed"), null, false, false).IsSuccess);

        ExecutionPanelKit.WaitUntil(() => Status(panel).StartsWith("Passed:", StringComparison.Ordinal), "The panel did not show the passed run.");
    }

    [TestMethod]
    public void RunStartedThroughSharedService_ExitCodeFailure_ShowsFailed()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));

        Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("out:boom", "exit:1"), null, false, false).IsSuccess);

        ExecutionPanelKit.WaitUntil(() => Status(panel).StartsWith("Failed:", StringComparison.Ordinal), "The panel did not show the failed run.");
    }

    [TestMethod]
    public void CancelButton_RunningRun_EnabledWhileRunningAndStopsIt()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));
        var cancel = ExecutionPanelKit.Named<Button>(panel, "TestCancel");
        UiSession.Run(() => Assert.IsFalse(cancel.IsEnabled, "Cancel was enabled before any run started."));
        Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("sleep-forever"), null, false, false).IsSuccess);

        ExecutionPanelKit.WaitUntil(() => cancel.IsEnabled && Status(panel).StartsWith("Running:", StringComparison.Ordinal), "The running run did not enable Cancel.");
        UiSession.Run(() => ExecutionPanelKit.Click(cancel));

        ExecutionPanelKit.WaitUntil(() => Status(panel).StartsWith("Cancelled:", StringComparison.Ordinal), "Cancel did not stop the run.");
        UiSession.Run(() => Assert.IsFalse(cancel.IsEnabled, "Cancel stayed enabled after the run stopped."));
    }

    [TestMethod]
    public void PanelOpenedLater_RunningRun_ShownOnceAndCancellable()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("sleep-forever"), null, false, false).IsSuccess);

        var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));
        var cancel = ExecutionPanelKit.Named<Button>(panel, "TestCancel");

        ExecutionPanelKit.WaitUntil(() => cancel.IsEnabled && Status(panel).StartsWith("Running:", StringComparison.Ordinal), "The panel did not show the running run.");
        Assert.HasCount(1, kit.Engine.TestRuns.List());
        UiSession.Run(() => ExecutionPanelKit.Click(cancel));
        ExecutionPanelKit.WaitUntil(() => Status(panel).StartsWith("Cancelled:", StringComparison.Ordinal), "Cancel did not stop the run.");
    }

    /// <summary>A test profile whose process is the in-repo fake, running the given operations.</summary>
    private static TestRunnerProfile FakeProfile(params string[] operations) =>
        new("npm:fake", TestRunnerKind.Npm, "package.json", FakeProcess.ExecutablePath, operations, null);

    /// <summary>The status text. Call only from a condition that runs on the UI thread.</summary>
    private static string Status(Control panel) => ExecutionPanelKit.Named<TextBlock>(panel, "TestStatus").Text ?? string.Empty;
}
