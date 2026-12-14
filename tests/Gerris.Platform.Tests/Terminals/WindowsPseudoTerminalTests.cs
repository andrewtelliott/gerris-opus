using System.Diagnostics;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Terminals;

/// <summary>
/// G-198: the ConPTY adapter runs an interactive <c>cmd.exe</c> that echoes input, follows resize, and releases
/// its processes and handles on close. Windows only: never executed on the macOS development machine (blocker B5).
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Windows)]
public sealed class WindowsPseudoTerminalTests
{
    private const string Prompt = "gerris-pty> ";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Shell_TypedCommand_IsEchoedAndExecuted()
    {
        using var temp = TempWorkspace.Create();
        using var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);

        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("echo marker-%GERRIS_PTY_VALUE%\r");
        await transcript.WaitForAsync("marker-42", prompt);

        // The typed text (variable unexpanded) is echoed before cmd prints the expanded result.
        var typed = transcript.Text.IndexOf("marker-%GERRIS_PTY_VALUE%", prompt, StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, typed);
        Assert.IsGreaterThan(typed, transcript.Text.IndexOf("marker-42", prompt, StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Shell_ReportsInitialTerminalSizeAndFollowsResize()
    {
        using var temp = TempWorkspace.Create();
        using var terminal = StartShell(temp, new TerminalSize(97, 31));
        var transcript = new TerminalTranscript(terminal);

        // `mode con` prints the console's line and column counts (labels are localized, the numbers are not).
        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("mode con\r");
        prompt = await transcript.WaitForAsync(Prompt, (await transcript.WaitForMatchAsync(@":\s+31\b[\s\S]*?:\s+97\b", prompt)).Index);
        var resized = terminal.Resize(new TerminalSize(120, 50));
        transcript.Type("mode con\r");
        await transcript.WaitForMatchAsync(@":\s+50\b[\s\S]*?:\s+120\b", prompt);

        Assert.IsTrue(resized.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, terminal.Resize(new TerminalSize(0, 50)).Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Shell_Exit_ReportsExitCodeAndEndsOutput()
    {
        using var temp = TempWorkspace.Create();
        using var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);

        await transcript.WaitForAsync(Prompt);
        transcript.Type("exit 7\r");
        var exitCode = await terminal.Exited.WaitAsync(Limit);
        await transcript.Ended.WaitAsync(Limit);

        Assert.AreEqual(7, exitCode);
        Assert.AreEqual(ErrorCodes.InvalidState, terminal.Write("echo late\r"u8).Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Dispose_ShellWithRunningChild_KillsTheTreeAndRejectsFurtherUse()
    {
        using var temp = TempWorkspace.Create();
        var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);

        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("powershell -NoProfile -Command \"Write-Output ('child=' + $PID + '='); Start-Sleep 300\"\r");
        var childMatch = await transcript.WaitForMatchAsync(@"child=(\d+)=", prompt);
        var childId = int.Parse(childMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        using var shell = Process.GetProcessById(terminal.ProcessId);
        using var child = Process.GetProcessById(childId);

        terminal.Dispose();
        terminal.Dispose();
        using var timeout = new CancellationTokenSource(Limit);
        await shell.WaitForExitAsync(timeout.Token);
        await child.WaitForExitAsync(timeout.Token);
        await transcript.Ended.WaitAsync(Limit);

        Assert.AreNotEqual(terminal.ProcessId, childId);
        Assert.IsTrue(terminal.Exited.IsCompleted);
        Assert.AreEqual(ErrorCodes.InvalidState, terminal.Write("x"u8).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidState, terminal.Resize(TerminalSize.Default).Error!.Code);
        Assert.AreEqual(0, terminal.Read(new byte[16]));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DoNotParallelize]
    public async Task Dispose_RepeatedSessions_ReleaseTheirHandles()
    {
        using var temp = TempWorkspace.Create();
        await RunOneSessionAsync(temp);
        using var self = Process.GetCurrentProcess();
        self.Refresh();
        var before = self.HandleCount;

        for (var i = 0; i < 20; i++)
        {
            await RunOneSessionAsync(temp);
        }

        // A leaking session keeps at least its process, pseudoconsole and two pipe handles: 80 or more over 20 runs.
        self.Refresh();
        Assert.IsLessThan(before + 20, self.HandleCount);
    }

    private static async Task RunOneSessionAsync(TempWorkspace temp)
    {
        var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);
        await transcript.WaitForAsync(Prompt);
        terminal.Dispose();
        await transcript.Ended.WaitAsync(Limit);
    }

    private static IPseudoTerminal StartShell(TempWorkspace temp, TerminalSize? size = null)
    {
        var environment = new Dictionary<string, string?> { ["PROMPT"] = "gerris-pty$G ", ["GERRIS_PTY_VALUE"] = "42" };
        var started = PseudoTerminal.Start(new ProcessSpec("cmd.exe", ["/d"], temp.Root, environment), size ?? TerminalSize.Default);
        Assert.IsTrue(started.IsSuccess, started.Error?.ToString());
        return started.Value;
    }
}
