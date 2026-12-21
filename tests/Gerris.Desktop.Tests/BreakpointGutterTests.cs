using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Desktop.Debugging;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-183: the breakpoint gutter and F9 change the engine's breakpoint store, the one MCP writes; the gutter shows
/// that store for the active tab and keeps breakpoints on their lines while the text is edited.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class BreakpointGutterTests
{
    [TestMethod]
    public void ToggleAtCaret_CaretLineWithoutBreakpoint_AddsOneToTheStoreAndTheGutter()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo\nthree");
        WithShell(temp, (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            var caret = shell.Editor.TextArea.Document.GetOffset(2, 1);
            shell.Editor.Session!.Select(new TextSelection(caret, caret));

            var result = shell.Breakpoints.ToggleAtCaret();

            Assert.IsTrue(result.IsSuccess);
            Assert.IsNotNull(engine.Breakpoints!.Find(Path(tab), 2));
            CollectionAssert.AreEqual(new[] { 1 }, shell.Editor.Markers.Lines(MarkerKind.Breakpoint).ToList());
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void ToggleAtCaret_CaretLineWithBreakpoint_RemovesItFromTheStoreAndTheGutter()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo");
        WithShell(temp, (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            var caret = shell.Editor.TextArea.Document.GetOffset(2, 1);
            shell.Editor.Session!.Select(new TextSelection(caret, caret));
            Assert.IsTrue(shell.Breakpoints.ToggleAtCaret().IsSuccess);

            var result = shell.Breakpoints.ToggleAtCaret();

            Assert.IsTrue(result.IsSuccess);
            Assert.IsNull(engine.Breakpoints!.Find(Path(tab), 2));
            Assert.IsEmpty(shell.Editor.Markers.Lines(MarkerKind.Breakpoint));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void GutterClick_ClickedLine_TogglesTheStoreBreakpointOnThatLine()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo\nthree");
        WithShell(temp, (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            var view = shell.Editor.TextArea.TextView;
            var markers = shell.Editor.Markers;
            var y = view.GetVisualLine(2)!.VisualTop - view.VerticalOffset + 2;
            var point = markers.TranslatePoint(new Point(markers.Bounds.Width / 2, y), shell)!.Value;

            shell.MouseDown(point, MouseButton.Left);
            shell.MouseUp(point, MouseButton.Left);
            ShellTesting.Settle(shell);

            Assert.IsNotNull(engine.Breakpoints!.Find(Path(tab), 2));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void StoreChange_BreakpointAddedThroughTheStore_AppearsInTheGutterWithoutAClick()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo");
        WithShell(temp, (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);

            Assert.IsTrue(engine.Breakpoints!.Add(Path(tab), 2).IsSuccess);
            ShellTesting.Settle(shell);

            CollectionAssert.AreEqual(new[] { 1 }, shell.Editor.Markers.Lines(MarkerKind.Breakpoint).ToList());
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Edit_LineInsertedAboveBreakpoint_MovesTheStoredBreakpointWithItsSettings()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo");
        WithShell(temp, (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Breakpoints!.Add(Path(tab), 2, condition: "x > 1").IsSuccess);
            ShellTesting.Settle(shell);

            shell.Editor.TextArea.Document.Insert(0, "new\n");

            Assert.IsNull(engine.Breakpoints!.Find(Path(tab), 2));
            var moved = engine.Breakpoints!.Find(Path(tab), 3);
            Assert.IsNotNull(moved);
            Assert.AreEqual("x > 1", moved.Condition);
            CollectionAssert.AreEqual(new[] { 2 }, shell.Editor.Markers.Lines(MarkerKind.Breakpoint).ToList());
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Edit_LineWithBreakpointDeleted_RemovesTheStoredBreakpoint()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo\nthree");
        WithShell(temp, (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Breakpoints!.Add(Path(tab), 2).IsSuccess);
            ShellTesting.Settle(shell);

            var line = shell.Editor.TextArea.Document.GetLineByNumber(2);
            shell.Editor.TextArea.Document.Remove(line.Offset, line.TotalLength);

            Assert.IsNull(engine.Breakpoints!.Find(Path(tab), 2));
            Assert.IsEmpty(shell.Editor.Markers.Lines(MarkerKind.Breakpoint));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void CloseAndReopen_BreakpointSet_KeepsItInTheStoreAndTheGutter()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo");
        WithShell(temp, async (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Breakpoints!.Add(Path(tab), 1).IsSuccess);

            Assert.IsTrue((await shell.Tabs.CloseAsync(tab)).IsSuccess);
            shell.Tabs.Open("app.cs");
            ShellTesting.Settle(shell);

            Assert.IsNotNull(engine.Breakpoints!.Find(Path(tab), 1));
            CollectionAssert.AreEqual(new[] { 0 }, shell.Editor.Markers.Lines(MarkerKind.Breakpoint).ToList());
        });
    }

    [TestMethod]
    public void Gutter_DisabledAndConditionalBreakpoints_ShowTheirOwnLooks()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo\nthree");
        WithShell(temp, (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Breakpoints!.Add(Path(tab), 1, enabled: false).IsSuccess);
            Assert.IsTrue(engine.Breakpoints!.Add(Path(tab), 3, condition: "n > 2").IsSuccess);
            ShellTesting.Settle(shell);

            var looks = shell.Editor.Markers.VisibleGlyphs()
                .Where(glyph => glyph.Kind == MarkerKind.Breakpoint)
                .ToDictionary(glyph => glyph.Line, glyph => glyph.Look);
            Assert.AreEqual(BreakpointLook.Disabled, looks[0]);
            Assert.AreEqual(BreakpointLook.Conditional, looks[2]);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Toggle_NoOpenFile_ReturnsInvalidState()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one");
        WithShell(temp, (shell, _) =>
        {
            var result = shell.Breakpoints.ToggleAtCaret();

            Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Gutter_BreakpointTheAdapterLeavesUnverified_ShowsTheUnverifiedLook()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("app.cs", "one\ntwo\nthree");
        temp.WriteText(DebugTestHarness.LaunchConfigurationFile, DebugTestHarness.LaunchConfigurations);
        var adapter = new FakeDebugAdapter();
        DebugTestHarness.WithLiveShell(temp, adapter, adapterConfigured: true, trusted: true, async (shell, engine) =>
        {
            var tab = shell.Tabs.Open("app.cs").Value;
            ShellTesting.Settle(shell);
            Assert.IsTrue(engine.Breakpoints!.Add(Path(tab), 2).IsSuccess);
            ShellTesting.Settle(shell);

            using var arguments = JsonDocument.Parse("""{"name":"Launch"}""");
            var starting = engine.Commands.InvokeAsync(DebugCommands.Start, arguments.RootElement, CommandContext.Desktop, CancellationToken.None).AsTask();
            await adapter.PlayEngineStartAsync(starting, """{"breakpoints":[{"verified":false,"line":2}]}""");
            ShellTesting.Settle(shell);

            var look = shell.Editor.Markers.VisibleGlyphs()
                .Single(glyph => glyph.Kind == MarkerKind.Breakpoint && glyph.Line == 1)
                .Look;
            Assert.AreEqual(BreakpointLook.Unverified, look);
        });
    }

    private static string Path(EditorTab tab) => tab.Open.Location.Absolute.Value;

    /// <summary>Runs <paramref name="body"/> on the UI thread with the main window shown over a workspace on <paramref name="temp"/>.</summary>
    private static void WithShell(TempWorkspace temp, Func<ShellWindow, GerrisEngine, Task> body) =>
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            engine.Workspaces.Open(temp.Root, watch: false);
            await body(shell, engine);
            shell.Close();
        });
}
