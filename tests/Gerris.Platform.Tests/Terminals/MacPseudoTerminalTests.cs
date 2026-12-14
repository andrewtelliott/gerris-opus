using System.Diagnostics;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Terminals;

/// <summary>
/// G-197: the macOS PTY runs an interactive shell that echoes input, reports the terminal size, has a controlling
/// terminal, and leaves no process behind on exit or dispose.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.OSX)]
public sealed class MacPseudoTerminalTests
{
    private const string Prompt = "gerris-pty$ ";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Shell_TypedCommand_IsEchoedByTheTerminalAndExecutedInteractively()
    {
        using var temp = TempWorkspace.Create();
        using var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);

        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("case $- in *i*) echo kind-interactive-$(tty | cut -c1-9)-$((6*7));; esac\n");
        await transcript.WaitForAsync("kind-interactive-/dev/ttys-42", prompt);

        // The typed line comes back from the terminal (echo) before the shell's own output.
        var typed = transcript.Text.IndexOf("echo kind-interactive-$(tty", prompt, StringComparison.Ordinal);
        var printed = transcript.Text.IndexOf("kind-interactive-/dev/ttys-42", prompt, StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, typed);
        Assert.IsGreaterThan(typed, printed);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Shell_ReportsInitialTerminalSizeAndFollowsResize()
    {
        using var temp = TempWorkspace.Create();
        using var terminal = StartShell(temp, new TerminalSize(97, 31));
        var transcript = new TerminalTranscript(terminal);

        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("echo size=$(stty size)\n");
        prompt = await transcript.WaitForAsync(Prompt, await transcript.WaitForAsync("size=31 97", prompt));
        var resized = terminal.Resize(new TerminalSize(120, 50));
        transcript.Type("echo size=$(stty size)\n");
        await transcript.WaitForAsync("size=50 120", prompt);
        var invalid = terminal.Resize(new TerminalSize(0, 50));

        Assert.IsTrue(resized.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, invalid.Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Shell_CtrlC_InterruptsForegroundProcessThroughControllingTerminal()
    {
        using var temp = TempWorkspace.Create();
        using var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);

        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("/bin/sh -c 'echo started; exec sleep 300'\n");
        var started = await transcript.WaitForAsync("started\r\n", prompt);
        transcript.Type("\u0003");
        prompt = await transcript.WaitForAsync(Prompt, started);
        transcript.Type("echo status=$?\n");

        // 130 = 128 + SIGINT: the terminal driver signalled the foreground process group, not the shell.
        await transcript.WaitForAsync("status=130", prompt);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Shell_Exit_ReportsExitCodeEndsOutputAndLeavesNoProcess()
    {
        using var temp = TempWorkspace.Create();
        using var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);

        await transcript.WaitForAsync(Prompt);
        transcript.Type("exit 7\n");
        var exitCode = await terminal.Exited.WaitAsync(Limit);
        await transcript.Ended.WaitAsync(Limit);
        var late = terminal.Write("echo late\n"u8);

        Assert.AreEqual(7, exitCode);
        Assert.IsFalse(IsRunning(terminal.ProcessId), "The shell was not reaped.");
        Assert.AreEqual(ErrorCodes.InvalidState, late.Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Dispose_ShellWithBackgroundJobAndNestedShell_KillsTheWholeTree()
    {
        using var temp = TempWorkspace.Create();
        var terminal = StartShell(temp);
        var transcript = new TerminalTranscript(terminal);

        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("sleep 300 & echo job=$!=\n");
        var jobMatch = await transcript.WaitForMatchAsync(@"job=(\d+)=", prompt);
        prompt = await transcript.WaitForAsync(Prompt, jobMatch.Index);
        transcript.Type("/bin/sh\n");
        prompt = await transcript.WaitForAsync(Prompt, prompt);
        transcript.Type("echo nested=$$=; sleep 301\n");
        var nestedMatch = await transcript.WaitForMatchAsync(@"nested=(\d+)=", prompt);
        var job = int.Parse(jobMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var nested = int.Parse(nestedMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        using var jobProcess = Process.GetProcessById(job);
        using var nestedProcess = Process.GetProcessById(nested);

        terminal.Dispose();
        terminal.Dispose();
        using var timeout = new CancellationTokenSource(Limit);
        await jobProcess.WaitForExitAsync(timeout.Token);
        await nestedProcess.WaitForExitAsync(timeout.Token);
        await transcript.Ended.WaitAsync(Limit);

        Assert.AreNotEqual(terminal.ProcessId, nested);
        Assert.AreEqual(137, await terminal.Exited.WaitAsync(Limit), "The shell should have been killed (128 + SIGKILL).");
        Assert.IsFalse(IsRunning(terminal.ProcessId), "The shell outlived its terminal.");
        Assert.IsFalse(IsRunning(job), "A background job outlived its terminal.");
        Assert.IsFalse(IsRunning(nested), "A nested shell outlived its terminal.");
        Assert.AreEqual(ErrorCodes.InvalidState, terminal.Write("x"u8).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidState, terminal.Resize(TerminalSize.Default).Error!.Code);
        Assert.AreEqual(0, terminal.Read(new byte[16]));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Dispose_WithUnreadOutputPending_StillReapsTheChild()
    {
        // `yes` keeps the terminal's output queue full and nothing reads it after the first chunk. An exiting
        // session leader drains its controlling terminal, so dispose must release the terminal for the exit to finish.
        var started = PseudoTerminal.Start(ProcessSpec.Create("/usr/bin/yes", "pending-output"), TerminalSize.Default);
        Assert.IsTrue(started.IsSuccess, started.Error?.ToString());
        var terminal = started.Value;
        var first = terminal.Read(new byte[64]);

        terminal.Dispose();

        Assert.IsGreaterThan(0, first);
        Assert.IsTrue(terminal.Exited.IsCompleted, "The child was still exiting when dispose returned.");
        Assert.IsFalse(IsRunning(terminal.ProcessId), "The child outlived its terminal.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_WorkingDirectoryAndEnvironment_ReachTheShell()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("work dir");
        using var terminal = StartShell(temp, workingDirectory: temp.PathOf("work dir"), extra: new() { ["GERRIS_PTY_VALUE"] = "värde ✓" });
        var transcript = new TerminalTranscript(terminal);

        var prompt = await transcript.WaitForAsync(Prompt);
        transcript.Type("echo \"cwd=$(basename \"$(pwd -P)\") value=$GERRIS_PTY_VALUE term=$TERM\"\n");

        await transcript.WaitForAsync("cwd=work dir value=värde ✓ term=dumb", prompt);
    }

    [TestMethod]
    public void Start_MissingExecutableDirectoryOrInvalidSize_FailsWithoutStartingAnything()
    {
        using var temp = TempWorkspace.Create();

        var missingProgram = PseudoTerminal.Start(ProcessSpec.Create("gerris-missing-shell-xyz"), TerminalSize.Default);
        var missingDirectory = PseudoTerminal.Start(new ProcessSpec("/bin/sh", [], temp.PathOf("absent")), TerminalSize.Default);
        var invalidSize = PseudoTerminal.Start(ProcessSpec.Create("/bin/sh"), new TerminalSize(80, 0));

        Assert.AreEqual(ErrorCodes.NotFound, missingProgram.Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, missingDirectory.Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, invalidSize.Error!.Code);
    }

    [TestMethod]
    [DataRow(null, "/bin/zsh")]
    [DataRow("", "/bin/zsh")]
    [DataRow("fish", "/bin/zsh")]
    [DataRow("/opt/absent/fish", "/bin/zsh")]
    [DataRow("/opt/present/fish", "/opt/present/fish")]
    public void UnixShell_UsesShellVariableOnlyWhenItNamesAnExistingAbsolutePath(string? variable, string expected)
    {
        var shell = PseudoTerminal.UnixShell(variable, path => path == "/opt/present/fish");

        Assert.AreEqual(expected, shell);
    }

    /// <summary>A hermetic interactive <c>/bin/sh</c>: fixed prompt, no startup files, home and history inside the temp workspace.</summary>
    private static IPseudoTerminal StartShell(
        TempWorkspace temp, TerminalSize? size = null, string? workingDirectory = null, Dictionary<string, string?>? extra = null)
    {
        var environment = new Dictionary<string, string?>
        {
            ["PS1"] = Prompt,
            ["TERM"] = "dumb",
            ["HOME"] = temp.Root,
            ["HISTFILE"] = temp.PathOf("history"),
            ["ENV"] = null,
            ["TERM_PROGRAM"] = null,
        };
        foreach (var (name, value) in extra ?? [])
        {
            environment[name] = value;
        }

        var started = PseudoTerminal.Start(new ProcessSpec("/bin/sh", [], workingDirectory ?? temp.Root, environment), size ?? TerminalSize.Default);
        Assert.IsTrue(started.IsSuccess, started.Error?.ToString());
        return started.Value;
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
