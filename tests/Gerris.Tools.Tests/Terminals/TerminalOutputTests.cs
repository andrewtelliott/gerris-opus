using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Tests.Terminals;

/// <summary>G-201: input reaches the shell verbatim; output is read in pages by line sequence, and lost output is reported.</summary>
[TestClass]
public sealed class TerminalOutputTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    public void Write_TextAndControlBytes_AreForwardedVerbatimInOrder()
    {
        var terminal = new FakePseudoTerminal();
        var session = TerminalSessionTests.Start(terminal);

        var text = session.Write("echo héllo ✓\n");
        var empty = session.Write(string.Empty);
        var control = session.Write([0x03, 0x1B, (byte)'[', (byte)'A']);
        session.Close();

        Assert.IsTrue(text.IsSuccess);
        Assert.IsTrue(empty.IsSuccess);
        Assert.IsTrue(control.IsSuccess);
        Assert.AreEqual("echo héllo ✓\n\u0003\u001b[A", terminal.Input);
    }

    [TestMethod]
    public void ReadOutput_PagesBySequence_ReturnEveryLineOnceAndReofferTheOpenLine()
    {
        var scrollback = new TerminalScrollback(maxBytes: 64 * 1024, maxLines: 1000);
        scrollback.Append(string.Concat(Enumerable.Range(1, 10).Select(i => $"l{i}\r\n")) + "partial");

        var first = scrollback.Read(0, maxLines: 4, maxBytes: 1000).Value;
        var second = scrollback.Read(first.NextCursor, maxLines: 4, maxBytes: 1000).Value;
        var third = scrollback.Read(second.NextCursor, maxLines: 4, maxBytes: 1000).Value;
        scrollback.Append("-done\n");
        var fourth = scrollback.Read(third.NextCursor, maxLines: 4, maxBytes: 1000).Value;
        var fifth = scrollback.Read(fourth.NextCursor, maxLines: 4, maxBytes: 1000).Value;

        CollectionAssert.AreEqual(new[] { "l1", "l2", "l3", "l4" }, Texts(first));
        Assert.AreEqual(4, first.NextCursor);
        CollectionAssert.AreEqual(new[] { "l5", "l6", "l7", "l8" }, Texts(second));
        CollectionAssert.AreEqual(new[] { "l9", "l10", "partial" }, Texts(third));
        Assert.AreEqual(new TerminalLine(11, "partial", TerminalLineEnd.Open), third.Lines[2]);
        Assert.AreEqual(10, third.NextCursor, "The cursor stops before the open line so it is read again once complete.");
        Assert.AreEqual(new TerminalLine(11, "partial-done", TerminalLineEnd.Newline), fourth.Lines.Single());
        Assert.AreEqual(11, fourth.NextCursor);
        Assert.IsEmpty(fifth.Lines);
        Assert.AreEqual(11, fifth.NextCursor);
        Assert.AreEqual(11, fifth.Latest);
        Assert.IsFalse(first.Truncated || second.Truncated || third.Truncated || fourth.Truncated || fifth.Truncated);
    }

    [TestMethod]
    public void ReadOutput_ByteBudget_BoundsThePageButAlwaysReturnsOneLine()
    {
        var scrollback = new TerminalScrollback(maxBytes: 64 * 1024, maxLines: 1000);
        scrollback.Append("0123456789\n0123456789\n0123456789\n");

        var budgeted = scrollback.Read(0, maxLines: 100, maxBytes: 25).Value;
        var tiny = scrollback.Read(budgeted.NextCursor, maxLines: 100, maxBytes: 3).Value;

        Assert.HasCount(2, budgeted.Lines);
        Assert.AreEqual(2, budgeted.NextCursor);
        Assert.AreEqual(3, budgeted.Latest);
        Assert.AreEqual(new TerminalLine(3, "0123456789", TerminalLineEnd.Newline), tiny.Lines.Single());
    }

    [TestMethod]
    public void ReadOutput_AfterEviction_ReportsMissedLinesOnceAndTruncatedBytes()
    {
        var scrollback = new TerminalScrollback(maxBytes: 64 * 1024, maxLines: 5);
        scrollback.Append("a1\na2\na3\n");
        var seen = scrollback.Read(0, 100, 1000).Value;
        scrollback.Append(string.Concat(Enumerable.Range(4, 9).Select(i => $"a{i}\n")));

        var behind = scrollback.Read(seen.NextCursor, 100, 1000).Value;
        var caughtUp = scrollback.Read(behind.NextCursor, 100, 1000).Value;
        var fresh = scrollback.Read(0, 100, 1000).Value;

        // Lines 1..12 were written and 8..12 remain: the reader at cursor 3 lost 4..7, a new reader lost 1..7.
        Assert.IsFalse(seen.Truncated);
        Assert.IsTrue(behind.Truncated);
        Assert.AreEqual(4, behind.MissedLines);
        Assert.AreEqual(8, behind.OldestRetained);
        Assert.AreEqual(12, behind.Latest);
        CollectionAssert.AreEqual(new[] { "a8", "a9", "a10", "a11", "a12" }, Texts(behind));
        Assert.AreEqual(12, behind.NextCursor);
        Assert.AreEqual(0, caughtUp.MissedLines);
        Assert.IsEmpty(caughtUp.Lines);
        Assert.AreEqual(7, fresh.MissedLines);
        Assert.AreEqual("a1a2a3a4a5a6a7".Length, fresh.TruncatedBytes);
        Assert.AreEqual("a1\na2\na3\na4\na5\na6\na7\na8\na9\na10\na11\na12\n".Length, fresh.TotalBytes);
    }

    [TestMethod]
    [DataRow(-1L, 10, 10)]
    [DataRow(4L, 10, 10)]
    [DataRow(0L, 0, 10)]
    [DataRow(0L, 10, 0)]
    public void ReadOutput_CursorOutsideStreamOrNonPositiveLimit_IsRejected(long after, int maxLines, int maxBytes)
    {
        var scrollback = new TerminalScrollback(maxBytes: 1024, maxLines: 10);
        scrollback.Append("one\ntwo\nthree\n");

        var result = scrollback.Read(after, maxLines, maxBytes);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public async Task WaitOutputAsync_NothingNew_WaitsForTheNextOutputThenReturnsIt()
    {
        var terminal = new FakePseudoTerminal();
        var session = TerminalSessionTests.Start(terminal);
        terminal.Emit("ready\r\n");
        var first = (await session.WaitOutputAsync(0, 0, Limit)).Value;

        var waiting = session.WaitOutputAsync(first.NextCursor, first.TotalBytes, Limit).AsTask();
        var completedEarly = waiting.IsCompleted;
        terminal.Emit("more\r\n");
        var second = (await waiting.WaitAsync(Limit)).Value;
        session.Close();

        CollectionAssert.AreEqual(new[] { "ready" }, Texts(first));
        Assert.IsFalse(completedEarly, "The wait returned although nothing was newer than the caller's page.");
        CollectionAssert.AreEqual(new[] { "more" }, Texts(second));
        Assert.IsGreaterThan(first.TotalBytes, second.TotalBytes);
    }

    [TestMethod]
    public async Task WaitOutputAsync_TimeoutCancellationAndEndOfOutput_EachEndTheWait()
    {
        var terminal = new FakePseudoTerminal();
        var session = TerminalSessionTests.Start(terminal);
        terminal.Emit("only\r\n");
        var page = (await session.WaitOutputAsync(0, 0, Limit)).Value;
        using var cancel = new CancellationTokenSource();

        var timedOut = await session.WaitOutputAsync(page.NextCursor, page.TotalBytes, TimeSpan.FromMilliseconds(20));
        var cancellable = session.WaitOutputAsync(page.NextCursor, page.TotalBytes, Limit, cancellationToken: cancel.Token).AsTask();
        await cancel.CancelAsync();
        var cancelled = await cancellable.WaitAsync(Limit);
        var untilEnd = session.WaitOutputAsync(page.NextCursor, page.TotalBytes, Limit).AsTask();
        terminal.Exit(0);
        var ended = await untilEnd.WaitAsync(Limit);
        var invalid = await session.WaitOutputAsync(0, 0, TimeSpan.FromSeconds(-1));
        var afterEnd = session.ReadOutput();
        session.Close();
        var afterClose = session.ReadOutput();

        Assert.IsTrue(timedOut.IsSuccess);
        Assert.IsEmpty(timedOut.Value.Lines);
        Assert.AreEqual(page.TotalBytes, timedOut.Value.TotalBytes);
        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error!.Code);
        Assert.IsTrue(ended.IsSuccess);
        Assert.IsEmpty(ended.Value.Lines);
        Assert.IsTrue(session.OutputEnded);
        Assert.AreEqual(ErrorCodes.InvalidArgument, invalid.Error!.Code);
        CollectionAssert.AreEqual(new[] { "only" }, Texts(afterEnd.Value));
        CollectionAssert.AreEqual(new[] { "only" }, Texts(afterClose.Value), "History stays readable after close.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX)]
    public async Task RealShell_InputIsExecutedAndOutputIsPagedBySequenceWithExplicitTruncation()
    {
        using var temp = TempWorkspace.Create();
        using var service = new TerminalService(limits: new TerminalLimits(ScrollbackLines: 20), defaultWorkingDirectory: () => temp.Root);
        var session = service.Create(TerminalServiceTests.HermeticShell(temp)).Value;
        await TerminalWait.UntilAsync(session, () => TerminalServiceTests.ScreenText(session).Contains(TerminalServiceTests.ScreenPrompt, StringComparison.Ordinal));

        var written = session.Write("i=1; while [ $i -le 60 ]; do echo row-$i-end; i=$((i+1)); done; echo finished-$((6*7))\n");
        var collected = new List<TerminalLine>();
        long cursor = 0, totalBytes = 0, missed = 0;
        while (!collected.Any(line => line.Text == "finished-42"))
        {
            var page = (await session.WaitOutputAsync(cursor, totalBytes, Limit, maxLines: 7)).Value;
            Assert.IsTrue(page.NextCursor > cursor || page.TotalBytes > totalBytes, "No output arrived within the wait limit.");
            Assert.IsLessThan(8, page.Lines.Count);
            collected.AddRange(page.Lines.Where(line => line.End != TerminalLineEnd.Open));
            missed += page.MissedLines;
            cursor = page.NextCursor;
            totalBytes = page.TotalBytes;
        }

        var sequences = collected.Select(line => line.Sequence).ToList();
        var fresh = session.ReadOutput().Value;

        Assert.IsTrue(written.IsSuccess);
        CollectionAssert.AreEqual(sequences.Order().Distinct().ToList(), sequences, "Pages must not repeat or reorder completed lines.");
        Assert.AreEqual(sequences[^1] - sequences.Count, missed, "Every sequence gap must be reported as missed lines.");
        Assert.IsTrue(fresh.Truncated, "62+ lines through a 20-line scrollback must report truncation to a new reader.");
        Assert.IsLessThan(21, fresh.Lines.Count);
        Assert.AreEqual(fresh.OldestRetained - 1, fresh.MissedLines);
        Assert.IsGreaterThan(0L, fresh.TruncatedBytes);
    }

    private static string[] Texts(TerminalOutputPage page) => [.. page.Lines.Select(line => line.Text)];
}
