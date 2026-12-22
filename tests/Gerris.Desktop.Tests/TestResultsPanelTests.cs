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
    private const string InitialStatus = "No test run yet. Run starts the test project found in this workspace.";

    [TestMethod]
    public void RunButton_NoTestProject_InvokesSharedRunCommandAndShowsReason()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));
            await UiSession.WaitUntilAsync(() => Status(panel) == InitialStatus);

            ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "TestRun"));

            await UiSession.WaitUntilAsync(() => Status(panel) != InitialStatus);
            Assert.AreNotEqual(InitialStatus, Status(panel));
            Assert.IsEmpty(kit.Engine.TestRuns!.List());
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void RunStartedThroughSharedService_ShowsPassed()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));

            Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("out:passed"), null, false, false).IsSuccess);

            await UiSession.WaitUntilAsync(() => Status(panel).StartsWith("Passed:", StringComparison.Ordinal));
            Assert.IsTrue(Status(panel).StartsWith("Passed:", StringComparison.Ordinal));
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void RunStartedThroughSharedService_ExitCodeFailure_ShowsFailed()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));

            Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("out:boom", "exit:1"), null, false, false).IsSuccess);

            await UiSession.WaitUntilAsync(() => Status(panel).StartsWith("Failed:", StringComparison.Ordinal));
            Assert.IsTrue(Status(panel).StartsWith("Failed:", StringComparison.Ordinal));
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void CancelButton_RunningRun_EnabledWhileRunningAndStopsIt()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));
            var cancel = ExecutionPanelKit.Named<Button>(panel, "TestCancel");
            Assert.IsFalse(cancel.IsEnabled, "Cancel was enabled before any run started.");
            Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("sleep-forever"), null, false, false).IsSuccess);

            await UiSession.WaitUntilAsync(() => cancel.IsEnabled && Status(panel).StartsWith("Running:", StringComparison.Ordinal));
            ExecutionPanelKit.Click(cancel);

            await UiSession.WaitUntilAsync(() => Status(panel).StartsWith("Cancelled:", StringComparison.Ordinal));
            Assert.IsFalse(cancel.IsEnabled, "Cancel stayed enabled after the run stopped.");
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void PanelOpenedLater_RunningRun_ShownOnceAndCancellable()
    {
        using var kit = new ExecutionPanelKit(string.Empty);
        UiSession.RunAsync(async () =>
        {
            Assert.IsTrue(kit.Engine.TestRuns!.Start(FakeProfile("sleep-forever"), null, false, false).IsSuccess);

            var panel = kit.Show(() => new TestResultsPanel(kit.Engine, (_, _, _) => { }));
            var cancel = ExecutionPanelKit.Named<Button>(panel, "TestCancel");

            await UiSession.WaitUntilAsync(() => cancel.IsEnabled && Status(panel).StartsWith("Running:", StringComparison.Ordinal));
            Assert.HasCount(1, kit.Engine.TestRuns.List());
            ExecutionPanelKit.Click(cancel);
            await UiSession.WaitUntilAsync(() => Status(panel).StartsWith("Cancelled:", StringComparison.Ordinal));
            kit.CloseWindows();
        });
    }

    /// <summary>A test profile whose process is the in-repo fake, running the given operations.</summary>
    private static TestRunnerProfile FakeProfile(params string[] operations) =>
        new("npm:fake", TestRunnerKind.Npm, "package.json", FakeProcess.ExecutablePath, operations, null);

    /// <summary>The status text. Call only on the UI thread.</summary>
    private static string Status(Control panel) => ExecutionPanelKit.Named<TextBlock>(panel, "TestStatus").Text ?? string.Empty;
}
