using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Gerris.Desktop.Shell;
using Gerris.Desktop.Terminals;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// The keyboard and automation-name checks the shell can run headless: every interactive control in every bottom tab is
/// in the tab order and has a name, and Ctrl+Tab moves focus out of the editor and the terminal. Platform screen readers
/// and the visible focus ring are checked by hand (docs/evidence/G-298.md).
/// </summary>
[TestClass]
public sealed class AccessibilityTests
{
    private static readonly string[] BottomTabIds = ["search", "build", "tests", "debug", "diagnostics", "git", "mcp", "terminal"];
    private static readonly string[] BottomTabTitles = ["SEARCH", "BUILD", "TESTS", "DEBUG", "DIAGNOSTICS", "GIT", "MCP", "TERMINAL"];

    [TestMethod]
    [TestCategory("UI")]
    public void Shell_EveryBottomTab_InteractiveControlsAreKeyboardReachableAndNamed()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "text");
        UiSession.Run(() =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            UiSession.Pump();

            var problems = new List<string>();
            foreach (var id in BottomTabIds)
            {
                shell.BottomPanel.Select(id);
                UiSession.Pump();
                problems.AddRange(UnreachableOrUnnamed(shell));
            }

            shell.Close();
            Assert.AreEqual(string.Empty, string.Join("; ", problems.Distinct()), "every interactive control needs keyboard focus and a name");
        });
    }

    /// <summary>A <c>null</c> foreground paints nothing: the text exists, tests can read it, and nobody can see it.</summary>
    [TestMethod]
    [TestCategory("UI")]
    public void Shell_ExplorerAndEveryBottomTab_PaintAllTheirText()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "text");
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            await shell.Explorer.Settle();

            var unpainted = new List<string>();
            foreach (var id in BottomTabIds)
            {
                shell.BottomPanel.Select(id);
                ShellTesting.Settle(shell);
                unpainted.AddRange(ShellTesting.UnpaintedText(shell));
            }

            var listed = shell.Explorer.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();
            shell.Close();
            Assert.IsTrue(listed.Any(text => text?.EndsWith("a.demo", StringComparison.Ordinal) == true), "the explorer row must be on screen for this check to mean anything");
            Assert.AreEqual(string.Empty, string.Join("; ", unpainted.Distinct()));
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void Shell_BottomTabHeaders_AreVisibleAndNamedByTheirTitles()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "text");
        UiSession.Run(() =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();

            var headers = shell.BottomPanel.GetVisualDescendants().OfType<TabStripItem>()
                .Where(b => b.IsEffectivelyVisible && b.IsTabStop)
                .Select(NameOf)
                .ToList();
            shell.Close();
            CollectionAssert.IsSubsetOf(BottomTabTitles, headers, "every bottom tab has a focusable visible header");
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void CtrlTab_FromEditor_CyclesEveryRegionAndReturns()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "text");
        UiSession.Run(() =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.Editor.TextArea.Focus();
            UiSession.Pump();
            Assert.AreEqual("editor", RegionOf(shell), "the editor starts focused");

            var reached = new HashSet<string>();
            for (var step = 0; step < 3; step++)
            {
                Press(shell, Key.Tab, RawInputModifiers.Control);
                UiSession.Pump();
                reached.Add(RegionOf(shell));
            }

            CollectionAssert.AreEquivalent(new[] { "explorer", "editor", "bottom" }, reached.ToList(), "Ctrl+Tab reaches each region");
            Assert.AreEqual("editor", RegionOf(shell), "three presses come back to the editor");
            shell.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void CtrlShiftTab_FromEditor_GoesToExplorer()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "text");
        UiSession.Run(() =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.Editor.TextArea.Focus();
            UiSession.Pump();

            Press(shell, Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
            UiSession.Pump();
            Assert.AreEqual("explorer", RegionOf(shell), "the region before the editor is the explorer");
            shell.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void CtrlTab_FromTerminal_LeavesTheTerminal()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "text");
        UiSession.Run(() =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.BottomPanel.Select("terminal");
            UiSession.Pump();
            var terminal = (TerminalPanel)shell.BottomPanel.SelectedContent!;
            terminal.Display.Focus();
            UiSession.Pump();
            Assert.IsTrue(terminal.Display.IsKeyboardFocusWithin, "the terminal starts focused");

            Press(shell, Key.Tab, RawInputModifiers.Control);
            UiSession.Pump();
            Assert.IsFalse(terminal.Display.IsKeyboardFocusWithin, "Ctrl+Tab leaves the terminal, which otherwise keeps Tab");
            Assert.AreEqual("explorer", RegionOf(shell), "the bottom panel is last, so the cycle wraps to the explorer");
            shell.Close();
        });
    }

    /// <summary>Unnamed or keyboard-unreachable interactive controls currently in the shell's visual tree.</summary>
    private static List<string> UnreachableOrUnnamed(ShellWindow shell) =>
        shell.GetVisualDescendants().OfType<Control>()
            .Where(c => c is (Button and not RepeatButton) or CheckBox or ComboBox or TextBox && c.IsEffectivelyVisible && c.IsEffectivelyEnabled)
            .Where(c => !(c.Focusable && c.IsTabStop) || NameOf(c).Length == 0)
            .Select(c => $"{c.GetType().Name} '{c.Name}' focusable={c.Focusable} name='{NameOf(c)}'")
            .ToList();

    /// <summary>The automation name, or the visible text of a control whose content is text.</summary>
    private static string NameOf(Control control)
    {
        var name = AutomationProperties.GetName(control);
        if (!string.IsNullOrEmpty(name))
        {
            return name;
        }

        return control is ContentControl { Content: string text } ? text : string.Empty;
    }

    private static string RegionOf(ShellWindow shell) =>
        shell.Explorer.IsKeyboardFocusWithin ? "explorer"
        : shell.Editor.IsKeyboardFocusWithin ? "editor"
        : shell.BottomPanel.IsKeyboardFocusWithin ? "bottom"
        : "none";

    private static void Press(ShellWindow shell, Key key, RawInputModifiers modifiers)
    {
        shell.KeyPress(key, modifiers, PhysicalKey.None, null);
        shell.KeyRelease(key, modifiers, PhysicalKey.None, null);
    }

    private static GerrisEngine Create(TempWorkspace temp)
    {
        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: temp.PathOf("data")));
        Assert.IsTrue(engine.Workspaces.Open(temp.PathOf("proj"), watch: false).IsSuccess);
        return engine;
    }
}
