using System.Diagnostics;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;
using Gerris.TestKit;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Tests.Terminals;

/// <summary>G-200: sessions are created on request only, listed, selected, and isolated from each other.</summary>
[TestClass]
public sealed class TerminalServiceTests
{
    [TestMethod]
    public void Create_NotRequested_LaunchesNoShell()
    {
        var launcher = new FakeLauncher();
        using var service = new TerminalService(launcher.Start);

        var idleList = service.List();
        var idleSelection = service.Selected;
        var launchesWhileIdle = launcher.Terminals.Count;
        var first = service.Create();
        var second = service.Create();

        Assert.IsEmpty(idleList);
        Assert.IsNull(idleSelection);
        Assert.AreEqual(0, launchesWhileIdle);
        Assert.IsTrue(first.IsSuccess);
        Assert.IsTrue(second.IsSuccess);
        Assert.HasCount(2, launcher.Terminals);
    }

    [TestMethod]
    public void Create_NotSelected_KeepsTheCurrentSelection()
    {
        var launcher = new FakeLauncher();
        using var service = new TerminalService(launcher.Start);
        var current = service.Create().Value;

        var added = service.Create(select: false);

        Assert.IsTrue(added.IsSuccess);
        Assert.AreSame(current, service.Selected);
        Assert.HasCount(2, service.List());
        Assert.IsFalse(service.List().Single(info => info.Id == added.Value.Id).Selected);
    }

    [TestMethod]
    public void Create_NotSelectedWithNothingSelected_LeavesNothingSelected()
    {
        var launcher = new FakeLauncher();
        using var service = new TerminalService(launcher.Start);

        var added = service.Create(select: false);

        Assert.IsTrue(added.IsSuccess);
        Assert.IsNull(service.Selected);
        Assert.IsFalse(service.List().Single().Selected);
    }

    [TestMethod]
    public async Task Create_TwoSessions_HaveDistinctIdsAndIsolatedInputAndOutput()
    {
        var launcher = new FakeLauncher();
        using var service = new TerminalService(launcher.Start);
        var first = service.Create().Value;
        var second = service.Create().Value;

        first.Write("to-first\n");
        second.Write("to-second\n");
        launcher.Terminals[0].Emit("from-first\r\n");
        launcher.Terminals[1].Emit("from-second\r\n");
        await TerminalWait.UntilAsync(first, () => first.Scrollback.Latest == 1);
        await TerminalWait.UntilAsync(second, () => second.Scrollback.Latest == 1);
        var firstOutput = TerminalScrollbackTests.ReadAll(first.Scrollback).Lines.Select(l => l.Text).ToArray();
        var secondOutput = TerminalScrollbackTests.ReadAll(second.Scrollback).Lines.Select(l => l.Text).ToArray();
        service.Close(first.Id);
        var afterClose = second.Write("still-here\n");
        var third = service.Create().Value;

        Assert.AreEqual("term-1", first.Id);
        Assert.AreEqual("term-2", second.Id);
        Assert.AreEqual("term-3", third.Id, "Ids are never reused.");
        Assert.AreEqual("to-first\n", launcher.Terminals[0].Input);
        Assert.AreEqual("to-second\nstill-here\n", launcher.Terminals[1].Input);
        CollectionAssert.AreEqual(new[] { "from-first" }, firstOutput);
        CollectionAssert.AreEqual(new[] { "from-second" }, secondOutput);
        Assert.IsTrue(afterClose.IsSuccess);
        Assert.IsTrue(launcher.Terminals[0].Disposed);
        Assert.IsFalse(launcher.Terminals[1].Disposed);
        Assert.AreEqual("from-first", first.Screen.Lines()[0]);
        Assert.AreEqual("from-second", second.Screen.Lines()[0]);
    }

