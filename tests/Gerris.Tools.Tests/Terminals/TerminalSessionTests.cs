using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Terminals;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Tests.Terminals;

/// <summary>G-196: the session contract over a pseudo-terminal: output history, size metadata, input gating, close.</summary>
[TestClass]
public sealed class TerminalSessionTests
{
    [TestMethod]
    public async Task Output_Utf8SplitAcrossReads_IsDecodedIntoScrollbackLines()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal);
        var bytes = Encoding.UTF8.GetBytes("héllo ✓\r\nnext");
        var split = Array.IndexOf(bytes, (byte)0xC3) + 1;

        terminal.Emit(bytes[..split]);
        terminal.Emit(bytes[split..]);
        await TerminalWait.UntilAsync(session, () => session.Scrollback.Latest == 2);
        var lines = TerminalScrollbackTests.ReadAll(session.Scrollback).Lines;
        session.Close();

        Assert.AreEqual(new TerminalLine(1, "héllo ✓", TerminalLineEnd.Newline), lines[0]);
        Assert.AreEqual(new TerminalLine(2, "next", TerminalLineEnd.Open), lines[1]);
    }

    [TestMethod]
    public void Resize_ValidSize_UpdatesMetadataAndNotifiesTerminalOnce()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal);
        var changes = 0;
        session.Changed += _ => Interlocked.Increment(ref changes);

        var resized = session.Resize(new TerminalSize(132, 43));
        var repeated = session.Resize(new TerminalSize(132, 43));
        var size = session.Size;
        session.Close();

        Assert.IsTrue(resized.IsSuccess);
        Assert.IsTrue(repeated.IsSuccess);
        Assert.AreEqual(new TerminalSize(132, 43), size);
        CollectionAssert.AreEqual(new[] { new TerminalSize(132, 43) }, terminal.Resizes.ToArray());
        Assert.IsGreaterThan(0, changes);
    }

    [TestMethod]
    [DataRow(0, 24)]
    [DataRow(80, 0)]
    [DataRow(-1, 24)]
    [DataRow(TerminalSize.MaxDimension + 1, 24)]
    [DataRow(80, TerminalSize.MaxDimension + 1)]
    public void Resize_InvalidSize_IsRejectedAndSizeUnchanged(int columns, int rows)
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal);

        var result = session.Resize(new TerminalSize(columns, rows));
        var size = session.Size;
        session.Close();

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual(TerminalSize.Default, size);
        Assert.IsEmpty(terminal.Resizes);
    }

    [TestMethod]
    public void Write_AfterClose_IsRejectedAndNothingReachesTerminal()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal);

        var accepted = session.Write("ls\n");
        session.Close();
        session.Close();
        var rejected = session.Write("rm -rf /\n");
        var rejectedBytes = session.Write("x"u8);
        var resize = session.Resize(new TerminalSize(100, 30));

        Assert.IsTrue(accepted.IsSuccess);
        Assert.AreEqual(TerminalState.Closed, session.State);
        Assert.IsTrue(terminal.Disposed);
        Assert.AreEqual(ErrorCodes.InvalidState, rejected.Error!.Code);
        Assert.AreEqual("closed", rejected.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.InvalidState, rejectedBytes.Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidState, resize.Error!.Code);
        Assert.AreEqual(TerminalSize.Default, session.Size);
        Assert.AreEqual("ls\n", terminal.Input);
    }

    [TestMethod]
    public async Task Write_AfterShellExit_IsRejectedWhileOutputAndExitCodeStayReadable()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal);

        terminal.Emit("bye\r\n");
        terminal.Exit(3);
        await TerminalWait.UntilAsync(session, () => session.State == TerminalState.Exited && session.Scrollback.Latest == 1);
        var rejected = session.Write("echo late\n");
        var resize = session.Resize(new TerminalSize(90, 20));
        var lines = TerminalScrollbackTests.ReadAll(session.Scrollback).Lines;
        var exitCode = session.ExitCode;
        session.Close();

        Assert.AreEqual(ErrorCodes.InvalidState, rejected.Error!.Code);
        Assert.AreEqual("exited", rejected.Error.Details!["reason"]);
        Assert.AreEqual(3, exitCode);
        Assert.AreEqual("bye", lines.Single().Text);
        Assert.AreEqual("", terminal.Input);
        Assert.IsTrue(resize.IsSuccess, "A panel may still be resized after its shell exited.");
        Assert.AreEqual(new TerminalSize(90, 20), session.Size);
        Assert.IsEmpty(terminal.Resizes);
    }

    [TestMethod]
    public void Write_OverInputLimit_IsRejectedWithoutPartialInput()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal, new TerminalLimits(MaxInputBytes: 8));

        var fits = session.Write("12345678");
        var tooLong = session.Write("123456789");
        var tooManyBytes = session.Write("ééééé");
        session.Close();

        Assert.IsTrue(fits.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, tooLong.Error!.Code);
        Assert.AreEqual(ErrorCodes.LimitExceeded, tooManyBytes.Error!.Code);
        Assert.AreEqual("12345678", terminal.Input);
    }

    [TestMethod]
    public async Task Output_BeyondScrollbackCaps_IsEvictedWhileSessionKeepsRunning()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal, new TerminalLimits(ScrollbackBytes: 4096, ScrollbackLines: 50));

        for (var i = 1; i <= 400; i++)
        {
            terminal.Emit($"line {i}\r\n");
        }

        await TerminalWait.UntilAsync(session, () => session.Scrollback.Latest == 400);
        var page = TerminalScrollbackTests.ReadAll(session.Scrollback);
        var state = session.State;
        session.Close();

        Assert.AreEqual(TerminalState.Running, state);
        Assert.HasCount(50, page.Lines);
        Assert.AreEqual("line 351", page.Lines[0].Text);
        Assert.AreEqual("line 400", page.Lines[^1].Text);
        Assert.AreEqual(350, page.MissedLines);
        Assert.IsTrue(page.Truncated);
    }

    [TestMethod]
    public void Interrupt_RunningSession_SendsEtxAsTheOnlyInput()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal);

        var result = session.Interrupt();
        session.Close();

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("\u0003", terminal.Input);
    }

    [TestMethod]
    public async Task Interrupt_ExitedSession_ReportsInvalidStateAndSendsNothing()
    {
        var terminal = new FakePseudoTerminal();
        var session = Start(terminal);
        terminal.Exit(0);
        await TerminalWait.UntilAsync(session, () => session.State == TerminalState.Exited);

        var result = session.Interrupt();

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual(string.Empty, terminal.Input);
    }

    internal static TerminalSession Start(FakePseudoTerminal terminal, TerminalLimits? limits = null) =>
        new("term-1", "fake", terminal, TerminalSize.Default, limits ?? TerminalLimits.Default);
}
