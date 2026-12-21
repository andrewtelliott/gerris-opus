using System.Diagnostics;
using System.Text.RegularExpressions;
using Gerris.Core.Results;
using Gerris.Platform.Terminals;
using Gerris.TestKit;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Tests.Terminals;

/// <summary>
/// G-202: interrupt reaches the terminal's foreground process group only, and close ends the terminal's own processes
/// and nothing else. Real shells on the pseudo-terminal; an unrelated process started by the test stands in for a
/// process outside the terminal. Windows is not run for this task.
/// </summary>
[TestClass]
public sealed class TerminalInterruptTests
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX)]
    public async Task Interrupt_ForegroundChild_DiesWhileShellAndUnrelatedProcessLive()
    {
        using var temp = TempWorkspace.Create();
        using var unrelated = new UnrelatedSleep();
        using var service = new TerminalService(defaultWorkingDirectory: () => temp.Root);
        var session = service.Create(TerminalServiceTests.HermeticShell(temp)).Value;
        await TerminalWait.UntilAsync(session, () => TerminalServiceTests.ScreenText(session).Contains(TerminalServiceTests.ScreenPrompt, StringComparison.Ordinal));

        session.Write("sh -c 'echo \"CHILD=$$\"; exec sleep 300'\n");
        var child = await ReadPidAsync(session, "CHILD");
        using var childProcess = Process.GetProcessById(child);

        var interrupted = session.Interrupt();
        using var timeout = new CancellationTokenSource(ExitTimeout);
        await childProcess.WaitForExitAsync(timeout.Token);

        // The shell is back at its prompt and runs the next command: it survived the interrupt.
        session.Write("echo \"AFTER=$((1+1))\"\n");
        await TerminalWait.UntilAsync(session, () => TerminalServiceTests.ScreenText(session).Contains("AFTER=2", StringComparison.Ordinal));
        using var shell = Process.GetProcessById(session.ProcessId);

        Assert.IsTrue(interrupted.IsSuccess);
        Assert.IsTrue(childProcess.HasExited, "The foreground child must die on interrupt.");
        Assert.IsFalse(shell.HasExited, "The shell that owns the terminal must survive an interrupt.");
        Assert.AreEqual(TerminalState.Running, session.State);
        Assert.IsFalse(unrelated.Process.HasExited, "A process outside the terminal must not receive the interrupt.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX)]
    public async Task Close_RunningForegroundAndBackgroundJobs_EndsTerminalProcessesOnly()
    {
        using var temp = TempWorkspace.Create();
        using var unrelated = new UnrelatedSleep();
        using var service = new TerminalService(defaultWorkingDirectory: () => temp.Root);
        var session = service.Create(TerminalServiceTests.HermeticShell(temp)).Value;
        await TerminalWait.UntilAsync(session, () => TerminalServiceTests.ScreenText(session).Contains(TerminalServiceTests.ScreenPrompt, StringComparison.Ordinal));

        session.Write("sh -c 'echo \"BACKGROUND=$$\"; exec sleep 300' &\n");
        var background = await ReadPidAsync(session, "BACKGROUND");
        session.Write("sh -c 'echo \"CHILD=$$\"; exec sleep 300'\n");
        var child = await ReadPidAsync(session, "CHILD");
        using var shell = Process.GetProcessById(session.ProcessId);
        using var backgroundProcess = Process.GetProcessById(background);
        using var childProcess = Process.GetProcessById(child);

        session.Close();
        using var timeout = new CancellationTokenSource(ExitTimeout);
        await shell.WaitForExitAsync(timeout.Token);
        await childProcess.WaitForExitAsync(timeout.Token);
        await backgroundProcess.WaitForExitAsync(timeout.Token);

        Assert.AreEqual(TerminalState.Closed, session.State);
        Assert.IsFalse(unrelated.Process.HasExited, "Closing a terminal must not end processes outside it.");
    }

    /// <summary>A process outside the terminal, killed when the test ends whatever happened.</summary>
    private sealed class UnrelatedSleep : IDisposable
    {
        public Process Process { get; } = Process.Start(new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false })
            ?? throw new InvalidOperationException("The test process could not be started.");

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                Process.Kill();
            }

            Process.Dispose();
        }
    }

    /// <summary>Waits for <c>label=NUMBER</c> to appear on screen (the command line itself shows <c>label=$…</c>, never digits) and returns the number.</summary>
    private static async Task<int> ReadPidAsync(TerminalSession session, string label)
    {
        var pattern = new Regex($@"{label}=(\d+)");
        await TerminalWait.UntilAsync(session, () => pattern.IsMatch(TerminalServiceTests.ScreenText(session)));
        return int.Parse(pattern.Match(TerminalServiceTests.ScreenText(session)).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }
}
