using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using Gerris.Core.Commands;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-092: the explorer pane and the bottom panel collapse, reopen and resize around the editor; the editor, its
/// session and its mirror of the document stay the same objects throughout.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class ShellPanesTests
{
    [TestMethod]
    public void ShortcutsAndCommands_CollapseAndReopenBothPanes_AroundTheSameEditor()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "text");
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            engine.Workspaces.Open(temp.Root, watch: false);
            var tab = shell.Tabs.Open("a.txt").Value;
            shell.Editor.TextArea.Focus();
            var editor = new EditorInstances(shell);
            var window = shell.ClientSize;
            var commandKey = (RawInputModifiers)(int)app.PlatformSettings!.HotkeyConfiguration.CommandModifiers;

            Press(shell, Key.B, commandKey);
            Assert.IsFalse(shell.ExplorerPane.IsEffectivelyVisible);
            Assert.IsFalse(shell.ExplorerSash.IsEffectivelyVisible);
            Assert.AreEqual(new Rect(0, 0, window.Width, window.Height - 200), Area(shell, shell.EditorArea), "the editor area takes the explorer's place");
            editor.AssertUnchanged(shell);

            Press(shell, Key.J, commandKey);
            Assert.IsFalse(shell.BottomPanel.IsEffectivelyVisible);
            Assert.IsFalse(shell.BottomSash.IsEffectivelyVisible);
            Assert.AreEqual(new Rect(0, 0, window.Width, window.Height), Area(shell, shell.EditorArea), "with both panes collapsed the editor area fills the window");
            editor.AssertUnchanged(shell);

            Press(shell, Key.B, commandKey);
            Assert.AreEqual(new Rect(0, 0, 260, window.Height), Area(shell, shell.ExplorerPane), "the explorer reopens where and as wide as it was");
            Assert.IsTrue(shell.ExplorerSash.IsEffectivelyVisible);

            Press(shell, Key.J, commandKey);
            Assert.AreEqual(new Rect(260, window.Height - 200, window.Width - 260, 200), Area(shell, shell.BottomPanel));
            Assert.AreEqual(new Rect(260, 0, window.Width - 260, window.Height - 200), Area(shell, shell.EditorArea));
            editor.AssertUnchanged(shell);

            // The same two commands, as the palette and the shortcut mapping will find them in the engine's registry.
            foreach (var (id, pane) in new[] { (ShellWindow.ToggleExplorerCommand, shell.ExplorerPane), (ShellWindow.ToggleBottomPanelCommand, shell.BottomPanel) })
            {
                Assert.IsTrue(engine.Commands.Find(id)!.UiOnly, "pane layout is no MCP operation");
                Assert.IsTrue((await engine.Commands.InvokeAsync(id, null, CommandContext.Desktop, CancellationToken.None)).IsSuccess);
                ShellTesting.Settle(shell);
                Assert.IsFalse(pane.IsEffectivelyVisible, id);

                Assert.IsTrue((await engine.Commands.InvokeAsync(id, null, CommandContext.Desktop, CancellationToken.None)).IsSuccess);
                ShellTesting.Settle(shell);
                Assert.IsTrue(pane.IsEffectivelyVisible, id);
            }

            Assert.AreEqual(new Rect(260, 0, window.Width - 260, window.Height - 200), Area(shell, shell.EditorArea));
            editor.AssertUnchanged(shell);

            // The editor never lost the keyboard or its document.
            shell.KeyTextInput("!");
            Assert.AreEqual("!text", tab.Document.Snapshot.GetText());
            Assert.AreEqual("!text", shell.Editor.TextArea.Document.Text);
            shell.Close();
        });
    }

    [TestMethod]
    public void DraggingTheSashes_ResizesThePanesDownToTheirMinimumSizes_AroundTheSameEditor()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "text");
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            engine.Workspaces.Open(temp.Root, watch: false);
            var tab = shell.Tabs.Open("a.txt").Value;
            shell.Editor.TextArea.Focus();
            var editor = new EditorInstances(shell);
            var window = shell.ClientSize;

            Drag(shell, shell.ExplorerSash, from => from + new Vector(40, 0));
            Assert.AreEqual(300, shell.ExplorerPane.Bounds.Width, 1);
            Assert.AreEqual(300, Area(shell, shell.EditorArea).Left, 1, "the editor area gives the explorer the room");
            Assert.AreEqual(window.Width, Area(shell, shell.EditorArea).Right, 1);

            Drag(shell, shell.ExplorerSash, from => from.WithX(5));
            Assert.AreEqual(ShellWindow.ExplorerMinWidth, shell.ExplorerPane.Bounds.Width, 1, "the explorer stops at its minimum width");

            Drag(shell, shell.ExplorerSash, from => from.WithX(window.Width - 5));
            Assert.AreEqual(ShellWindow.EditorMinWidth, shell.EditorArea.Bounds.Width, 1, "the explorer cannot squeeze the editor below its minimum width");

            Drag(shell, shell.BottomSash, from => from + new Vector(0, -50));
            Assert.AreEqual(250, shell.BottomPanel.Bounds.Height, 1);
            Assert.AreEqual(window.Height - 250, shell.EditorArea.Bounds.Height, 1);

            Drag(shell, shell.BottomSash, from => from.WithY(window.Height - 5));
            Assert.AreEqual(ShellWindow.BottomPanelMinHeight, shell.BottomPanel.Bounds.Height, 1, "the bottom panel stops at its minimum height");

            Drag(shell, shell.BottomSash, from => from.WithY(5));
            Assert.AreEqual(ShellWindow.EditorMinHeight, shell.EditorArea.Bounds.Height, 1, "the bottom panel cannot squeeze the editor below its minimum height");

            editor.AssertUnchanged(shell);
            shell.KeyTextInput("!");
            Assert.AreEqual("!text", tab.Document.Snapshot.GetText());
            Assert.AreEqual("!text", shell.Editor.TextArea.Document.Text);
            shell.Close();
        });
    }

    [TestMethod]
    public void CollapsedPanes_ReopenAtTheSizeTheyWereResizedTo()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            Drag(shell, shell.ExplorerSash, from => from + new Vector(40, 0));
            Drag(shell, shell.BottomSash, from => from + new Vector(0, -50));
            var explorer = shell.ExplorerPane.Bounds.Width;
            var bottom = shell.BottomPanel.Bounds.Height;
            Assert.AreEqual(300, explorer, 1);
            Assert.AreEqual(250, bottom, 1);

            shell.ToggleExplorer();
            shell.ToggleBottomPanel();
            ShellTesting.Settle(shell);
            Assert.AreEqual(new Rect(default, shell.ClientSize), Area(shell, shell.EditorArea));

            shell.ToggleExplorer();
            shell.ToggleBottomPanel();
            ShellTesting.Settle(shell);
            Assert.AreEqual(explorer, shell.ExplorerPane.Bounds.Width, 0.5);
            Assert.AreEqual(bottom, shell.BottomPanel.Bounds.Height, 0.5);

            // Reopened panes resize like before, minimum included.
            Drag(shell, shell.ExplorerSash, from => from.WithX(5));
            Assert.AreEqual(ShellWindow.ExplorerMinWidth, shell.ExplorerPane.Bounds.Width, 1);
            shell.Close();
        });
    }

    private static void Press(ShellWindow shell, Key key, RawInputModifiers modifiers)
    {
        shell.KeyPress(key, modifiers, PhysicalKey.None, null);
        shell.KeyRelease(key, modifiers, PhysicalKey.None, null);
        ShellTesting.Settle(shell);
    }

    /// <summary>Presses the pointer on the middle of <paramref name="sash"/>, moves it to <paramref name="to"/> of that point and releases it.</summary>
    private static void Drag(ShellWindow shell, Control sash, Func<Point, Point> to)
    {
        ShellTesting.Settle(shell);
        var from = ShellTesting.PointIn(shell, sash);
        var target = to(from);
        shell.MouseDown(from, MouseButton.Left);
        shell.MouseMove(target);
        shell.MouseUp(target, MouseButton.Left);
        ShellTesting.Settle(shell);
    }

    private static Rect Area(ShellWindow shell, Control region) =>
        new(region.TranslatePoint(default, shell)!.Value, region.Bounds.Size);

    /// <summary>The editor objects a layout change must not replace: the control, its session, the mirror and the text the view renders.</summary>
    private sealed class EditorInstances
    {
        private readonly CodeEditor _editor;
        private readonly EditorSession _session;
        private readonly DocumentMirror _mirror;
        private readonly TextDocument _text;
        private readonly TextArea _area;

        public EditorInstances(ShellWindow shell)
        {
            _editor = shell.Editor;
            _session = shell.Editor.Session!;
            _mirror = _session.Mirror;
            _text = shell.Editor.TextArea.Document;
            _area = shell.Editor.TextArea;
        }

        public void AssertUnchanged(ShellWindow shell)
        {
            Assert.AreSame(_editor, shell.GetVisualDescendants().OfType<CodeEditor>().Single(), "one editor in the window");
            Assert.AreSame(_area, shell.GetVisualDescendants().OfType<TextArea>().Single());
            Assert.AreSame(_session, shell.Editor.Session, "the same editor session");
            Assert.AreSame(_mirror, _session.Mirror, "the same mirror of the core document");
            Assert.AreSame(_text, shell.Editor.TextArea.Document, "the same text in the view");
            Assert.AreSame(_mirror.Text, _text);
            Assert.IsTrue(shell.Editor.IsEffectivelyVisible);
        }
    }
}
