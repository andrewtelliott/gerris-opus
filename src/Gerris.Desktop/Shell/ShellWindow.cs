using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Commands;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Search;
using Gerris.Engine;

namespace Gerris.Desktop.Shell;

/// <summary>
/// The main window: explorer pane on the left, editor area (tab strip over the one editor) in the centre and a
/// bottom panel under it, all in front of the one shared <see cref="GerrisEngine"/>. The explorer pane and the
/// bottom panel can be collapsed, reopened and resized; that only changes the layout around the editor, never the
/// editor itself. The shell only reflects engine state; it opens no workspace and starts no provider by itself.
/// </summary>
internal sealed class ShellWindow : Window
{
    public const string ToggleExplorerCommand = "gerris.view.toggle-explorer";
    public const string ToggleBottomPanelCommand = "gerris.view.toggle-panel";
    public const string CommandPaletteCommand = "gerris.view.command-palette";
    public const string FindInFilesCommand = "gerris.view.find-in-files";

    /// <summary>The sizes dragging a sash cannot go below.</summary>
    public const double ExplorerMinWidth = 160;
    public const double EditorMinWidth = 240;
    public const double EditorMinHeight = 120;
    public const double BottomPanelMinHeight = 80;

    private const double SashThickness = 6;

    private readonly GerrisEngine _engine;
    private readonly ShortcutMap _shortcuts;
    private readonly TextBlock _workspaceLabel = new() { Margin = new Thickness(12, 4), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ColumnDefinition _explorerColumn = new(260, GridUnitType.Pixel) { MinWidth = ExplorerMinWidth };
    private readonly RowDefinition _bottomRow = new(200, GridUnitType.Pixel) { MinHeight = BottomPanelMinHeight };

    /// <summary>The sizes the collapsed panes reopen with (what they had when they were collapsed).</summary>
    private GridLength _explorerWidth;
    private GridLength _bottomHeight;

    public ShellWindow(GerrisEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _shortcuts = ShortcutMap.Defaults(Application.Current!.PlatformSettings!.HotkeyConfiguration.CommandModifiers);
        foreach (var conflict in _shortcuts.Conflicts)
        {
            Trace.TraceWarning(conflict);
        }

        Width = 1200;
        Height = 800;

        ExplorerPane = Region("ExplorerPane", "EXPLORER", _workspaceLabel);
        Tabs = new EditorTabs(engine, Editor);
        Search = new SearchPanel(engine.Workspaces, Tabs, Editor);
        DockPanel.SetDock(Tabs, Dock.Top);
        EditorArea = new DockPanel { Name = "EditorArea", Children = { Tabs, Editor } };
        BottomPanel = Region("BottomPanel", "SEARCH", new ContentControl { Name = "BottomPanelContent", Content = Search });

        // The sashes lie over the edge of the pane they resize, so the regions stay directly adjacent.
        ExplorerSash = new GridSplitter
        {
            Name = "ExplorerSash",
            Width = SashThickness,
            HorizontalAlignment = HorizontalAlignment.Right,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.CurrentAndNext,
            Background = Brushes.Transparent,
        };
        BottomSash = new GridSplitter
        {
            Name = "BottomSash",
            Height = SashThickness,
            VerticalAlignment = VerticalAlignment.Top,
            ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndCurrent,
            Background = Brushes.Transparent,
        };

        // A pointer drag focuses the splitter. Return typing to the editor without disabling keyboard resizing.
        ExplorerSash.AddHandler(PointerReleasedEvent, OnSashReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        BottomSash.AddHandler(PointerReleasedEvent, OnSashReleased, RoutingStrategies.Bubble, handledEventsToo: true);

        var layout = new Grid
        {
            ColumnDefinitions = { _explorerColumn, new ColumnDefinition(1, GridUnitType.Star) { MinWidth = EditorMinWidth } },
            RowDefinitions = { new RowDefinition(1, GridUnitType.Star) { MinHeight = EditorMinHeight }, _bottomRow },
        };
        Place(layout, ExplorerPane, column: 0, row: 0, rowSpan: 2);
        Place(layout, EditorArea, column: 1, row: 0);
        Place(layout, BottomPanel, column: 1, row: 1);
        Place(layout, ExplorerSash, column: 0, row: 0, rowSpan: 2);
        Place(layout, BottomSash, column: 1, row: 1);
        Content = layout;

        Palette = new CommandPalette(engine, _shortcuts, Editor);
        LogicalChildren.Add(Palette);

        // Tunnelled from the window: the shortcuts work wherever the focus is, the editor included.
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        RegisterViewCommand(ToggleExplorerCommand, "Toggle Explorer", ToggleExplorer);
        RegisterViewCommand(ToggleBottomPanelCommand, "Toggle Panel", ToggleBottomPanel);
        RegisterViewCommand(CommandPaletteCommand, "Show Command Palette", Palette.Toggle);
        RegisterViewCommand(FindInFilesCommand, "Find in Files", ShowFindInFiles);

        engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        ShowWorkspace();
    }

    public Control ExplorerPane { get; }

    public Panel EditorArea { get; }

    /// <summary>The tab strip above the editor; documents are opened into the editor through it.</summary>
    public EditorTabs Tabs { get; }

    public CodeEditor Editor { get; } = new();

    /// <summary>The bottom panel's body; the search panel fills it until another tab of the panel needs it.</summary>
    public SearchPanel Search { get; }

    public Control BottomPanel { get; }

    /// <summary>Dragged (or moved with the arrow keys) to resize the explorer pane.</summary>
    public GridSplitter ExplorerSash { get; }

    /// <summary>Dragged (or moved with the arrow keys) to resize the bottom panel.</summary>
    public GridSplitter BottomSash { get; }

    /// <summary>The command palette, opened by Command+Shift+P (Control+Shift+P elsewhere).</summary>
    public CommandPalette Palette { get; }

    /// <summary>Collapses the explorer pane, or reopens it at the width it had.</summary>
    public void ToggleExplorer()
    {
        var show = !ExplorerPane.IsVisible;
        if (!show)
        {
            _explorerWidth = _explorerColumn.Width;
        }

        ShowPane(ExplorerPane, ExplorerSash, show);
        _explorerColumn.MinWidth = show ? ExplorerMinWidth : 0;
        _explorerColumn.Width = show ? _explorerWidth : new GridLength(0);
    }

    /// <summary>Collapses the bottom panel, or reopens it at the height it had.</summary>
    public void ToggleBottomPanel()
    {
        var show = !BottomPanel.IsVisible;
        if (!show)
        {
            _bottomHeight = _bottomRow.Height;
        }

        ShowPane(BottomPanel, BottomSash, show);
        _bottomRow.MinHeight = show ? BottomPanelMinHeight : 0;
        _bottomRow.Height = show ? _bottomHeight : new GridLength(0);
    }

    protected override void OnClosed(EventArgs e)
    {
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
        Tabs.Detach();
        Editor.CloseDocument();
        base.OnClosed(e);
    }

    private void OnSashReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left && sender is GridSplitter { IsKeyboardFocusWithin: true } && Editor.Session is not null)
        {
            Editor.TextArea.Focus();
        }
    }

