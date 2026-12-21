using Avalonia;
using Avalonia.Controls;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Desktop.Debugging;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-184: the debug toolbar enables only the actions valid for the session state, and its buttons invoke the
/// <see cref="DebugCommands"/> that MCP invokes.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class DebugToolbarTests
{
    private static readonly string[] CommandIds =
    [
        DebugCommands.Continue,
        DebugCommands.Pause,
        DebugCommands.StepOver,
        DebugCommands.StepIn,
        DebugCommands.StepOut,
        DebugCommands.Restart,
        DebugCommands.Stop,
    ];

    [TestMethod]
    public void IsEnabled_NoSession_NothingEnabled()
    {
        foreach (var action in Enum.GetValues<DebugToolbar.DebugAction>())
        {
            Assert.IsFalse(DebugToolbar.CanRun(null, action), action.ToString());
        }
    }

    [TestMethod]
    public void IsEnabled_Terminated_NothingEnabled()
    {
        foreach (var action in Enum.GetValues<DebugToolbar.DebugAction>())
        {
            Assert.IsFalse(DebugToolbar.CanRun(DebugSessionState.Terminated, action), action.ToString());
        }
    }

    [TestMethod]
    public void IsEnabled_Starting_OnlyStopEnabled()
    {
        foreach (var action in Enum.GetValues<DebugToolbar.DebugAction>())
        {
            Assert.AreEqual(action == DebugToolbar.DebugAction.Stop, DebugToolbar.CanRun(DebugSessionState.Starting, action), action.ToString());
        }
    }

    [TestMethod]
    public void IsEnabled_Running_OnlyPauseRestartAndStopEnabled()
    {
        foreach (var action in Enum.GetValues<DebugToolbar.DebugAction>())
        {
            var expected = action is DebugToolbar.DebugAction.Pause or DebugToolbar.DebugAction.Restart or DebugToolbar.DebugAction.Stop;
            Assert.AreEqual(expected, DebugToolbar.CanRun(DebugSessionState.Running, action), action.ToString());
        }
    }

    [TestMethod]
    public void IsEnabled_Stopped_ContinueSteppingRestartAndStopEnabled()
    {
        foreach (var action in Enum.GetValues<DebugToolbar.DebugAction>())
        {
            var expected = action is not DebugToolbar.DebugAction.Pause;
            Assert.AreEqual(expected, DebugToolbar.CanRun(DebugSessionState.Stopped, action), action.ToString());
        }
    }

    [TestMethod]
    public void Toolbar_NoSession_EveryButtonDisabled()
    {
        using var temp = TempWorkspace.Create();
        WithShell(temp, (shell, _) =>
        {
            var buttons = shell.Toolbar.Children.OfType<Button>().Where(button => button.IsVisible).ToList();

            Assert.IsTrue(buttons.Count > 0);
            Assert.IsTrue(buttons.All(button => !button.IsEnabled));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void DebugCommands_Registered_AreMcpVisible()
    {
        using var temp = TempWorkspace.Create();
        WithShell(temp, (_, engine) =>
        {
            foreach (var id in CommandIds)
            {
                var descriptor = engine.Commands.Find(id);

                Assert.IsNotNull(descriptor, id);
                Assert.IsFalse(descriptor.UiOnly, id);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void DebugCommands_NoActiveSession_EachFailsWithInvalidState()
    {
        using var temp = TempWorkspace.Create();
        WithShell(temp, async (_, engine) =>
        {
            foreach (var id in CommandIds)
            {
                var result = await engine.Commands.InvokeAsync(id, null, CommandContext.Desktop, CancellationToken.None);

                Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code, id);
            }
        });
    }

    /// <summary>Runs <paramref name="body"/> on the UI thread with the main window shown over a workspace on <paramref name="temp"/>.</summary>
    private static void WithShell(TempWorkspace temp, Func<ShellWindow, GerrisEngine, Task> body) =>
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            engine.Workspaces.Open(temp.Root, watch: false);
            await body(shell, engine);
            shell.Close();
        });
}
