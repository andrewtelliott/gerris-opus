using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;
using Gerris.Engine;

namespace Gerris.Desktop.Commands;

/// <summary>
/// The command palette (Command+Shift+P on macOS, Control+Shift+P elsewhere): a popup over the editor with a filter
/// box and the engine's commands, each with its shortcut. Up and Down move the selection, Enter runs the selected
/// command through <see cref="CommandRegistry"/> and Escape closes; closing, by key or by clicking away, returns the
/// keyboard to the editor. A command that fails keeps the palette open and shows the error under the filter.
/// </summary>
internal sealed class CommandPalette : Popup
{
    private readonly GerrisEngine _engine;
    private readonly ShortcutMap _shortcuts;
    private readonly CodeEditor _editor;
    private IReadOnlyList<CommandDescriptor> _shown = [];

    public CommandPalette(GerrisEngine engine, ShortcutMap shortcuts, CodeEditor editor)
    {
        _engine = engine;
        _shortcuts = shortcuts;
        _editor = editor;
        Child = new FlyoutPresenter
        {
            Content = new StackPanel { Spacing = 6, Width = 480, Children = { Input, Results, Error } },
        };
        PlacementTarget = editor;
        Placement = PlacementMode.AnchorAndGravity;
        PlacementAnchor = PopupAnchor.Top;
        PlacementGravity = PopupGravity.Bottom;
        VerticalOffset = 4;
        ShouldUseOverlayLayer = true;
        IsLightDismissEnabled = true;

        // Tunnel: the palette's keys (Escape, Enter, Up, Down) are its own before the filter box sees them.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Input.TextChanged += (_, _) => Refresh();
        Avalonia.Automation.AutomationProperties.SetName(Input, "Command");
        Input.AttachedToVisualTree += (_, _) => Input.Focus();
        Closed += (_, _) => _editor.TextArea.Focus();
    }

    /// <summary>The filter: words typed here must all appear in a command's title or category.</summary>
    public TextBox Input { get; } = new() { PlaceholderText = "Type a command", MinWidth = 440 };

    /// <summary>The commands that match the filter; the selected one runs on Enter.</summary>
    public ListBox Results { get; } = new() { MaxHeight = 320, Focusable = false, IsTabStop = false };

    /// <summary>Why the last command failed; hidden while there is nothing to say.</summary>
    public TextBlock Error { get; } = new()
    {
        IsVisible = false,
        Foreground = Brushes.IndianRed,
        TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>Styles written for popups apply to this one.</summary>
    protected override Type StyleKeyOverride => typeof(Popup);

    /// <summary>Opens the palette, empty, with the keyboard in its filter; closes it when it is already open.</summary>
    public void Toggle()
    {
        if (IsOpen)
        {
            Close();
        }
        else
        {
            Show(null);
        }
    }

    /// <summary>Opens the palette with <paramref name="error"/> shown under the filter, for a command that failed outside it.</summary>
    public void ShowFailure(OperationError error) => Show(error);

    private void Show(OperationError? error)
    {
        Input.Text = string.Empty;
        Refresh();
        ShowError(error?.Message);
        Open();
        Input.Focus();
    }

    /// <summary>Re-reads the registry and filters it by the typed words. Every command is listed; none is hidden for being UI-only.</summary>
    private void Refresh()
    {
        _shown = CommandSearch.Find(_engine.Commands.List(), Input.Text ?? string.Empty);
        Results.Items.Clear();
        for (var index = 0; index < _shown.Count; index++)
        {
            Results.Items.Add(Row(_shown[index], index));
        }

        Results.SelectedIndex = _shown.Count > 0 ? 0 : -1;
        ShowError(null);
    }

    private ListBoxItem Row(CommandDescriptor command, int index)
    {
        // The shortcut sits at the right edge; the title and category fill the rest.
        var shortcut = new TextBlock { Text = _shortcuts.GestureFor(command.Id)?.ToString() ?? string.Empty, Opacity = 0.6, Margin = new Thickness(16, 0, 0, 0) };
        DockPanel.SetDock(shortcut, Dock.Right);
        var title = new TextBlock { Text = $"{command.Category}: {command.Title}", TextTrimming = TextTrimming.CharacterEllipsis };
        var row = new ListBoxItem { Focusable = false, Content = new DockPanel { Children = { shortcut, title } } };
        // handledEventsToo: the list item marks presses handled (selection) before a plain subscription would run.
        row.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                RunAt(index);
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        return row;
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
            case Key.Enter:
                e.Handled = true;
                RunAt(Results.SelectedIndex);
                break;
            case Key.Down:
                e.Handled = true;
                MoveSelection(1);
                break;
            case Key.Up:
                e.Handled = true;
                MoveSelection(-1);
                break;
        }
    }

    private void MoveSelection(int step)
    {
        if (_shown.Count == 0)
        {
            return;
        }

        Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + step, 0, _shown.Count - 1);
        Results.ScrollIntoView(Results.SelectedIndex);
    }

    /// <summary>
    /// Runs the command at <paramref name="index"/> of the filtered list; used by Enter and by a click on its row.
    /// Success closes the palette; failure is shown and the palette stays open. An index outside the list does nothing.
    /// </summary>
    private async void RunAt(int index)
    {
        if (index < 0 || index >= _shown.Count)
        {
            return;
        }

        var result = await _engine.Commands.InvokeAsync(_shown[index].Id, null, CommandContext.Desktop, CancellationToken.None);
        if (result.IsSuccess)
        {
            Close();
        }
        else
        {
            ShowError(result.Error!.Message);
        }
    }

    private void ShowError(string? message)
    {
        Error.Text = message;
        Error.IsVisible = message is not null;
    }
}

/// <summary>The palette's filter, separated from the popup so it can be tested without a window.</summary>
internal static class CommandSearch
{
    /// <summary>
    /// The commands whose title or category contains every whitespace-separated word of <paramref name="query"/>
    /// (case-insensitive), in the order given. An empty query matches every command.
    /// </summary>
    public static IReadOnlyList<CommandDescriptor> Find(IEnumerable<CommandDescriptor> commands, string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return [.. commands.Where(command => words.All(word =>
            command.Title.Contains(word, StringComparison.OrdinalIgnoreCase) || command.Category.Contains(word, StringComparison.OrdinalIgnoreCase)))];
    }
}
