using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Gerris.Debugging;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// The debug toolbar on the real path: a user language definition in the data directory declares the adapter (the fake
/// process in its <c>dap:</c> mode), no adapter seam is injected, and Start and Stop are the toolbar buttons.
/// </summary>
[TestClass]
public sealed class DebugAdapterRealProcessTests
{
    [TestMethod]
    public void Toolbar_UserAdapter_StartBreakpointStopEndsTheAdapterProcess()
    {
        using var temp = TempWorkspace.Create();
        WriteUserAdapterAndProject(temp);
        UiSession.RunAsync(async () =>
        {
            using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: temp.PathOf("data")));
            engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
            Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            Assert.IsTrue(engine.Breakpoints!.Add(temp.PathOf("proj/main.demo"), 2).IsSuccess);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);

            Click(ButtonLabelled(shell, "Start"));
            await shell.Toolbar.Starting;
            var session = engine.Debugging.Active!.Session;
            var stop = (await session.WaitForStopAsync(0, TimeSpan.FromSeconds(30))).Value;
            ShellTesting.Settle(shell);

            Assert.AreEqual("breakpoint", stop.Reason);
            Assert.IsTrue(session.Breakpoints.Single().Verified);
            var pid = PidOf(session);
            Assert.IsTrue(IsAlive(pid), "The adapter process must run while the session is stopped.");

            Click(ButtonLabelled(shell, "Stop"));
            await WaitUntilNoSessionAsync(engine.Debugging);

            Assert.IsFalse(IsAlive(pid), "Stop on the toolbar must end the adapter process.");
            shell.Close();
        });
    }

    /// <summary>A user adapter in the data directory, and a project whose <c>.gerris/debug.json</c> launches it.</summary>
    private static void WriteUserAdapterAndProject(TempWorkspace temp)
    {
        temp.WriteText("data/languages/demo.json", $$"""
            {
              "id": "demo",
              "name": "Demo",
              "extensions": [".demo"],
              "debugAdapter": { "type": "demo-dap", "command": "{{FakeProcess.ExecutablePath.Replace("\\", "\\\\")}}", "args": ["dap:demo-output"] }
            }
            """);
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"demo-dap\",\"request\":\"launch\"}]}");
        temp.WriteText("proj/main.demo", "first\nsecond\nthird\n");
    }

    private static Button ButtonLabelled(ShellWindow shell, string label) =>
        shell.Toolbar.Children.OfType<Button>().Single(button => button.Content as string == label);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>The adapter reports its own pid as console output at launch.</summary>
    private static int PidOf(DebugSession session)
    {
        var text = string.Concat(session.Output.Read(0, 100, 1 << 20).Value.Entries.Select(entry => entry.Text));
        return int.Parse(Regex.Match(text, @"pid:(\d+)", RegexOptions.CultureInvariant).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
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

    /// <summary>Waits for the manager's change signal until no session is left; checks first, so no change is missed.</summary>
    private static async Task WaitUntilNoSessionAsync(DebugSessionManager manager)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed()
        {
            if (manager.List().Count == 0)
            {
                signal.TrySetResult();
            }
        }

        manager.Changed += Changed;
        try
        {
            Changed();
            await signal.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            manager.Changed -= Changed;
        }
    }
}
