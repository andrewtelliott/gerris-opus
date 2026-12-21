using Avalonia.Controls;
using Gerris.Core.Commands;
using Gerris.Desktop.Build;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-211: the build panel starts, cancels and reports the declared build through the shared execution service, shows
/// its output and diagnostics, and navigates from a diagnostic to its source position. Builds run the in-repo fake process.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class BuildPanelTests
{
    [TestMethod]
    public void StartButton_DeclaredBuild_ShowsSucceededAndOutput()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "out:compiled ok"));
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

            ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart"));

            await UiSession.WaitUntilAsync(() => Status(panel) == "Build succeeded.");
            Assert.AreEqual("Build succeeded.", Status(panel));
            Assert.IsTrue((ExecutionPanelKit.Named<TextBox>(panel, "BuildOutput").Text ?? string.Empty).Contains("compiled ok", StringComparison.Ordinal));
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void CancelButton_RunningBuild_EnabledOnlyWhileRunningAndStopsIt()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "sleep-forever"));
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));
            var cancel = ExecutionPanelKit.Named<Button>(panel, "BuildCancel");
            Assert.IsFalse(cancel.IsEnabled, "Cancel was enabled before any build ran.");

            ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart"));

            await UiSession.WaitUntilAsync(() => cancel.IsEnabled && Status(panel) == "Building...");
            ExecutionPanelKit.Click(cancel);
            await UiSession.WaitUntilAsync(() => Status(panel) == "Build cancelled.");
            Assert.IsFalse(cancel.IsEnabled, "Cancel stayed enabled after the build stopped.");
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void DiagnosticSelection_FailedBuild_OpensFileLineAndColumn()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "out:Program.cs(3,5): error CS1002: ; expected", "exit:1"));
        UiSession.RunAsync(async () =>
        {
            var opened = new List<(string File, int Line, int Column)>();
            var panel = kit.Show(() => new BuildPanel(kit.Engine, (file, line, column) => opened.Add((file, line, column))));
            var diagnostics = ExecutionPanelKit.Named<ListBox>(panel, "BuildDiagnostics");

            ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart"));

            await UiSession.WaitUntilAsync(() => diagnostics.Items.Count == 1);
            diagnostics.SelectedIndex = 0;

            Assert.HasCount(1, opened);
            Assert.AreEqual(("Program.cs", 3, 5), opened[0]);
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void McpStartedBuild_SameEngine_AppearsInPanel()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "out:from mcp"));
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

            var started = await kit.Engine.Commands.InvokeAsync(BuildCommands.StartId, null, new CommandContext("mcp"), CancellationToken.None);

            Assert.IsTrue(started.IsSuccess, started.Error?.Message);
            await UiSession.WaitUntilAsync(() => Status(panel) == "Build succeeded.");
            Assert.AreEqual("Build succeeded.", Status(panel));
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void PanelOpenedLater_RunningBuild_ShownOnceAndCancellable()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "sleep-forever"));
        UiSession.RunAsync(async () =>
        {
            Assert.IsTrue(kit.Engine.Execution!.StartDeclared("build").IsSuccess);
            var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));
            var cancel = ExecutionPanelKit.Named<Button>(panel, "BuildCancel");

            await UiSession.WaitUntilAsync(() => cancel.IsEnabled && Status(panel) == "Building...");
            Assert.HasCount(1, kit.Engine.Execution.List());
            ExecutionPanelKit.Click(cancel);
            await UiSession.WaitUntilAsync(() => Status(panel) == "Build cancelled.");
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void UntrustedFolder_ShowsReasonAndTrustButton()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "out:x"), trusted: false);
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

            await UiSession.WaitUntilAsync(() => Status(panel).Contains("not trusted", StringComparison.Ordinal));
            Assert.IsTrue(ExecutionPanelKit.Named<Button>(panel, "BuildTrust").IsVisible);
            kit.CloseWindows();
        });
    }

    [TestMethod]
    public void Output_100000Lines_KeepsBoundedTailAndFinishes()
    {
        // 10,000,000 bytes with a line feed every 100 characters is exactly 100,000 lines.
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "flood:10000000:out"));
        UiSession.RunAsync(async () =>
        {
            var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

            ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart"));

            await UiSession.WaitUntilAsync(() => Status(panel) == "Build succeeded.");
            Assert.AreEqual("Build succeeded.", Status(panel));
            // The panel keeps at most this many characters of output (its private tail cap).
            const int OutputTailChars = 16_384;
            Assert.IsTrue((ExecutionPanelKit.Named<TextBox>(panel, "BuildOutput").Text ?? string.Empty).Length <= OutputTailChars);
            kit.CloseWindows();
        });
    }

    /// <summary>The status text. Call only on the UI thread.</summary>
    private static string Status(Control panel) => ExecutionPanelKit.Named<TextBlock>(panel, "BuildStatus").Text ?? string.Empty;
}