    [TestMethod]
    public void List_AfterCreateSelectAndClose_ReflectsSessionsAndSelection()
    {
        var launcher = new FakeLauncher();
        using var service = new TerminalService(launcher.Start);
        var changes = 0;
        service.Changed += () => Interlocked.Increment(ref changes);

        var first = service.Create(new TerminalStartOptions(Title: "build", Size: new TerminalSize(100, 30))).Value;
        var second = service.Create().Value;
        var selectedAfterCreate = service.Selected;
        var selectFirst = service.Select(first.Id);
        var listed = service.List();
        var missing = service.Select("term-99");
        var selectedAfterMissing = service.Selected;
        service.Close(first.Id);
        var selectedAfterClose = service.Selected;
        var listedAfterClose = service.List();
        var closeAgain = service.Close(first.Id);
        second.Close();
        var selectedWhenEmpty = service.Selected;

        Assert.AreSame(second, selectedAfterCreate, "A new terminal becomes the selected one.");
        Assert.IsTrue(selectFirst.IsSuccess);
        CollectionAssert.AreEqual(
            new[]
            {
                new TerminalInfo("term-1", "build", launcher.Terminals[0].ProcessId, new TerminalSize(100, 30), TerminalState.Running, null, Selected: true),
                new TerminalInfo("term-2", DefaultShellName, launcher.Terminals[1].ProcessId, TerminalSize.Default, TerminalState.Running, null, Selected: false),
            },
            listed.ToArray());
        Assert.AreEqual(ErrorCodes.NotFound, missing.Error!.Code);
        Assert.AreSame(first, selectedAfterMissing);
        Assert.AreSame(second, selectedAfterClose, "Closing the selected terminal selects the newest remaining one.");
        CollectionAssert.AreEqual(new[] { "term-2" }, listedAfterClose.Select(info => info.Id).ToArray());
        Assert.AreEqual(ErrorCodes.NotFound, closeAgain.Error!.Code);
        Assert.IsNull(selectedWhenEmpty, "A session closed directly also leaves the list.");
        Assert.IsEmpty(service.List());
        Assert.IsGreaterThan(4, changes);
    }

    [TestMethod]
    public void Create_Defaults_UseUserShellWorkspaceDirectoryAndEmulatorTerminalType()
    {
        using var temp = TempWorkspace.Create();
        var launcher = new FakeLauncher();
        using var service = new TerminalService(launcher.Start, defaultWorkingDirectory: () => temp.Root);
        var custom = new ProcessSpec("/opt/tools/fish", ["-i"], Environment: new Dictionary<string, string?> { ["TERM"] = "vt100", ["EXTRA"] = "1" });

        service.Create();
        service.Create(new TerminalStartOptions(custom, WorkingDirectory: temp.PathOf("sub")));
        var byDefault = launcher.Specs[0];
        var explicitly = launcher.Specs[1];

        Assert.AreEqual(PseudoTerminal.DefaultShell().Executable, byDefault.Executable);
        Assert.AreEqual(temp.Root, byDefault.WorkingDirectory);
        Assert.AreEqual("xterm-256color", byDefault.Environment!["TERM"]);
        Assert.AreEqual("truecolor", byDefault.Environment["COLORTERM"]);
        Assert.AreEqual("/opt/tools/fish", explicitly.Executable);
        CollectionAssert.AreEqual(new[] { "-i" }, explicitly.Arguments.ToArray());
        Assert.AreEqual(temp.PathOf("sub"), explicitly.WorkingDirectory);
        Assert.AreEqual("vt100", explicitly.Environment!["TERM"], "A caller's TERM wins over the default.");
        Assert.AreEqual("1", explicitly.Environment["EXTRA"]);
        Assert.AreEqual("fish", service.List()[1].Title);
    }

    [TestMethod]
    public void Create_LaunchFailsInvalidSizeOrOverLimit_ReturnsErrorAndAddsNoSession()
    {
        var failing = new TerminalService((_, _) => OperationResult<IPseudoTerminal>.Failure(ErrorCodes.NotFound, "no shell"));
        var launcher = new FakeLauncher();
        using var service = new TerminalService(launcher.Start);

        var launchFailure = failing.Create();
        var invalidSize = service.Create(new TerminalStartOptions(Size: new TerminalSize(0, 24)));
        var launchesAfterInvalid = launcher.Terminals.Count;
        for (var i = 0; i < TerminalService.MaxSessions; i++)
        {
            Assert.IsTrue(service.Create().IsSuccess);
        }

        var overLimit = service.Create();
        service.Close("term-1");
        var afterClosingOne = service.Create();

        Assert.AreEqual(ErrorCodes.NotFound, launchFailure.Error!.Code);
        Assert.IsEmpty(failing.List());
        Assert.AreEqual(ErrorCodes.InvalidArgument, invalidSize.Error!.Code);
        Assert.AreEqual(0, launchesAfterInvalid);
        Assert.AreEqual(ErrorCodes.LimitExceeded, overLimit.Error!.Code);
        Assert.HasCount(TerminalService.MaxSessions + 1, launcher.Terminals);
        Assert.IsTrue(afterClosingOne.IsSuccess);
        failing.Dispose();
    }

