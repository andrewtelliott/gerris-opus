using Avalonia.Controls;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Debugging;
using Gerris.Engine;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// The run-control buttons. Each button invokes its <see cref="DebugCommands"/> command, the same one MCP calls, and
/// is enabled only where the active session's state allows that action.
/// </summary>
internal sealed class DebugToolbar : StackPanel
{
    private readonly GerrisEngine _engine;
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly List<(Button Button, DebugAction Action)> _buttons = [];
    private readonly TextBlock _message = new();
    private DebugSession? _watched;

    /// <summary>Creates the toolbar and follows the engine's debug sessions until <see cref="Detach"/>.</summary>
    public DebugToolbar(GerrisEngine engine)
    {
        _engine = engine;
        Orientation = Avalonia.Layout.Orientation.Horizontal;
        Spacing = 4;
        Margin = new(4);

        foreach (var action in Enum.GetValues<DebugAction>())
        {
            var button = new Button { Content = Label(action) };
            button.Click += (_, _) => _ = InvokeAsync(action);
            _buttons.Add((button, action));
            Children.Add(button);
        }

        Children.Add(_message);
        _engine.Debugging.Changed += OnDebugChanged;
        Watch();
        Refresh();
    }

    /// <summary>The run-control actions, in toolbar order.</summary>
    internal enum DebugAction
    {
        Continue,
        Pause,
        StepOver,
        StepIn,
        StepOut,
        Restart,
        Stop,
    }

    /// <summary>
    /// Whether <paramref name="action"/> is valid now. With no session (<c>null</c>) and after the session has
    /// terminated nothing is valid. The stepping, continue and pause rules are the session state machine's; restart
    /// needs a live session that is running or stopped; stop is valid for any live session.
    /// </summary>
    internal static bool IsEnabled(DebugSessionState? state, DebugAction action)
    {
        if (state is null or DebugSessionState.Terminated)
        {
            return false;
        }

        return action switch
        {
            DebugAction.Continue => DebugSessionStateMachine.Allows(state.Value, "continue"),
            DebugAction.Pause => DebugSessionStateMachine.Allows(state.Value, "pause"),
            DebugAction.StepOver => DebugSessionStateMachine.Allows(state.Value, "next"),
            DebugAction.StepIn => DebugSessionStateMachine.Allows(state.Value, "stepIn"),
            DebugAction.StepOut => DebugSessionStateMachine.Allows(state.Value, "stepOut"),
            DebugAction.Restart => state is DebugSessionState.Running or DebugSessionState.Stopped,
            DebugAction.Stop => true,
            _ => false,
        };
    }

    /// <summary>Stops following the engine's sessions. The shell calls this when it closes.</summary>
    public void Detach()
    {
        _engine.Debugging.Changed -= OnDebugChanged;
        if (_watched is not null)
        {
            _watched.StateChanged -= OnStateChanged;
            _watched = null;
        }
    }

    private static string Label(DebugAction action) => action switch
    {
        DebugAction.Continue => "Continue",
        DebugAction.Pause => "Pause",
        DebugAction.StepOver => "Step Over",
        DebugAction.StepIn => "Step Into",
        DebugAction.StepOut => "Step Out",
        DebugAction.Restart => "Restart",
        DebugAction.Stop => "Stop",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static string CommandId(DebugAction action) => action switch
    {
        DebugAction.Continue => DebugCommands.Continue,
        DebugAction.Pause => DebugCommands.Pause,
        DebugAction.StepOver => DebugCommands.StepOver,
        DebugAction.StepIn => DebugCommands.StepIn,
        DebugAction.StepOut => DebugCommands.StepOut,
        DebugAction.Restart => DebugCommands.Restart,
        DebugAction.Stop => DebugCommands.Stop,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private async Task InvokeAsync(DebugAction action)
    {
        var result = await _engine.Commands.InvokeAsync(CommandId(action), null, CommandContext.Desktop, CancellationToken.None);
        _message.Text = result.IsSuccess ? string.Empty : result.Error.Message;
    }

    // Session events arrive on the adapter's read loop, so every change is handed to the UI thread first.
    private void OnDebugChanged() => _dispatcher.Post(() =>
    {
        Watch();
        Refresh();
    });

    private void OnStateChanged(DebugSessionStateChange _) => _dispatcher.Post(Refresh);

    private void Watch()
    {
        var session = _engine.Debugging.Active?.Session;
        if (ReferenceEquals(session, _watched))
        {
            return;
        }

        if (_watched is not null)
        {
            _watched.StateChanged -= OnStateChanged;
        }

        _watched = session;
        if (session is not null)
        {
            session.StateChanged += OnStateChanged;
        }
    }

    private void Refresh()
    {
        var state = _engine.Debugging.Active?.Session.State;
        foreach (var (button, action) in _buttons)
        {
            button.IsEnabled = IsEnabled(state, action);
        }
    }
}
