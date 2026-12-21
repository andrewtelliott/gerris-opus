using Avalonia.Controls;
using Avalonia.Input;
using Gerris.Core.Commands;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Commands;

/// <summary>One item of the menu bar: the command it runs, with the title and gesture the registry and shortcut map give it.</summary>
internal sealed record MenuEntry(string Menu, string CommandId, string Title, KeyGesture? Gesture);

/// <summary>
/// The window's native menu bar. The layout only says which registered commands appear, under which menu, in which
/// order; each item's title and gesture come from the command registry and the <see cref="ShortcutMap"/>, so the menu
/// cannot show a second, different name or key for a command. A layout entry that is not registered is left out.
/// </summary>
internal static class NativeMenuBuilder
{
    /// <summary>The menus in display order, each with its command IDs in display order. A command appears at most once.</summary>
    internal static readonly (string Menu, string[] Commands)[] Layout =
    [
        ("File",
        [
            ShellWindow.OpenFileCommand,
            ShellWindow.QuickOpenCommand,
            ShellWindow.SaveFileCommand,
            ShellWindow.SaveFileAsCommand,
            ShellWindow.QuitCommand,
        ]),
        ("View",
        [
            ShellWindow.ToggleExplorerCommand,
            ShellWindow.ToggleBottomPanelCommand,
            ShellWindow.FindInFilesCommand,
            ShellWindow.NavigateBackCommand,
            ShellWindow.NavigateForwardCommand,
            ShellWindow.CommandPaletteCommand,
        ]),
    ];

    /// <summary>The menu entries whose command is registered, in layout order.</summary>
    public static IReadOnlyList<MenuEntry> Entries(CommandRegistry registry, ShortcutMap shortcuts)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(shortcuts);
        var entries = new List<MenuEntry>();
        foreach (var (menu, commands) in Layout)
        {
            foreach (var id in commands)
            {
                if (registry.Find(id) is { } descriptor)
                {
                    entries.Add(new MenuEntry(menu, id, descriptor.Title, shortcuts.GestureFor(id)));
                }
            }
        }

        return entries;
    }

    /// <summary>The native menu bar for <paramref name="entries"/>; choosing an item calls <paramref name="run"/> with its command ID.</summary>
    /// <remarks>Creates Avalonia objects, so it runs on the UI thread.</remarks>
    public static NativeMenu Build(IReadOnlyList<MenuEntry> entries, Action<string> run)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(run);
        var bar = new NativeMenu();
        foreach (var group in entries.GroupBy(entry => entry.Menu))
        {
            var menu = new NativeMenu();
            foreach (var entry in group)
            {
                var commandId = entry.CommandId;
                var item = new NativeMenuItem(entry.Title) { Gesture = entry.Gesture };
                item.Click += (_, _) => run(commandId);
                menu.Items.Add(item);
            }

            bar.Items.Add(new NativeMenuItem(group.Key) { Menu = menu });
        }

        return bar;
    }
}
