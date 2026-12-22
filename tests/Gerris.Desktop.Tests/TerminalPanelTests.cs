using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Gerris.Desktop.Terminals;
using Gerris.Tools.Terminals;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-203 and the UI part of G-199: the terminal panel creates, selects and closes sessions, sends keys to the selected
/// session and draws its screen. Sessions run on fake pseudo-terminals, so the tests are deterministic and start no shell.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class TerminalPanelTests
{
    [TestMethod]
    public void NewTerminal_NoSessionAtStart_StartsNoShell()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();

            Assert.AreEqual(0, harness.Launcher.Terminals.Count);
            Assert.IsEmpty(harness.Service.List());
            Assert.IsNull(harness.Panel.Display.Session);
            Assert.AreEqual("No terminal. Press + to start a shell.", EmptyText(harness.Panel));
        });
    }

    [TestMethod]
    public void NewTerminalButton_StartsOneSessionAndShowsItsTab()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();

            Click(Named<Button>(harness.Panel.TabBar, "NewTerminal")!);

            Assert.AreEqual(1, harness.Launcher.Terminals.Count);
            var session = harness.Service.Selected;
            Assert.IsNotNull(session);
            Assert.AreSame(session, harness.Panel.Display.Session);
            Assert.IsNotNull(Named<Border>(harness.Panel.TabBar, $"Tab-{session.Id}"));
        });
    }

    [TestMethod]
    public void NewTerminalButton_MovesTheKeyboardToTheNewScreen()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();

            Click(Named<Button>(harness.Panel.TabBar, "NewTerminal")!);

            Assert.IsTrue(harness.Panel.Display.IsFocused);
        });
    }

    [TestMethod]
    public void AgentCreate_SelectedScreenAndFocusStayPut_TabIsShown()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var user = harness.Service.Create().Value;
            var newButton = Named<Button>(harness.Panel.TabBar, "NewTerminal")!;
            newButton.Focus();
            UiSession.Pump();
            Assert.IsTrue(newButton.IsFocused);

            var agent = harness.Service.Create(select: false).Value;
            UiSession.Pump();

            Assert.AreSame(user, harness.Service.Selected);
            Assert.AreSame(user, harness.Panel.Display.Session);
            Assert.IsNotNull(Named<Border>(harness.Panel.TabBar, $"Tab-{agent.Id}"));
            Assert.IsTrue(newButton.IsFocused);
            Assert.IsFalse(harness.Panel.Display.IsFocused);
        });
    }

    [TestMethod]
    public void AgentCreate_NothingSelected_ShowsTheTabAndLeavesTheScreenEmpty()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();

            var agent = harness.Service.Create(select: false).Value;
            UiSession.Pump();

            Assert.IsNull(harness.Service.Selected);
            Assert.IsNull(harness.Panel.Display.Session);
            Assert.IsNotNull(Named<Border>(harness.Panel.TabBar, $"Tab-{agent.Id}"));
            Assert.AreEqual("No terminal. Press + to start a shell.", EmptyText(harness.Panel));
        });
    }

    [TestMethod]
    public void SelectAndCloseButtons_SwitchTheScreenAndEndTheSession()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var first = harness.Service.Create().Value;
            var second = harness.Service.Create().Value;
            Assert.AreSame(second, harness.Panel.Display.Session);

            Click(Named<Button>(harness.Panel.TabBar, $"Select-{first.Id}")!);
            Assert.AreSame(first, harness.Panel.Display.Session);

            Click(Named<Button>(harness.Panel.TabBar, $"Close-{first.Id}")!);

            Assert.AreEqual(TerminalState.Closed, first.State);
            Assert.IsNull(Named<Border>(harness.Panel.TabBar, $"Tab-{first.Id}"));
            Assert.AreSame(second, harness.Panel.Display.Session);
        });
    }

    [TestMethod]
    public void TypingAndEnter_ReachTheShell_AndTheOutputRendersOnScreen()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var session = harness.Service.Create().Value;
            var fake = harness.Launcher.Terminals[0];

            harness.Window.KeyTextInput("ls");
            harness.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.AreEqual("ls\r", fake.Input);

            fake.Emit("hello from shell\r\n");
            WaitFor(session, () => ScreenText(session).Contains("hello from shell", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public void CtrlC_SendsTheInterruptByte()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            harness.Service.Create();

            harness.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.None, null);

            Assert.AreEqual("\x03", harness.Launcher.Terminals[0].Input);
        });
    }

    [TestMethod]
    public void ArrowKeys_UseTheCursorFormTheProgramAsksFor()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var session = harness.Service.Create().Value;
            var fake = harness.Launcher.Terminals[0];

            harness.Window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.AreEqual("\x1b[A", fake.Input);

            fake.Emit("\x1b[?1h");
            WaitFor(session, () => session.Screen.ApplicationCursorKeys);
            harness.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.AreEqual("\x1b[A\x1bOB", fake.Input);
        });
    }

    [TestMethod]
    public void Backspace_SendsDeleteToTheShell()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            harness.Service.Create();

            harness.Window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.None, null);

            Assert.AreEqual("\x7f", harness.Launcher.Terminals[0].Input);
        });
    }

    [TestMethod]
    public void Output_BackspaceMovesTheCursorAndColorsAreKept()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var session = harness.Service.Create().Value;

            harness.Launcher.Terminals[0].Emit("ab\b\x1b[31mX\x1b[0m");
            WaitFor(session, () => ScreenText(session).StartsWith("aX", StringComparison.Ordinal));

            var snapshot = session.Screen.Capture();
            Assert.AreEqual(2, snapshot.CursorColumn);
            Assert.IsTrue(snapshot.CursorVisible);
            Assert.AreEqual(TerminalColorKind.Palette, snapshot.Cells.Span[1].Foreground.Kind);
            Assert.AreEqual(1, snapshot.Cells.Span[1].Foreground.Value);
        });
    }

    [TestMethod]
    public void WindowResize_ResizesTheSessionToTheWholeCellsThatFit()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var session = harness.Service.Create().Value;
            var fake = harness.Launcher.Terminals[0];
            var before = session.Size;

            harness.Window.Width = 1200;
            harness.Window.Height = 600;
            UiSession.Pump();
            harness.Window.UpdateLayout();
            UiSession.Pump();

            Assert.IsTrue(session.Size.Columns > before.Columns, $"{session.Size.Columns} <= {before.Columns}");
            Assert.IsTrue(session.Size.Rows > before.Rows, $"{session.Size.Rows} <= {before.Rows}");
            Assert.AreEqual(session.Size, fake.Resizes[^1]);
        });
    }

    [TestMethod]
    public void ShellWindow_BottomPanelHoldsTheTerminalPanelWithAVisibleScreen()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);

            var panel = shell.GetVisualDescendants().OfType<TerminalPanel>().Single();
            ShellTesting.Settle(shell);

            Assert.IsTrue(panel.Display.Bounds.Width > 0, "The screen has no width.");
            Assert.IsTrue(panel.Display.Bounds.Height > 0, "The screen has no height.");
            Assert.IsNotNull(Named<Button>(panel.TabBar, "NewTerminal"));
        });
    }

    [TestMethod]
    public void ShellStart_SelectsTerminalTab_AndStartsNoShell()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);

            Assert.AreEqual("terminal", shell.BottomPanel.SelectedId);
            Assert.AreEqual(0, engine.Terminals.List().Count);
        });
    }

    [TestMethod]
    public void Wheel_ScrollsBackIntoHistory_AndStopsAtTheHistoryCap()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness(new TerminalLimits(ScreenHistoryRows: 20));
            var (session, shell) = StartShell(harness);
            shell.Emit(Lines(0, 100));
            WaitFor(session, () => session.Screen.Capture().HistoryRows == 20);

            Wheel(harness, 100);

            Assert.AreEqual(20, harness.Panel.Display.ScrollOffset);
        });
    }

    [TestMethod]
    public void ShiftPageUpAndDown_ScrollByOnePageAndSendNothing()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var (session, shell) = StartShell(harness);
            shell.Emit(Lines(0, 100));
            WaitFor(session, () => session.Screen.Capture().HistoryRows > 0);

            harness.Window.KeyPress(Key.PageUp, RawInputModifiers.Shift, PhysicalKey.None, null);
            Assert.AreEqual(session.Size.Rows - 1, harness.Panel.Display.ScrollOffset);

            harness.Window.KeyPress(Key.PageDown, RawInputModifiers.Shift, PhysicalKey.None, null);
            Assert.AreEqual(0, harness.Panel.Display.ScrollOffset);
            Assert.AreEqual(string.Empty, shell.Input);
        });
    }

    [TestMethod]
    public void Output_WhileScrolledUp_KeepsTheSameLinesInView()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var (session, shell) = StartShell(harness);
            shell.Emit(Lines(0, 60));
            WaitFor(session, () => session.Screen.Capture().HistoryRows >= 20);
            Wheel(harness, 5);
            var offset = harness.Panel.Display.ScrollOffset;
            var top = TopRow(session, offset);

            // The trailing "tail" has no newline: seeing it means every line above it has scrolled.
            shell.Emit(Lines(60, 70) + "tail");
            WaitFor(session, () => ScreenText(session).Contains("tail", StringComparison.Ordinal));

            Assert.AreEqual(offset + 10, harness.Panel.Display.ScrollOffset);
            Assert.AreEqual(top, TopRow(session, harness.Panel.Display.ScrollOffset));
        });
    }

    [TestMethod]
    public void Output_WhileScrolledUpAtTheHistoryCap_KeepsTheSameLinesInView()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness(new TerminalLimits(ScreenHistoryRows: 20));
            var (session, shell) = StartShell(harness);
            shell.Emit(Lines(0, 100));
            WaitFor(session, () => session.Screen.Capture().HistoryRows == 20);
            Wheel(harness, 1);
            var top = TopRow(session, harness.Panel.Display.ScrollOffset);

            // History is full, so HistoryRows no longer grows; the ten new rows still scroll the view's lines up.
            // One notch is 3 rows, so the view ends at 13 and the top line is still inside the 20-row history.
            shell.Emit(Lines(100, 110) + "tail");
            WaitFor(session, () => ScreenText(session).Contains("tail", StringComparison.Ordinal));

            Assert.AreEqual(13, harness.Panel.Display.ScrollOffset);
            Assert.AreEqual(top, TopRow(session, harness.Panel.Display.ScrollOffset));
        });
    }

    [TestMethod]
    public void Typing_WhileScrolledUp_ReturnsTheViewToTheBottomAndSendsTheKey()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var (session, shell) = StartShell(harness);
            shell.Emit(Lines(0, 100));
            WaitFor(session, () => session.Screen.Capture().HistoryRows > 0);
            Wheel(harness, 5);
            Assert.AreEqual(15, harness.Panel.Display.ScrollOffset);

            harness.Window.KeyTextInput("x");

            Assert.AreEqual(0, harness.Panel.Display.ScrollOffset);
            Assert.AreEqual("x", shell.Input);
        });
    }

    [TestMethod]
    public void CtrlShiftV_PastesTheClipboardWithNewlinesAsCarriageReturns()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var (_, shell) = StartShell(harness);
            harness.Clipboard.Text = "one\ntwo\r\nthree";

            harness.Window.KeyPress(Key.V, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.None, null);

            Assert.AreEqual("one\rtwo\rthree", shell.Input);
        });
    }

    [TestMethod]
    public void CommandV_PastesTheClipboard()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var (_, shell) = StartShell(harness);
            harness.Clipboard.Text = "echo hi";

            harness.Window.KeyPress(Key.V, RawInputModifiers.Meta, PhysicalKey.None, null);

            Assert.AreEqual("echo hi", shell.Input);
        });
    }

    [TestMethod]
    public void Paste_InBracketedPasteMode_IsWrappedAndCannotEndTheBracketEarly()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var (session, shell) = StartShell(harness);
            shell.Emit("\x1b[?2004h");
            WaitFor(session, () => session.Screen.BracketedPasteMode);
            harness.Clipboard.Text = "a\x1b[201~b\x1b\x1b[201~[201~c";

            harness.Window.KeyPress(Key.V, RawInputModifiers.Meta, PhysicalKey.None, null);

            Assert.AreEqual("\x1b[200~abc\x1b[201~", shell.Input);
        });
    }

    [TestMethod]
    public void Paste_EmptyClipboard_SendsNothing()
    {
        UiSession.Run(() =>
        {
            using var harness = new PanelHarness();
            var (_, shell) = StartShell(harness);
            harness.Clipboard.Text = null;

            harness.Window.KeyPress(Key.V, RawInputModifiers.Meta, PhysicalKey.None, null);

            Assert.AreEqual(string.Empty, shell.Input);
        });
    }

    private static (TerminalSession Session, FakeTerminal Shell) StartShell(PanelHarness harness)
    {
        var session = harness.Service.Create().Value!;
        UiSession.Pump();
        return (session, harness.Launcher.Terminals[^1]);
    }

    private static string Lines(int from, int to) =>
        string.Concat(Enumerable.Range(from, to - from).Select(i => $"line {i:D3}\r\n"));

    private static void Wheel(PanelHarness harness, double notches)
    {
        var point = harness.Panel.Display.TranslatePoint(new Point(10, 10), harness.Window)!.Value;
        harness.Window.MouseWheel(point, new Vector(0, notches));
        UiSession.Pump();
    }

    /// <summary>The text of the top row of the view scrolled back by <paramref name="offset"/>.</summary>
    private static string TopRow(TerminalSession session, int offset)
    {
        var snapshot = session.Screen.Capture(offset);
        var text = new StringBuilder();
        for (var column = 0; column < snapshot.Size.Columns; column++)
        {
            var cell = snapshot.Cells.Span[column].Text;
            text.Append(cell.Length == 0 ? " " : cell);
        }

        return text.ToString().TrimEnd();
    }

    private static Button Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UiSession.Pump();
        return button;
    }

    private static TextBlock Status(TerminalPanel panel) => Named<TextBlock>(panel, "Status")!;

    /// <summary>The empty-state prompt's text while it is shown; empty when the prompt is hidden.</summary>
    private static string EmptyText(TerminalPanel panel)
    {
        var empty = Named<Border>(panel, "EmptyTerminal")!;
        return empty.IsVisible ? ((TextBlock)empty.Child!).Text ?? string.Empty : string.Empty;
    }

    /// <summary>The control named <paramref name="name"/> in the visual tree, or null. Names set in code are not in a name scope, so FindControl cannot see them.</summary>
    private static T? Named<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);

    /// <summary>The screen as text, one line per row; blank cells are spaces.</summary>
    private static string ScreenText(TerminalSession session)
    {
        var snapshot = session.Screen.Capture();
        var columns = snapshot.Size.Columns;
        var cells = snapshot.Cells.Span;
        var text = new StringBuilder();
        for (var row = 0; row < snapshot.Size.Rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var cellText = cells[(row * columns) + column].Text;
                text.Append(cellText.Length == 0 ? " " : cellText);
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Pumps the UI until <paramref name="condition"/> holds, woken by the session's change signal (bounded).</summary>
    private static void WaitFor(TerminalSession session, Func<bool> condition)
    {
        // Not disposed: RaiseChanged may still hold this handler after the unsubscribe below, and a
        // disposed semaphore would throw on the session's pump thread and abort the test host.
        var signal = new SemaphoreSlim(0);
        void OnChanged(TerminalSession _) => signal.Release();
        session.Changed += OnChanged;
        try
        {
            while (true)
            {
                UiSession.Pump();
                if (condition())
                {
                    return;
                }

                if (!signal.Wait(TimeSpan.FromSeconds(30)))
                {
                    Assert.Fail("The terminal did not reach the expected state within 30 s.");
                }
            }
        }
        finally
        {
            session.Changed -= OnChanged;
        }
    }

    /// <summary>A panel on a window, its service on fake terminals; disposing closes the window and the service.</summary>
    private sealed class PanelHarness : IDisposable
    {
        public PanelHarness(TerminalLimits? limits = null)
        {
            Service = new TerminalService(Launcher.Start, limits);
            Panel = new TerminalPanel(Service, Clipboard);
            // The tab bar is the bottom strip's accessory in the shell; here it sits above the panel in the same window.
            var content = new DockPanel { Children = { Panel.TabBar, Panel } };
            DockPanel.SetDock(Panel.TabBar, Dock.Top);
            Window = new Window { Width = 640, Height = 320, Content = content };
            Window.Show();
            UiSession.Pump();
        }

        public FakeTerminalLauncher Launcher { get; } = new();

        public FakeClipboard Clipboard { get; } = new();

        public TerminalService Service { get; }

        public TerminalPanel Panel { get; }

        public Window Window { get; }

        public void Dispose()
        {
            Window.Close();
            Service.Dispose();
        }
    }
}
