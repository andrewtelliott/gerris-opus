using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Core.Workspaces;
using Gerris.Debugging;
using Gerris.Desktop.Git;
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
    private readonly TextBlock _message = new() { MaxWidth = 360, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private readonly ComboBox _configurations = new() { MinWidth = 160 };
    private readonly Button _start = new() { Content = "Start", IsEnabled = false };
    private readonly Button _trust = new() { Content = "Trust Workspace", IsVisible = false };
    private DebugSession? _watched;
    private Task _starting = Task.CompletedTask;
    private Task _trusting = Task.CompletedTask;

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

        Avalonia.Automation.AutomationProperties.SetName(_configurations, "Debug configuration");
        _configurations.DropDownOpened += (_, _) => LoadConfigurations();
        _configurations.SelectionChanged += (_, _) => _start.IsEnabled = _configurations.SelectedItem is string;
        _start.Click += (_, _) => _starting = StartSelectedAsync();
        _engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        _trust.Click += (_, _) => _trusting = TrustWorkspaceAsync();
        Children.Add(_configurations);
        Children.Add(_start);
        Children.Add(_trust);
        Children.Add(_message);
        _engine.Debugging.Changed += OnDebugChanged;
        LoadConfigurations();
        Watch();
        Refresh();
    }

    /// <summary>The start the Start button began most recently; completes when that start has finished and shown its result.</summary>
    internal Task Starting => _starting;

    /// <summary>The task of the latest Trust click; completes when the trust command has answered.</summary>
    internal Task Trusting => _trusting;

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
    internal static bool CanRun(DebugSessionState? state, DebugAction action)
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
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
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
        ShowMessage(result.IsSuccess ? string.Empty : result.Error.Message);
    }

    // The workspace's configuration file can change under the toolbar, so the list is rebuilt on each open and on each workspace change.
    private void OnWorkspaceChanged(Workspace? _) => _dispatcher.Post(LoadConfigurations);

    /// <summary>
    /// Lists the named configurations of the open workspace; compounds are not startable here. The previous choice is
    /// kept when it is still listed, otherwise the first one is selected so that Start works without opening the list.
    /// </summary>
    private void LoadConfigurations()
    {
        var names = _engine.DebugConfigurations.Current.Entries
            .Where(entry => entry.Configuration is not null)
            .Select(entry => entry.Name)
            .ToList();
        var previous = _configurations.SelectedItem as string;
        _configurations.ItemsSource = names;
        _configurations.SelectedItem = previous is not null && names.Contains(previous) ? previous : names.FirstOrDefault();
        ShowMessage(names.Count == 0
            ? "No debug configuration: add one to .gerris/debug.json in the workspace."
            : string.Empty);
    }

    /// <summary>Shows a status message trimmed to the toolbar's width; the full text is in the tooltip.</summary>
    private void ShowMessage(string text)
    {
        _message.Text = text;
        ToolTip.SetTip(_message, text.Length == 0 ? null : text);
    }

    private async Task StartSelectedAsync()
    {
        if (_configurations.SelectedItem is not string name)
        {
            return;
        }

        using var arguments = JsonDocument.Parse($$"""{"name":"{{JsonEncodedText.Encode(name)}}"}""");
        var result = await _engine.Commands.InvokeAsync(DebugCommands.Start, arguments.RootElement, CommandContext.Desktop, CancellationToken.None);
        ShowMessage(result.IsSuccess ? string.Empty : result.Error.Message);
        _trust.IsVisible = !result.IsSuccess && result.Error.Details is { } details
            && details.TryGetValue("reason", out var reason) && reason == "workspace_untrusted";
    }

    /// <summary>
    /// Grants trust through the shared <see cref="GitPanel.TrustFolderCommand"/>, the one UI-only trust action, so the
    /// Git panel and this button agree on what trusting means. Not exposed to MCP.
    /// </summary>
    private async Task TrustWorkspaceAsync()
    {
        var result = await _engine.Commands.InvokeAsync(GitPanel.TrustFolderCommand, null, CommandContext.Desktop, CancellationToken.None);
        _trust.IsVisible = !result.IsSuccess;
        ShowMessage(result.IsSuccess ? "Workspace trusted. Press Start again." : result.Error.Message);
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
        var active = _engine.Debugging.Active;
        var state = active?.Session.State;
        foreach (var (button, action) in _buttons)
        {
            button.IsVisible = active is not null;
            button.IsEnabled = CanRun(state, action);
        }

        _configurations.IsVisible = active is null;
        _start.IsVisible = active is null;
    }
}
