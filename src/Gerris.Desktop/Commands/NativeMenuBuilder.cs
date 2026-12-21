using Avalonia.Controls;
using Avalonia.Input;
using Gerris.Core.Commands;
using Gerris.Desktop.Git;
using Gerris.Desktop.Shell;
using Gerris.Desktop.Terminals;

namespace Gerris.Desktop.Commands;

/// <summary>One item of the menu bar: the command it runs, with the title and gesture the registry and shortcut map give it.</summary>
internal sealed record MenuEntry(string Menu, string CommandId, string Title, KeyGesture? Gesture);

/// <summary>
/// The window's native menus. The layout only says which registered commands appear, under which menu, in which order;
/// each item's title and gesture come from the command registry and the <see cref="ShortcutMap"/>, so the menu cannot
/// show a second, different name or key for a command. A layout entry that is not registered is left out. On macOS the
/// Quit command goes to the application menu, so it is not listed under File as well.
/// </summary>
internal static class NativeMenuBuilder
{
    /// <summary>The name of the macOS application menu group in the layout.</summary>
    internal const string ApplicationMenu = "Application";

    /// <summary>
    /// The menus in display order, each with its command IDs in display order. A command appears at most once. Edit
    /// commands and Git commands are registered by their owners; the menu only names them.
    /// </summary>
    internal static (string Menu, string[] Commands)[] Layout(bool macOS)
    {
        var file = new List<string>
        {
            ShellWindow.OpenFileCommand,
            ShellWindow.OpenFolderCommand,
            ShellWindow.NewFileCommand,
            ShellWindow.QuickOpenCommand,
            ShellWindow.SaveFileCommand,
            ShellWindow.SaveFileAsCommand,
            ShellWindow.SaveAllCommand,
            ShellWindow.CloseTabCommand,
            ShellWindow.CloseFolderCommand,
            GitPanel.TrustFolderCommand,
        };
        if (!macOS)
        {
            file.Add(ShellWindow.QuitCommand);
        }

        var menus = new List<(string Menu, string[] Commands)>
        {
            ("File", file.ToArray()),
            ("Edit", [.. Array.ConvertAll(EditCommands.Commands, command => command.Id), ShellWindow.FindCommand, ShellWindow.ReplaceCommand]),
            ("View",
            [
                ShellWindow.ToggleExplorerCommand,
                ShellWindow.ToggleBottomPanelCommand,
                ShellWindow.FindInFilesCommand,
                ShellWindow.NavigateBackCommand,
                ShellWindow.NavigateForwardCommand,
                ShellWindow.CommandPaletteCommand,
            ]),
            ("Terminal", [ShellWindow.NewTerminalCommand]),
            ("Git", [GitPanel.CommitCommand, GitPanel.RefreshCommand]),
        };
        if (macOS)
        {
            menus.Add((ApplicationMenu, [ShellWindow.QuitCommand]));
        }

        return menus.ToArray();
    }

    /// <summary>The menu entries whose command is registered, in layout order.</summary>
    public static IReadOnlyList<MenuEntry> Entries(CommandRegistry registry, ShortcutMap shortcuts, bool macOS)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(shortcuts);
        var entries = new List<MenuEntry>();
        foreach (var (menu, commands) in Layout(macOS))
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

    /// <summary>
    /// The native menus for <paramref name="entries"/>; choosing an item calls <paramref name="run"/> with its command ID.
    /// The application menu (macOS only) is null when there are no entries for it.
    /// </summary>
    /// <remarks>Creates Avalonia objects, so it runs on the UI thread.</remarks>
    public static BuiltMenu Build(IReadOnlyList<MenuEntry> entries, Action<string> run)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(run);
        var bar = new NativeMenu();
        var application = new NativeMenu();
        var items = new List<(NativeMenuItem Item, string CommandId)>();
        foreach (var group in entries.GroupBy(entry => entry.Menu))
        {
            var menu = new NativeMenu();
            foreach (var entry in group)
            {
                var commandId = entry.CommandId;
                var item = new NativeMenuItem(entry.Title) { Gesture = entry.Gesture };
                item.Click += (_, _) => run(commandId);
                items.Add((item, commandId));
                menu.Items.Add(item);
            }

            if (group.Key == ApplicationMenu)
            {
                application.Items.Add(new NativeMenuItem(group.Key) { Menu = menu });
                continue;
            }

            bar.Items.Add(new NativeMenuItem(group.Key) { Menu = menu });
        }

        return new BuiltMenu(bar, application.Items.Count > 0 ? application : null, items);
    }
}

/// <summary>The menus built by <see cref="NativeMenuBuilder"/>, with the enabled state of each item kept up to date.</summary>
internal sealed class BuiltMenu(NativeMenu bar, NativeMenu? application, IReadOnlyList<(NativeMenuItem Item, string CommandId)> items)
{
    /// <summary>The window's menu bar.</summary>
    public NativeMenu Bar { get; } = bar;

    /// <summary>The application menu (macOS), or null.</summary>
    public NativeMenu? Application { get; } = application;

    /// <summary>Sets each item's enabled state from <paramref name="isEnabled"/>, given the command ID. Call on the UI thread.</summary>
    public void Refresh(Func<string, bool> isEnabled)
    {
        ArgumentNullException.ThrowIfNull(isEnabled);
        foreach (var (item, commandId) in items)
        {
            item.IsEnabled = isEnabled(commandId);
        }
    }
}
