using System.Text;
using Gerris.Platform.Terminals;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Tests.Terminals;

/// <summary>
/// G-199: terminal output is rendered by the XTerm.NET emulator into a grid of styled cells: colors, cursor
/// movement, backspace, resize and bounded history, readable as snapshots.
/// </summary>
[TestClass]
public sealed class TerminalScreenTests
{
    private const string Esc = "\u001b";

    [TestMethod]
    public void Write_SgrSequences_ColorAndStyleTheCellsTheyCover()
    {
        var screen = new TerminalScreen(new TerminalSize(20, 4), historyRows: 10);

        Write(screen, $"{Esc}[31mR{Esc}[0m {Esc}[1;38;5;202mP{Esc}[48;2;1;2;3mT{Esc}[0mn");
        var snapshot = screen.Capture();

        Assert.AreEqual(new TerminalCell("R", 1, Palette(1), default, TerminalCellStyle.None), snapshot[0, 0]);
        Assert.AreEqual(new TerminalCell(" ", 1, default, default, TerminalCellStyle.None), snapshot[0, 1]);
        Assert.AreEqual(new TerminalCell("P", 1, Palette(202), default, TerminalCellStyle.Bold), snapshot[0, 2]);
        Assert.AreEqual(
            new TerminalCell("T", 1, Palette(202), new TerminalColor(TerminalColorKind.Rgb, 0x010203), TerminalCellStyle.Bold), snapshot[0, 3]);
        Assert.AreEqual(new TerminalCell("n", 1, default, default, TerminalCellStyle.None), snapshot[0, 4]);
        Assert.AreEqual("R PTn", snapshot.RowText(0));
    }

    [TestMethod]
    public void Capture_RowsScrolledOffAfterTheHistoryIsFull_KeepCounting()
    {
        // Ten line feeds on a 4-row screen move the bottom row off 7 times; a 3-row history can hold only 3 of them.
        var screen = new TerminalScreen(new TerminalSize(20, 4), historyRows: 3);
        for (var i = 0; i < 10; i++)
        {
            Write(screen, "row\r\n");
        }

        var full = screen.Capture();
        Assert.AreEqual(3, full.HistoryRows);
        Assert.AreEqual(7L, full.ScrolledRows);

        for (var i = 0; i < 3; i++)
        {
            Write(screen, "row\r\n");
        }

        Assert.AreEqual(10L, screen.Capture().ScrolledRows);
    }

    [TestMethod]
    public void Write_CursorMovement_PlacesTextAndReportsCursor()
    {
        var screen = new TerminalScreen(new TerminalSize(20, 4), historyRows: 10);

        Write(screen, $"abc{Esc}[2;5Hx{Esc}[1;1HZ{Esc}[3;7H");
        var snapshot = screen.Capture();

        CollectionAssert.AreEqual(new[] { "Zbc", "    x", "", "" }, screen.Lines().ToArray());
        Assert.AreEqual(6, snapshot.CursorColumn);
        Assert.AreEqual(2, snapshot.CursorRow);
        Assert.IsTrue(snapshot.CursorVisible);
    }

    [TestMethod]
    public void Write_ModeSequences_ReportApplicationCursorKeysAndBracketedPaste()
    {
        var screen = new TerminalScreen(new TerminalSize(20, 5), 10);

        screen.Write("\u001b[?1h\u001b[?2004h"u8);
        var enabled = (screen.ApplicationCursorKeys, screen.BracketedPasteMode);
        screen.Write("\u001b[?1l\u001b[?2004l"u8);

        Assert.AreEqual((true, true), enabled);
        Assert.AreEqual((false, false), (screen.ApplicationCursorKeys, screen.BracketedPasteMode));
    }

    [TestMethod]
    public void Write_Backspace_MovesLeftSoLaterTextOverwrites()
    {
        var screen = new TerminalScreen(new TerminalSize(20, 4), historyRows: 10);

        // "abc", back twice, overwrite 'b'; then the shell's rubout idiom (back, space, back) erases 'e'.
        Write(screen, "abc\b\bX\r\nde\b \b");
        var snapshot = screen.Capture();

        Assert.AreEqual("aXc", snapshot.RowText(0));
        Assert.AreEqual("d", snapshot.RowText(1));
        Assert.AreEqual(1, snapshot.CursorColumn);
        Assert.AreEqual(1, snapshot.CursorRow);
    }

