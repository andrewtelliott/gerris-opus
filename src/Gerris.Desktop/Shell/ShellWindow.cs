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
using Gerris.Desktop.Editing;
using Gerris.Desktop.Navigation;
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
    public const string NavigateBackCommand = "gerris.view.navigate-back";
    public const string NavigateForwardCommand = "gerris.view.navigate-forward";

    /// <summary>The sizes dragging a sash cannot go below.</summary>
    public const double ExplorerMinWidth = 160;
    public const double EditorMinWidth = 240;
    public const double EditorMinHeight = 120;
    public const double BottomPanelMinHeight = 80;

    private const double SashThickness = 6;

    private readonly GerrisEngine _engine;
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
        Width = 1200;
        Height = 800;

        ExplorerPane = Region("ExplorerPane", "EXPLORER", _workspaceLabel);
        Tabs = new EditorTabs(engine, Editor);
        Navigation = new NavigationController(engine, Tabs, Editor);
        QuickOpen = new QuickOpenPopup(engine, Navigation, Editor);
        DockPanel.SetDock(Tabs, Dock.Top);
        EditorArea = new DockPanel { Name = "EditorArea", Children = { Tabs, Editor } };
        BottomPanel = Region("BottomPanel", "OUTPUT", new Panel());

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
        layout.Children.Add(QuickOpen);
        Content = layout;

        // Tunnelled from the window: the shortcuts work wherever the focus is, the editor included.
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        RegisterViewCommand(ToggleExplorerCommand, "Toggle Explorer", () => Succeed(ToggleExplorer));
        RegisterViewCommand(ToggleBottomPanelCommand, "Toggle Panel", () => Succeed(ToggleBottomPanel));
        RegisterViewCommand(NavigateBackCommand, "Navigate Back", () => AsUnit(Navigation.Back()));
        RegisterViewCommand(NavigateForwardCommand, "Navigate Forward", () => AsUnit(Navigation.Forward()));

        engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        ShowWorkspace();
    }

    public Control ExplorerPane { get; }

    public Panel EditorArea { get; }

    /// <summary>The tab strip above the editor; documents are opened into the editor through it.</summary>
    public EditorTabs Tabs { get; }

    /// <summary>Records and restores the caret positions the back and forward commands move between.</summary>
    public NavigationController Navigation { get; }

    /// <summary>The quick file picker (Command+P).</summary>
    public QuickOpenPopup QuickOpen { get; }

    public CodeEditor Editor { get; } = new();

    public Control BottomPanel { get; }

    /// <summary>Dragged (or moved with the arrow keys) to resize the explorer pane.</summary>
    public GridSplitter ExplorerSash { get; }

    /// <summary>Dragged (or moved with the arrow keys) to resize the bottom panel.</summary>
    public GridSplitter BottomSash { get; }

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

    /// <summary>Ctrl+B and Ctrl+J (Command on macOS) toggle the explorer pane and the bottom panel.</summary>
    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (Application.Current?.PlatformSettings is not { } platform || e.KeyModifiers != platform.HotkeyConfiguration.CommandModifiers)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.B:
                ToggleExplorer();
                break;
            case Key.J:
                ToggleBottomPanel();
                break;
            case Key.P:
                QuickOpen.ShowPicker();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Registers a view command in the engine's one command registry (shortcut mapping and the palette find it
    /// there). It is UI-only, so MCP never sees it, and it always runs on the UI thread.
    /// </summary>
    private void RegisterViewCommand(string id, string title, Func<OperationResult<Unit>> run) =>
        _engine.Commands.Register(new CommandDescriptor(id, title, "View", UiOnly: true), async (_, _, _) =>
        {
            // The result goes back to whoever invoked the command, failures included.
            var result = Dispatcher.UIThread.CheckAccess() ? run() : await Dispatcher.UIThread.InvokeAsync(run);
            return result.IsSuccess
                ? OperationResult.Success<JsonElement?>(null)
                : OperationResult<JsonElement?>.Failure(result.Error);
        });

    private static OperationResult<Unit> Succeed(Action run)
    {
        run();
        return OperationResult.Success();
    }

    private static OperationResult<Unit> AsUnit<T>(OperationResult<T> result) =>
        result.IsSuccess ? OperationResult.Success() : OperationResult<Unit>.Failure(result.Error);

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
