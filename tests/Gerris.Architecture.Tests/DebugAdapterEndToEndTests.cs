using System.Diagnostics;
using System.Text.RegularExpressions;
using Gerris.Core.Results;
using Gerris.Core.Documents;
using Gerris.Debugging;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// Real-process debug path with no test seam: a user language definition declares the adapter (the fake process in
/// its <c>dap:</c> mode), the workspace's <c>.gerris/debug.json</c> launches it through <see cref="GerrisEngine"/>,
/// and the adapter's process must be gone once its session ends, whatever ends it.
/// </summary>
[TestClass]
public sealed class DebugAdapterEndToEndTests
{
    private const string Label = "demo-output";
    private static readonly Regex PidLine = new(@"pid:(\d+)", RegexOptions.CultureInvariant);

    [TestMethod]
    public async Task Launch_UserDefinedAdapter_BreakpointStopVariableOutputAndExitEndToEnd()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var engine = Create(temp);
        var session = await StartAtBreakpointAsync(engine, temp, cts.Token);
        var stop = (await session.Session.WaitForStopAsync(0, TimeSpan.FromSeconds(30), cts.Token)).Value;
        Assert.AreEqual("breakpoint", stop.Reason);
        Assert.IsTrue(session.Session.Breakpoints.Single().Verified);
        var pid = ProcessIdOf(session.Session);
        Assert.IsTrue(IsAlive(pid), "The adapter process must be running while its session is stopped.");

        var scopes = (await session.Session.ScopesAsync(new StackFrameHandle(stop.ThreadId ?? 1, 0, stop.StopGeneration), cts.Token)).Value;
        var handle = new VariablesHandle(scopes.Single().VariablesReference, stop.StopGeneration);
        Assert.IsTrue((await session.Session.SetVariableAsync(handle, "counter", "7", cts.Token)).IsSuccess);
        var variables = (await session.Session.GetVariablesAsync(handle, cancellationToken: cts.Token)).Value;
        Assert.AreEqual("7", variables.Variables.Single(variable => variable.Name == "counter").Value);

        Assert.IsTrue((await session.Session.ContinueAsync(cancellationToken: cts.Token)).IsSuccess);
        await WaitUntilAsync(engine.Debugging, () => engine.Debugging.List().Count == 0, cts.Token);
        var output = session.Session.Output.Read(0, 100, 1 << 20).Value.Entries.Select(entry => entry.Text).ToList();
        CollectionAssert.Contains(output, Label + "\n");
        Assert.IsFalse(IsAlive(pid), "The adapter process must be gone once its session has terminated.");
    }

    [TestMethod]
    public async Task CloseWorkspace_SessionRunning_AdapterProcessGone()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var engine = Create(temp);
        var session = await StartAtBreakpointAsync(engine, temp, cts.Token);
        await session.Session.WaitForStopAsync(0, TimeSpan.FromSeconds(30), cts.Token);
        var pid = ProcessIdOf(session.Session);
        Assert.IsTrue(IsAlive(pid));

        engine.Workspaces.Close(DirtyClosePolicy.Discard);

        Assert.AreEqual(0, engine.Debugging.List().Count);
        Assert.IsFalse(IsAlive(pid), "Closing the workspace must end its adapter process.");
    }

    [TestMethod]
    public async Task HostExit_SessionRunning_AdapterProcessGone()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var engine = Create(temp);
        var session = await StartAtBreakpointAsync(engine, temp, cts.Token);
        await session.Session.WaitForStopAsync(0, TimeSpan.FromSeconds(30), cts.Token);
        var pid = ProcessIdOf(session.Session);
        Assert.IsTrue(IsAlive(pid));

        engine.Dispose();

        Assert.IsFalse(IsAlive(pid), "Disposing the engine (the host exiting) must end its adapter process.");
    }

    /// <summary>Defines the adapter in the data directory, opens and trusts a workspace with a launch configuration and a breakpoint, and starts it.</summary>
    private static GerrisEngine Create(TempWorkspace temp)
    {
        temp.WriteText("data/languages/demo.json", $$"""
            {
              "id": "demo",
              "name": "Demo",
              "extensions": [".demo"],
              "debugAdapter": { "type": "demo-dap", "command": "{{FakeProcess.ExecutablePath.Replace("\\", "\\\\")}}", "args": ["dap:{{Label}}"] }
            }
            """);
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"demo-dap\",\"request\":\"launch\"}]}");
        temp.WriteText("proj/main.demo", "first\nsecond\nthird\n");
        return GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
    }

    private static async Task<ManagedDebugSession> StartAtBreakpointAsync(GerrisEngine engine, TempWorkspace temp, CancellationToken cancellationToken)
    {
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value;
        engine.Trust!.Grant(workspace.Root);
        Assert.IsTrue(engine.Breakpoints!.Add(temp.PathOf("proj/main.demo"), 2).IsSuccess);
        var configuration = engine.DebugConfigurations.Current.Entries.Single(entry => entry.Name == "run").Configuration!;
        var started = await engine.Debugging.StartAsync(configuration, engine.Breakpoints!, cancellationToken);
        Assert.IsTrue(started.IsSuccess, started.Error?.Message);
        return started.Value;
    }

    /// <summary>The adapter reports its own pid as console output at launch.</summary>
    private static int ProcessIdOf(DebugSession session)
    {
        var text = string.Concat(session.Output.Read(0, 100, 1 << 20).Value.Entries.Select(entry => entry.Text));
        return int.Parse(PidLine.Match(text).Groups[1].Value);
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Waits for the manager's change signal until <paramref name="condition"/> holds; checks first, so no change is missed.</summary>
    private static async Task WaitUntilAsync(DebugSessionManager manager, Func<bool> condition, CancellationToken cancellationToken)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed()
        {
            if (condition())
            {
                signal.TrySetResult();
            }
        }

        manager.Changed += Changed;
        try
        {
            Changed();
            await signal.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            manager.Changed -= Changed;
        }
    }
}