    [TestMethod]
    public void Dispose_OpenSessions_AreAllClosedAndCreateIsRejectedAfterwards()
    {
        var launcher = new FakeLauncher();
        var service = new TerminalService(launcher.Start);
        var first = service.Create().Value;
        var second = service.Create().Value;

        service.Dispose();
        service.Dispose();
        var late = service.Create();

        Assert.AreEqual(TerminalState.Closed, first.State);
        Assert.AreEqual(TerminalState.Closed, second.State);
        Assert.IsTrue(launcher.Terminals.All(terminal => terminal.Disposed));
        Assert.IsEmpty(service.List());
        Assert.IsNull(service.Selected);
        Assert.AreEqual(ErrorCodes.InvalidState, late.Error!.Code);
        Assert.HasCount(2, launcher.Terminals);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX)]
    public async Task Create_TwoRealShells_AreIsolatedAndNoneOutlivesTheService()
    {
        using var temp = TempWorkspace.Create();
        var service = new TerminalService(defaultWorkingDirectory: () => temp.Root);
        var first = service.Create(HermeticShell(temp)).Value;
        var second = service.Create(HermeticShell(temp)).Value;

        await TerminalWait.UntilAsync(first, () => ScreenText(first).Contains(ScreenPrompt, StringComparison.Ordinal));
        await TerminalWait.UntilAsync(second, () => ScreenText(second).Contains(ScreenPrompt, StringComparison.Ordinal));
        first.Write("WHO=first; echo \"I am $WHO in $(basename \"$(pwd -P)\") on $TERM\"\n");
        second.Write("echo \"I am ${WHO:-second} pid $$\"\n");
        var directory = Path.GetFileName(temp.Root);
        await TerminalWait.UntilAsync(first, () => ScreenText(first).Contains($"I am first in {directory} on xterm-256color", StringComparison.Ordinal));
        await TerminalWait.UntilAsync(second, () => ScreenText(second).Contains($"I am second pid {second.ProcessId}", StringComparison.Ordinal));
        var firstScreen = ScreenText(first);
        var secondScreen = ScreenText(second);
        using var firstShell = Process.GetProcessById(first.ProcessId);
        using var secondShell = Process.GetProcessById(second.ProcessId);

        service.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await firstShell.WaitForExitAsync(timeout.Token);
        await secondShell.WaitForExitAsync(timeout.Token);

        Assert.AreNotEqual(first.ProcessId, second.ProcessId);
        Assert.IsFalse(firstScreen.Contains("I am second", StringComparison.Ordinal), "The second shell's output leaked into the first.");
        Assert.IsFalse(secondScreen.Contains("I am first", StringComparison.Ordinal), "The first shell's variable or output leaked into the second.");
        Assert.AreEqual(TerminalState.Closed, first.State);
        Assert.AreEqual(TerminalState.Closed, second.State);
    }

    internal const string Prompt = "gerris-term$ ";

    /// <summary>The prompt as it appears on screen: <c>Screen.Lines()</c> trims trailing blanks, so the space in <see cref="Prompt"/> never shows.</summary>
    internal const string ScreenPrompt = "gerris-term$";

    private static string DefaultShellName => Path.GetFileNameWithoutExtension(PseudoTerminal.DefaultShell().Executable);

    /// <summary>An interactive <c>/bin/sh</c> with a fixed prompt, no startup files, and home and history inside the temp workspace.</summary>
    /// <remarks>200 columns keep every line the tests look for on one screen row.</remarks>
    internal static TerminalStartOptions HermeticShell(TempWorkspace temp) => new(
        new ProcessSpec(
            "/bin/sh",
            [],
            Environment: new Dictionary<string, string?>
            {
                ["PS1"] = Prompt,
                ["HOME"] = temp.Root,
                ["HISTFILE"] = temp.PathOf("history"),
                ["ENV"] = null,
                ["TERM_PROGRAM"] = null,
            }),
        new TerminalSize(200, 50));

    internal static string ScreenText(TerminalSession session) => string.Join('\n', session.Screen.Lines());

    /// <summary>The pseudo-terminal boundary as a fake: records what was asked for and hands out scriptable terminals.</summary>
    internal sealed class FakeLauncher
    {
        private readonly Lock _gate = new();
        private readonly List<FakePseudoTerminal> _terminals = [];
        private readonly List<ProcessSpec> _specs = [];

        public IReadOnlyList<FakePseudoTerminal> Terminals
        {
            get
            {
                lock (_gate)
                {
                    return [.. _terminals];
                }
            }
        }

        public IReadOnlyList<ProcessSpec> Specs
        {
            get
            {
                lock (_gate)
                {
                    return [.. _specs];
                }
            }
        }

        public OperationResult<IPseudoTerminal> Start(ProcessSpec spec, TerminalSize size)
        {
            lock (_gate)
            {
                var terminal = new FakePseudoTerminal(processId: 5000 + _terminals.Count);
                _terminals.Add(terminal);
                _specs.Add(spec);
                return OperationResult.Success<IPseudoTerminal>(terminal);
            }
        }
    }
}