    private void ShowPane(Control pane, GridSplitter sash, bool show)
    {
        // A hidden control cannot keep the keyboard: typing continues in the editor.
        if (!show && (pane.IsKeyboardFocusWithin || sash.IsKeyboardFocusWithin))
        {
            Editor.TextArea.Focus();
        }

        pane.IsVisible = show;
        sash.IsVisible = show;
    }

    /// <summary>Runs the command bound to the gesture (see <see cref="ShortcutMap"/>); unbound keys go on to the editor.</summary>
    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (_shortcuts.CommandFor(e.Key, e.KeyModifiers) is not { } commandId)
        {
            return;
        }

        e.Handled = true;
        RunShortcut(commandId);
    }

    /// <summary>
    /// Runs a shortcut's command. View commands run synchronously on the UI thread, so the layout has changed when the
    /// key event returns. A failed command opens the palette with its error.
    /// </summary>
    private async void RunShortcut(string commandId)
    {
        var result = await _engine.Commands.InvokeAsync(commandId, null, CommandContext.Desktop, CancellationToken.None);
        if (!result.IsSuccess)
        {
            Palette.ShowFailure(result.Error!);
        }
    }

    /// <summary>Opens the bottom panel if it is collapsed, then puts the caret in the search box.</summary>
    private void ShowFindInFiles()
    {
        if (!BottomPanel.IsVisible)
        {
            ToggleBottomPanel();
        }

        Search.FocusQuery();
    }

    /// <summary>
    /// Registers a view command in the engine's one command registry (shortcut mapping and the palette find it
    /// there). It is UI-only, so MCP never sees it, and it always runs on the UI thread.
    /// </summary>
    private void RegisterViewCommand(string id, string title, Action run) =>
        _engine.Commands.Register(new CommandDescriptor(id, title, "View", UiOnly: true), (_, _, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                run();
            }
            else
            {
                Dispatcher.UIThread.Post(run);
            }

            return ValueTask.FromResult(OperationResult.Success<JsonElement?>(null));
        });

    /// <summary>Workspaces open and close on any thread (MCP included); the shell re-reads the engine on the UI thread.</summary>
    private void OnWorkspaceChanged(Workspace? workspace)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ShowWorkspace();
        }
        else
        {
            Dispatcher.UIThread.Post(ShowWorkspace);
        }
    }

    private void ShowWorkspace()
    {
        var root = _engine.Workspaces.Current?.Root.Path.Value;
        var name = root is null ? null : Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        Title = name is null ? "Gerris" : $"{name} — Gerris";
        _workspaceLabel.Text = name ?? "No folder open";
        ToolTip.SetTip(_workspaceLabel, root);
    }

    private static DockPanel Region(string name, string title, Control body)
    {
        var header = new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeight.SemiBold, Margin = new Thickness(12, 8, 12, 4) };
        DockPanel.SetDock(header, Dock.Top);
        body.VerticalAlignment = VerticalAlignment.Top;
        return new DockPanel { Name = name, Children = { header, body } };
    }

    private static void Place(Grid grid, Control control, int column, int row, int rowSpan = 1)
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        Grid.SetRowSpan(control, rowSpan);
        grid.Children.Add(control);
    }
}
