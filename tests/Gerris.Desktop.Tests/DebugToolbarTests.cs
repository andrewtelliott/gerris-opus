using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Interactivity;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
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
    public void Toolbar_NoSession_ShowsOnlyStartAndTheConfiguration()
    {
        using var temp = TempWorkspace.Create();
        WithShell(temp, (shell, _) =>
        {
            var visibleButtons = shell.Toolbar.Children.OfType<Button>().Where(button => button.IsVisible).ToList();

            Assert.AreEqual("Start", Assert.ContainsSingle(visibleButtons).Content);
            Assert.IsTrue(shell.Toolbar.Children.OfType<ComboBox>().Single().IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Toolbar_NoConfiguration_MessageTrimsWithEllipsisAndShowsFullTextAsTip()
    {
        using var temp = TempWorkspace.Create();
        WithShell(temp, (shell, _) =>
        {
            var message = shell.Toolbar.Children.OfType<TextBlock>().Single();

            Assert.AreEqual(TextTrimming.CharacterEllipsis, message.TextTrimming);
            Assert.AreEqual(message.Text, ToolTip.GetTip(message));
            Assert.IsFalse(string.IsNullOrEmpty(message.Text));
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

    [TestMethod]
    public void StartButton_AdapterNotConfigured_ShowsAnErrorAndStartsNothing()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText(DebugTestHarness.LaunchConfigurationFile, DebugTestHarness.LaunchConfigurations);
        DebugTestHarness.WithLiveShell(temp, new FakeDebugAdapter(), adapterConfigured: false, trusted: true, async (shell, engine) =>
        {
            var start = ButtonLabelled(shell, "Start");
            Assert.IsTrue(start.IsEnabled, "the first configuration is selected without opening the list");
            Click(start);
            await shell.Toolbar.Starting;

            Assert.IsFalse(string.IsNullOrEmpty(Message(shell)));
            Assert.IsNull(engine.Debugging.Active);
        });
    }

    [TestMethod]
    public void TrustButton_UntrustedStart_ShowsAndGrantsTrustAndHidesItself()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText(DebugTestHarness.LaunchConfigurationFile, DebugTestHarness.LaunchConfigurations);
        DebugTestHarness.WithLiveShell(temp, new FakeDebugAdapter(), adapterConfigured: true, trusted: false, async (shell, engine) =>
        {
            Click(ButtonLabelled(shell, "Start"));
            await shell.Toolbar.Starting;
            var trust = ButtonLabelled(shell, "Trust Workspace");
            Assert.IsTrue(trust.IsVisible);

            Click(trust);
            await shell.Toolbar.Trusting;

            Assert.IsFalse(trust.IsVisible);
            Assert.AreEqual("Workspace trusted. Press Start again.", Message(shell));
            Assert.IsTrue(engine.IsTrusted(engine.Workspaces.Current!.Root));
        });
    }

    [TestMethod]
    public void Toolbar_LiveSession_EnablesOnlyTheActionsTheStateAllows()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText(DebugTestHarness.LaunchConfigurationFile, DebugTestHarness.LaunchConfigurations);
        var adapter = new FakeDebugAdapter();
        DebugTestHarness.WithLiveShell(temp, adapter, adapterConfigured: true, trusted: true, async (shell, engine) =>
        {
            using var arguments = JsonDocument.Parse("""{"name":"Launch"}""");
            var starting = engine.Commands.InvokeAsync(DebugCommands.Start, arguments.RootElement, CommandContext.Desktop, CancellationToken.None).AsTask();
            await adapter.PlayEngineStartAsync(starting);
            ShellTesting.Settle(shell);

            Assert.IsTrue(ButtonLabelled(shell, "Pause").IsEnabled);
            AssertActionsFollowState(shell, engine);

            await adapter.StopAsync(engine.Debugging.Active!.Session);
            ShellTesting.Settle(shell);

            Assert.IsTrue(ButtonLabelled(shell, "Continue").IsEnabled);
            AssertActionsFollowState(shell, engine);
        });
    }

    private static Button ButtonLabelled(ShellWindow shell, string label) =>
        shell.Toolbar.Children.OfType<Button>().Single(button => button.Content as string == label);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string Message(ShellWindow shell) => shell.Toolbar.Children.OfType<TextBlock>().Single().Text ?? string.Empty;

    /// <summary>Every run-control button is enabled exactly where <see cref="DebugToolbar.CanRun"/> allows its action now.</summary>
    private static void AssertActionsFollowState(ShellWindow shell, GerrisEngine engine)
    {
        var state = engine.Debugging.Active?.Session.State;
        var actions = Enum.GetValues<DebugToolbar.DebugAction>();
        var buttons = shell.Toolbar.Children.OfType<Button>().Take(actions.Length).ToList();
        Assert.AreEqual(actions.Length, buttons.Count);
        foreach (var (action, button) in actions.Zip(buttons))
        {
            Assert.AreEqual(DebugToolbar.CanRun(state, action), button.IsEnabled, action.ToString());
        }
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
