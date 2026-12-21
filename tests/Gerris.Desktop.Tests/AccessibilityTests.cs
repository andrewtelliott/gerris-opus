using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// The keyboard and automation-name checks the shell can run headless: every interactive control is in the tab order
/// and has a name, and Ctrl+Tab moves focus out of the editor and between the regions. Platform screen readers and the
/// visible focus ring are checked by hand (docs/evidence/G-298.md).
/// </summary>
[TestClass]
public sealed class AccessibilityTests
{
    [TestMethod]
    [TestCategory("UI")]
    public void Shell_InteractiveControls_AreKeyboardReachableAndNamed()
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

            var problems = shell.GetVisualDescendants().OfType<Control>()
                .Where(c => c is (Button and not RepeatButton) or CheckBox or ComboBox or TextBox && c.IsEffectivelyVisible && c.IsEffectivelyEnabled)
                .Where(c => !(c.Focusable && c.IsTabStop) || NameOf(c).Length == 0)
                .Select(c => $"{c.GetType().Name} '{c.Name}' focusable={c.Focusable} name='{NameOf(c)}'")
                .ToList();
            shell.Close();
            Assert.AreEqual(string.Empty, string.Join("; ", problems), "every interactive control needs keyboard focus and a name");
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
