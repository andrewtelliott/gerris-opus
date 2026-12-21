using Avalonia.Input;
using Gerris.Desktop.Languages;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Commands;

/// <summary>
/// The keyboard shortcuts of the shell: one gesture (key and exact modifiers) maps to one command ID in the engine's
/// <see cref="Gerris.Core.Commands.CommandRegistry"/>. The shell's key handler and the command palette both read it.
/// A gesture that is bound twice to different commands is a <see cref="Conflicts">conflict</see>: the first binding
/// stays and the second is only reported.
/// </summary>
internal sealed class ShortcutMap
{
    private readonly Dictionary<(Key Key, KeyModifiers Modifiers), string> _commandByGesture = [];
    private readonly Dictionary<string, KeyGesture> _gestureByCommand = new(StringComparer.Ordinal);
    private readonly List<string> _conflicts = [];

    /// <summary>
    /// The shell's shortcuts, with <paramref name="command"/> as the platform's command key: Command on macOS and
    /// Control elsewhere (<c>PlatformHotkeyConfiguration.CommandModifiers</c>). To add a shortcut, add one
    /// <c>map.Bind(...)</c> line here, naming a command registered in the engine's registry.
    /// </summary>
    public static ShortcutMap Defaults(KeyModifiers command)
    {
        var map = new ShortcutMap();
        map.Bind(Key.B, command, ShellWindow.ToggleExplorerCommand);
        map.Bind(Key.J, command, ShellWindow.ToggleBottomPanelCommand);
        map.Bind(Key.Tab, KeyModifiers.Control, ShellWindow.FocusNextRegionCommand);
        map.Bind(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift, ShellWindow.FocusPreviousRegionCommand);
        map.Bind(Key.P, command | KeyModifiers.Shift, ShellWindow.CommandPaletteCommand);
        map.Bind(Key.P, command, ShellWindow.QuickOpenCommand);
        map.Bind(Key.O, command, ShellWindow.OpenFileCommand);
        map.Bind(Key.O, command | KeyModifiers.Shift, ShellWindow.OpenFolderCommand);
        map.Bind(Key.N, command, ShellWindow.NewFileCommand);
        map.Bind(Key.F, command, ShellWindow.FindCommand);
        if (command == KeyModifiers.Meta)
        {
            map.Bind(Key.F, command | KeyModifiers.Alt, ShellWindow.ReplaceCommand);
        }
        else
        {
            map.Bind(Key.H, command, ShellWindow.ReplaceCommand);
        }
        map.Bind(Key.S, command, ShellWindow.SaveFileCommand);
        map.Bind(Key.S, command | KeyModifiers.Shift, ShellWindow.SaveFileAsCommand);
        map.Bind(Key.Q, command, ShellWindow.QuitCommand);

        // Back and forward are the platform's browser-style gestures, which the Command key is not used for.
        if (OperatingSystem.IsMacOS())
        {
            map.Bind(Key.OemMinus, KeyModifiers.Control, ShellWindow.NavigateBackCommand);
            map.Bind(Key.OemMinus, KeyModifiers.Control | KeyModifiers.Shift, ShellWindow.NavigateForwardCommand);
        }
        else
        {
            map.Bind(Key.Left, KeyModifiers.Alt, ShellWindow.NavigateBackCommand);
            map.Bind(Key.Right, KeyModifiers.Alt, ShellWindow.NavigateForwardCommand);
        }

        map.Bind(Key.F, command | KeyModifiers.Shift, ShellWindow.FindInFilesCommand);
        map.Bind(Key.F9, KeyModifiers.None, ShellWindow.ToggleBreakpointCommand);
        map.Bind(Key.Space, KeyModifiers.Control, LanguageHelp.TriggerCompletionCommand);
        return map;
    }

    /// <summary>One message per gesture that was bound to a second, different command; those bindings were not made.</summary>
    public IReadOnlyList<string> Conflicts => _conflicts;

    public void Bind(Key key, KeyModifiers modifiers, string commandId)
    {
        if (_commandByGesture.TryGetValue((key, modifiers), out var bound))
        {
            if (bound != commandId)
            {
                _conflicts.Add($"Shortcut '{new KeyGesture(key, modifiers)}' is already bound to '{bound}', so '{commandId}' is not bound to it.");
            }

            return;
        }

        _commandByGesture.Add((key, modifiers), commandId);
        _gestureByCommand.TryAdd(commandId, new KeyGesture(key, modifiers));
    }

    /// <summary>The command bound to exactly this key and modifiers; null when none is.</summary>
    public string? CommandFor(Key key, KeyModifiers modifiers) => _commandByGesture.GetValueOrDefault((key, modifiers));

    /// <summary>The first gesture bound to <paramref name="commandId"/>, for showing it; null when the command has none.</summary>
    public KeyGesture? GestureFor(string commandId) => _gestureByCommand.GetValueOrDefault(commandId);
}