    [TestMethod]
    public void Resize_LargerGrid_KeepsContentAndAcceptsOutputInTheNewArea()
    {
        var screen = new TerminalScreen(new TerminalSize(20, 5), historyRows: 10);
        Write(screen, "hello");
        var before = screen.Version;

        screen.Resize(new TerminalSize(40, 10));
        Write(screen, $"{Esc}[9;38Hend");
        var snapshot = screen.Capture();

        Assert.AreEqual(new TerminalSize(40, 10), snapshot.Size);
        Assert.AreEqual(400, snapshot.Cells.Length);
        Assert.AreEqual("hello", snapshot.RowText(0));
        Assert.AreEqual(new string(' ', 37) + "end", snapshot.RowText(8));
        Assert.IsGreaterThan(before, screen.Version);
    }

    [TestMethod]
    public void Write_MoreRowsThanScreenAndHistory_KeepsOnlyTheCappedHistory()
    {
        var screen = new TerminalScreen(new TerminalSize(20, 5), historyRows: 10);

        for (var i = 1; i <= 100; i++)
        {
            Write(screen, $"line {i}\r\n");
        }

        var bottom = screen.Capture();
        var top = screen.Capture(scrollOffset: 1000);

        // 100 lines plus the cursor's empty row: the screen shows 97..100, history holds the 10 rows above.
        Assert.AreEqual(10, bottom.HistoryRows);
        Assert.AreEqual("line 97", bottom.RowText(0));
        Assert.AreEqual("line 100", bottom.RowText(3));
        Assert.AreEqual(10, top.ScrollOffset);
        Assert.AreEqual("line 87", top.RowText(0));
        Assert.IsFalse(top.CursorVisible, "The cursor row is scrolled out of view.");
    }

    [TestMethod]
    public void Write_Utf8SplitAcrossCallsAndWideCharacters_OccupyTheRightCells()
    {
        var screen = new TerminalScreen(new TerminalSize(20, 4), historyRows: 10);
        var bytes = Encoding.UTF8.GetBytes("é世x");

        screen.Write(bytes.AsSpan(0, 1));
        screen.Write(bytes.AsSpan(1));
        var snapshot = screen.Capture();

        Assert.AreEqual("é", snapshot[0, 0].Text);
        Assert.AreEqual("世", snapshot[0, 1].Text);
        Assert.AreEqual(2, snapshot[0, 1].Width);
        Assert.AreEqual(0, snapshot[0, 2].Width);
        Assert.AreEqual("x", snapshot[0, 3].Text);
        Assert.AreEqual(4, snapshot.CursorColumn);
    }

    [TestMethod]
    public async Task Session_Output_IsRenderedOnItsScreenAndResizeReachesIt()
    {
        var terminal = new FakePseudoTerminal();
        var session = TerminalSessionTests.Start(terminal);

        terminal.Emit($"{Esc}]0;build shell\u0007{Esc}[32mok{Esc}[0m\r\nnext");
        await TerminalWait.UntilAsync(session, () => session.Screen.Lines()[1] == "next");
        var resized = session.Resize(new TerminalSize(100, 30));
        var snapshot = session.Screen.Capture();
        var title = session.Title;
        session.Close();

        Assert.IsTrue(resized.IsSuccess);
        Assert.AreEqual("build shell", title);
        Assert.AreEqual(new TerminalSize(100, 30), snapshot.Size);
        Assert.AreEqual("ok", snapshot.RowText(0));
        Assert.AreEqual(Palette(2), snapshot[0, 0].Foreground);
        Assert.AreEqual(4, snapshot.CursorColumn);
        Assert.AreEqual(1, snapshot.CursorRow);
    }

    [TestMethod]
    public async Task Session_CursorPositionQuery_IsAnsweredToTheShellAsInput()
    {
        var terminal = new FakePseudoTerminal();
        var session = TerminalSessionTests.Start(terminal);

        terminal.Emit($"ab{Esc}[6n");
        await terminal.WaitForInputAsync($"{Esc}[1;3R");
        session.Close();
    }

    private static void Write(TerminalScreen screen, string output) => screen.Write(Encoding.UTF8.GetBytes(output));

    private static TerminalColor Palette(int index) => new(TerminalColorKind.Palette, index);
}
