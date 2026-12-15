using System.Diagnostics;
using Gerris.Headless;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Gerris.Tools.Terminals;

namespace Gerris.Architecture.Tests;

/// <summary>G-200: the engine owns one terminal service; it starts nothing by itself and its shutdown leaves no shell behind.</summary>
[TestClass]
public sealed class EngineTerminalTests
{
    [TestMethod]
    public void Create_NewEngine_HasNoTerminalSessions()
    {
        using var engine = HeadlessHost.CreateEngine();

        Assert.IsEmpty(engine.Terminals.List());
        Assert.IsNull(engine.Terminals.Selected);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX)]
    public async Task Dispose_EngineWithRunningTerminal_EndsItsShell()
    {
        using var temp = TempWorkspace.Create();
        var engine = HeadlessHost.CreateEngine();
        var environment = new Dictionary<string, string?> { ["HOME"] = temp.Root, ["HISTFILE"] = temp.PathOf("history"), ["ENV"] = null };
        var session = engine.Terminals.Create(new TerminalStartOptions(new ProcessSpec("/bin/sh", [], temp.Root, environment))).Value;
        using var shell = Process.GetProcessById(session.ProcessId);

        engine.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await shell.WaitForExitAsync(timeout.Token);

        Assert.AreEqual(TerminalState.Closed, session.State);
        Assert.IsEmpty(engine.Terminals.List());
    }
}
