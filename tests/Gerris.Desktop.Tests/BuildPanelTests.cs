using Avalonia.Controls;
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
        var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

        UiSession.Run(() => ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart")));

        ExecutionPanelKit.WaitUntil(() => Status(panel) == "Build succeeded.", "The build did not report success.");
        UiSession.Run(() => Assert.IsTrue((ExecutionPanelKit.Named<TextBox>(panel, "BuildOutput").Text ?? string.Empty).Contains("compiled ok", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void CancelButton_RunningBuild_EnabledOnlyWhileRunningAndStopsIt()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "sleep-forever"));
        var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));
        var cancel = ExecutionPanelKit.Named<Button>(panel, "BuildCancel");
        UiSession.Run(() => Assert.IsFalse(cancel.IsEnabled, "Cancel was enabled before any build ran."));

        UiSession.Run(() => ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart")));

        ExecutionPanelKit.WaitUntil(() => cancel.IsEnabled && Status(panel) == "Building...", "The running build did not enable Cancel.");
        UiSession.Run(() => ExecutionPanelKit.Click(cancel));
        ExecutionPanelKit.WaitUntil(() => Status(panel) == "Build cancelled.", "Cancel did not stop the build.");
        UiSession.Run(() => Assert.IsFalse(cancel.IsEnabled, "Cancel stayed enabled after the build stopped."));
    }

    [TestMethod]
    public void DiagnosticSelection_FailedBuild_OpensFileLineAndColumn()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "out:Program.cs(3,5): error CS1002: ; expected", "exit:1"));
        var opened = new List<(string File, int Line, int Column)>();
        var panel = kit.Show(() => new BuildPanel(kit.Engine, (file, line, column) => opened.Add((file, line, column))));
        UiSession.Run(() => ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart")));
        var diagnostics = ExecutionPanelKit.Named<ListBox>(panel, "BuildDiagnostics");

        ExecutionPanelKit.WaitUntil(() => diagnostics.Items.Count == 1, "The diagnostic did not appear in the list.");
        UiSession.Run(() => diagnostics.SelectedIndex = 0);

        UiSession.Run(() => Assert.HasCount(1, opened));
        Assert.AreEqual(("Program.cs", 3, 5), opened[0]);
    }

    [TestMethod]
    public void McpStartedBuild_SameEngine_AppearsInPanel()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "out:from mcp"));
        var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

        var started = kit.Engine.Commands.InvokeAsync(BuildCommands.StartId, null, new Gerris.Core.Commands.CommandContext("mcp"), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Assert.IsTrue(started.IsSuccess, started.Error?.Message);
        ExecutionPanelKit.WaitUntil(() => Status(panel) == "Build succeeded.", "The panel did not show the MCP-started build.");
    }

    [TestMethod]
    public void PanelOpenedLater_RunningBuild_ShownOnceAndCancellable()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "sleep-forever"));
        Assert.IsTrue(kit.Engine.Execution!.StartDeclared("build").IsSuccess);
        var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));
        var cancel = ExecutionPanelKit.Named<Button>(panel, "BuildCancel");

        ExecutionPanelKit.WaitUntil(() => cancel.IsEnabled && Status(panel) == "Building...", "The panel did not show the running build.");
        Assert.HasCount(1, kit.Engine.Execution.List());
        UiSession.Run(() => ExecutionPanelKit.Click(cancel));
        ExecutionPanelKit.WaitUntil(() => Status(panel) == "Build cancelled.", "Cancel did not stop the build.");
    }

    [TestMethod]
    public void UntrustedFolder_ShowsReasonAndTrustButton()
    {
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "out:x"), trusted: false);

        var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

        ExecutionPanelKit.WaitUntil(() => Status(panel).Contains("not trusted", StringComparison.Ordinal), "The untrusted reason was not shown.");
        UiSession.Run(() => Assert.IsTrue(ExecutionPanelKit.Named<Button>(panel, "BuildTrust").IsVisible));
    }

    [TestMethod]
    public void Output_100000Lines_KeepsBoundedTailAndFinishes()
    {
        // 10,000,000 bytes with a line feed every 100 characters is exactly 100,000 lines.
        using var kit = new ExecutionPanelKit(ExecutionPanelKit.Command("build", "build", "flood:10000000:out"));
        var panel = kit.Show(() => new BuildPanel(kit.Engine, (_, _, _) => { }));

        UiSession.Run(() => ExecutionPanelKit.Click(ExecutionPanelKit.Named<Button>(panel, "BuildStart")));

        ExecutionPanelKit.WaitUntil(() => Status(panel) == "Build succeeded.", "The 100,000-line build did not finish.");
        // The panel keeps at most this many characters of output (its private tail cap).
        const int OutputTailChars = 16_384;
        UiSession.Run(() => Assert.IsTrue((ExecutionPanelKit.Named<TextBox>(panel, "BuildOutput").Text ?? string.Empty).Length <= OutputTailChars));
    }

    /// <summary>The status text. Call only from a condition that runs on the UI thread.</summary>
    private static string Status(Control panel) => ExecutionPanelKit.Named<TextBlock>(panel, "BuildStatus").Text ?? string.Empty;
}
