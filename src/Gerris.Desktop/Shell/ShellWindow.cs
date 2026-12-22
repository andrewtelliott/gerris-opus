using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Debugging;
using Gerris.Desktop.Appearance;
using Gerris.Desktop.Build;
using Gerris.Desktop.Commands;
using Gerris.Desktop.Debugging;
using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Explorer;
using Gerris.Desktop.Git;
using Gerris.Desktop.Languages;
using Gerris.Desktop.Navigation;
using Gerris.Desktop.Recovery;
using Gerris.Desktop.Search;
using Gerris.Desktop.Session;
using Gerris.Desktop.Terminals;
using Gerris.Desktop.Testing;
using Gerris.Engine;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Providers;
using Gerris.Languages.Syntax;

namespace Gerris.Desktop.Shell;

/// <summary>
/// The main window: explorer pane on the left, editor area (tab strip over the one editor) in the centre and a
/// bottom panel under it, all in front of the one shared <see cref="GerrisEngine"/>. The explorer pane and the
/// bottom panel can be collapsed, reopened and resized; that only changes the layout around the editor, never the
/// editor itself. The shell only reflects engine state; it starts no provider and opens no workspace except the one
/// its attached session (<see cref="AttachSession"/>) restores.
/// </summary>
internal sealed class ShellWindow : Window
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private bool _opened;
    public const string ToggleExplorerCommand = "gerris.view.toggle-explorer";
    public const string ToggleBottomPanelCommand = "gerris.view.toggle-panel";
    public const string FindInFilesCommand = "gerris.view.find-in-files";
    public const string NavigateBackCommand = "gerris.view.navigate-back";
    public const string NavigateForwardCommand = "gerris.view.navigate-forward";
    public const string FocusNextRegionCommand = "gerris.view.focus-next-region";
    public const string FocusPreviousRegionCommand = "gerris.view.focus-previous-region";
    public const string CommandPaletteCommand = "gerris.view.command-palette";
    public const string QuickOpenCommand = "gerris.file.quick-open";
    public const string ToggleBreakpointCommand = "gerris.debug.toggle-breakpoint";
    public const string OpenFileCommand = "gerris.file.open";
    public const string SaveFileCommand = "gerris.file.save";
    public const string SaveFileAsCommand = "gerris.file.save-as";
    public const string SaveAllCommand = "gerris.file.save-all";
    public const string CloseTabCommand = "gerris.file.close-tab";
    public const string OpenFolderCommand = "gerris.file.open-folder";
    public const string CloseFolderCommand = "gerris.file.close-folder";
    public const string NewFileCommand = "gerris.file.new-file";
    public const string FindCommand = "gerris.edit.find";
    public const string ReplaceCommand = "gerris.edit.replace";
    public const string NewTerminalCommand = "gerris.terminal.new";
    public const string QuitCommand = "gerris.app.quit";

    /// <summary>The sizes dragging a sash cannot go below.</summary>
    public const double ExplorerMinWidth = 160;
    public const double EditorMinWidth = 240;
    public const double EditorMinHeight = 120;
    public const double BottomPanelMinHeight = 80;

    private const double SashThickness = 6;

    /// <summary>The height of the editor tab row and the explorer header, so their text sits on one baseline.</summary>
    internal const double FrameRowHeight = 34;

    private readonly GerrisEngine _engine;
    private readonly IShellDialogs _dialogs;
    private readonly ShortcutMap _shortcuts;
    private readonly EditCommands _edit;
    private readonly BuiltMenu _menu;
    private readonly WorkspaceCommands _folders;
    private readonly LanguageHelp _language;
    private static readonly string OpenFolderShortcut = new KeyGesture(Key.O, Application.Current!.PlatformSettings!.HotkeyConfiguration.CommandModifiers | KeyModifiers.Shift).ToString();
    private readonly Button _openFolderButton = new() { Content = "Open Folder", HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _emptyFolder;
    private readonly TextBlock _workspaceLabel = new() { Name = "WorkspaceLabel", Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ColumnDefinition _explorerColumn = new(260, GridUnitType.Pixel) { MinWidth = ExplorerMinWidth };
    private readonly RowDefinition _bottomRow = new(200, GridUnitType.Pixel) { MinHeight = BottomPanelMinHeight };

    /// <summary>The sizes the collapsed panes reopen with (what they had when they were collapsed).</summary>
    private GridLength _explorerWidth;
    private GridLength _bottomHeight;
    private SessionStore? _session;
    private bool _closeConfirmed;
    private bool _resolvingClose;
    private SessionState? _closingState;

    internal LanguageHelp Language => _language;

    /// <summary>The dialogs are the platform's unless given (tests give fakes).</summary>
    public ShellWindow(GerrisEngine engine, IShellDialogs? dialogs = null)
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

        Editor = new CodeEditor(highlighting: new EditorHighlighting(
            engine.Syntax.LeaseAsync, new SyntaxParser(engine.Syntax.Grammars), engine.Syntax.Highlighter, new FallbackHighlighter(engine.Syntax.Grammars), () => ProviderWorkspaceOf(engine)));
        Tabs = new EditorTabs(engine, Editor);
        Breakpoints = new BreakpointGutter(engine, Tabs, Editor);
        Toolbar = new DebugToolbar(engine);
        _edit = new EditCommands(Editor);
        Navigation = new NavigationController(engine, Tabs, Editor);
        QuickOpen = new QuickOpenPopup(engine, Navigation, Editor);
        _dialogs = dialogs ?? new WindowShellDialogs(this);
        Files = new FileCommands(engine, Tabs, Editor, _dialogs);
        _folders = new WorkspaceCommands(engine, Tabs, Files, _dialogs);
        Tabs.ConfirmClose = Files.ConfirmCloseAsync;
        _language = new LanguageHelp(engine, Tabs, Editor, RunCommand);
        Explorer = new ExplorerTree(engine, Tabs, Editor);
        _emptyFolder = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4,
            Children =
            {
                _openFolderButton,
                new TextBlock { Text = OpenFolderShortcut, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center },
            },
        };
        ExplorerPane = Region("ExplorerPane", "EXPLORER", ExplorerBody(Explorer, _workspaceLabel, _emptyFolder));
        _openFolderButton.Click += (_, _) => RunCommand(OpenFolderCommand);
        // Editor tabs and the explorer header share one 34 px row; the debug toolbar gets a row of its own.
        Tabs.Height = FrameRowHeight;
        DockPanel.SetDock(Tabs, Dock.Top);
        DockPanel.SetDock(Toolbar, Dock.Top);
        DockPanel.SetDock(_language.StatusLine, Dock.Bottom);
        EditorArea = new DockPanel { Name = "EditorArea", Children = { Tabs, Toolbar, _language.StatusLine, Editor } };
        var bottom = new BottomTabs { Name = "BottomPanel" };
        Search = new SearchPanel(engine.Workspaces, Tabs, Editor);
        bottom.AddTab("search", "SEARCH", Search);
        BuildCommands.Register(engine);
        TestCommands.Register(engine);
        bottom.AddTab("build", "BUILD", new BuildPanel(engine, OpenAt));
        bottom.AddTab("tests", "TESTS", new TestResultsPanel(engine, OpenAt));
        bottom.AddTab("debug", "DEBUG", new DebugPanel(engine, Tabs, Editor));
        bottom.AddTab("diagnostics", "DIAGNOSTICS", _language.Ui.Diagnostics);
        Git = new GitPanel(engine, Editor);
        bottom.AddTab("git", "GIT", Git);
        // The MCP endpoint is off until started here; the owner watch holds the workspace lock while it is open (G-285, G-286).
        var mcp = new Gerris.Desktop.Mcp.McpServerHost(engine, Path.Combine(UserDataFolder.Path, "mcp.token"));
        var ownership = new WorkspaceOwnership(engine, UserDataFolder.Path);
        bottom.AddTab("mcp", "MCP", new Gerris.Desktop.Mcp.McpServerPanel(engine, mcp, ownership));
        Closed += (_, _) =>
        {
            mcp.Dispose();
            ownership.Dispose();
        };
        // Added last, so TERMINAL is the selected tab at start. Its shell is started only by its own New Terminal.
        var terminal = new TerminalPanel(engine.Terminals, new PlatformTextClipboard(this));
        bottom.AddTab("terminal", "TERMINAL", terminal, terminal.TabBar);
        BottomPanel = bottom;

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
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(1, GridUnitType.Star) { MinHeight = EditorMinHeight }, _bottomRow },
        };
        Place(layout, ExplorerPane, column: 0, row: 0, rowSpan: 3);
        Place(layout, EditorArea, column: 1, row: 1);
        Place(layout, BottomPanel, column: 1, row: 2);
        Place(layout, ExplorerSash, column: 0, row: 0, rowSpan: 3);
        Place(layout, BottomSash, column: 1, row: 2);
        layout.Children.Add(QuickOpen);
        Content = layout;
        ApplyChromeSurface();
        ActualThemeVariantChanged += (_, _) => ApplyChromeSurface();

        Palette = new CommandPalette(engine, _shortcuts, Editor);
        LogicalChildren.Add(Palette);

        // Tunnelled from the window: the shortcuts work wherever the focus is, the editor included.
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        RegisterUiCommand(ToggleExplorerCommand, "Toggle Explorer", "View", () => Succeed(ToggleExplorer));
        RegisterUiCommand(ToggleBottomPanelCommand, "Toggle Panel", "View", () => Succeed(ToggleBottomPanel));
        RegisterUiCommand(FindInFilesCommand, "Find in Files", "View", () => Succeed(ShowFindInFiles));
        RegisterUiCommand(LanguageHelp.TriggerCompletionCommand, "Trigger Completion", "Edit", _language.TriggerCompletion);
        RegisterUiCommand(NavigateBackCommand, "Navigate Back", "View", () => AsUnit(Navigation.Back()));
        RegisterUiCommand(NavigateForwardCommand, "Navigate Forward", "View", () => AsUnit(Navigation.Forward()));
        RegisterUiCommand(FocusNextRegionCommand, "Focus Next Region", "View", () => Succeed(() => FocusRegion(1)));
        RegisterUiCommand(FocusPreviousRegionCommand, "Focus Previous Region", "View", () => Succeed(() => FocusRegion(-1)));
        RegisterUiCommand(CommandPaletteCommand, "Show Command Palette", "View", () => Succeed(Palette.Toggle));
        RegisterUiCommand(QuickOpenCommand, "Quick Open", "File", () => Succeed(QuickOpen.ShowPicker));
        RegisterUiCommand(ToggleBreakpointCommand, "Toggle Breakpoint", "Debug", () => Breakpoints.ToggleAtCaret());
        RegisterFileCommand(OpenFileCommand, "Open File...", Files.OpenAsync);
        RegisterFileCommand(SaveFileCommand, "Save File", Files.SaveAsync);
        RegisterFileCommand(SaveFileAsCommand, "Save File As...", Files.SaveAsAsync);
        RegisterFileCommand(SaveAllCommand, "Save All", SaveAllAsync);
        RegisterFileCommand(CloseTabCommand, "Close Tab", CloseActiveTabAsync);
        RegisterFileCommand(OpenFolderCommand, "Open Folder...", _folders.OpenFolderAsync);
        RegisterFileCommand(CloseFolderCommand, "Close Folder", _folders.CloseFolderAsync);
        RegisterFileCommand(NewFileCommand, "New File", _folders.NewFileAsync);
        RegisterUiCommand(FindCommand, "Find", "Edit", () => Succeed(() => ShowSearch(replace: false)));
        RegisterUiCommand(ReplaceCommand, "Replace", "Edit", () => Succeed(() => ShowSearch(replace: true)));
        RegisterUiCommand(NewTerminalCommand, "New Terminal", "Terminal", () => AsUnit(engine.Terminals.Create()));
        foreach (var (id, title) in EditCommands.Commands)
        {
            RegisterEditCommand(id, title);
        }

        // Quit closes the window, so the unsaved-documents prompts and their cancel apply as for the close button.
        RegisterUiCommand(QuitCommand, "Quit Gerris", "File", () => Succeed(() => Close()));

        MenuEntries = NativeMenuBuilder.Entries(engine.Commands, _shortcuts, OperatingSystem.IsMacOS());
        _menu = NativeMenuBuilder.Build(MenuEntries, RunCommand);
        NativeMenu.SetMenu(this, _menu.Bar);
        if (_menu.Application is { } applicationMenu)
        {
            NativeMenu.SetMenu(Application.Current!, applicationMenu);
        }

        // Enabled state is read again after each key or pointer release and each command, the only ways the
        // editor, tabs and documents change under the menu.
        AddHandler(KeyUpEvent, (_, _) => RefreshMenu(), RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, _) => RefreshMenu(), RoutingStrategies.Tunnel);
        RefreshMenu();

        engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        engine.Trust?.Changed += OnTrustChanged;
        ShowWorkspace();
    }

    /// <summary>The menu bar's items, in display order (see <see cref="NativeMenuBuilder"/>).</summary>
    internal IReadOnlyList<MenuEntry> MenuEntries { get; }

    public Control ExplorerPane { get; }

    public Panel EditorArea { get; }

    /// <summary>The tab strip above the editor; documents are opened into the editor through it.</summary>
    public EditorTabs Tabs { get; }

    /// <summary>Records and restores the caret positions the back and forward commands move between.</summary>
    public NavigationController Navigation { get; }

    /// <summary>The quick file picker (Command+P).</summary>
    public QuickOpenPopup QuickOpen { get; }

    /// <summary>The breakpoint gutter of the editor: the engine's breakpoint store, shown for the active tab.</summary>
    public BreakpointGutter Breakpoints { get; }

    /// <summary>The run-control buttons above the editor.</summary>
    internal DebugToolbar Toolbar { get; }

    /// <summary>Open, save, save-as and the close flows over <see cref="Tabs"/>.</summary>
    internal FileCommands Files { get; }

    /// <summary>Gets the explorer tree of the open workspace.</summary>
    public ExplorerTree Explorer { get; }

    /// <summary>Gets the Git panel in the bottom region.</summary>
    internal GitPanel Git { get; }

    public CodeEditor Editor { get; }

    public BottomTabs BottomPanel { get; }

    /// <summary>The search tool in the bottom panel's SEARCH tab.</summary>
    internal SearchPanel Search { get; }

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

    /// <summary>Shows the bottom panel with its SEARCH tab selected and focuses the query (Command+Shift+F).</summary>
    private void ShowFindInFiles()
    {
        if (!BottomPanel.IsVisible)
        {
            ToggleBottomPanel();
        }

        BottomPanel.AddTab("search", "SEARCH", Search);
        Search.FocusQuery();
    }

    /// <summary>Opens a workspace file at a line and column for the build panel. Paths outside the workspace are refused.</summary>
    private void OpenAt(string file, int line, int column)
    {
        var resolved = _engine.Workspaces.Current?.Root.Resolve(file);
        if (resolved is not { IsSuccess: true, Value: var path } || !Navigation.OpenNewLocation(path.Relative).IsSuccess)
        {
            return;
        }

        Editor.Session?.GoTo(line, column);
        Editor.TextArea.Focus();
    }

    /// <summary>
    /// Opens the SEARCH panel in document scope with the selected text as the query. Find focuses the query; Replace
    /// focuses the replacement box. The panel is the only search: this does not run one.
    /// </summary>
    private void ShowSearch(bool replace)
    {
        if (!BottomPanel.IsVisible)
        {
            ToggleBottomPanel();
        }

        BottomPanel.AddTab("search", "SEARCH", Search);
        Search.Scope.SelectedIndex = (int)SearchScope.Document;
        if (Editor.Session is { Selection.IsEmpty: false } session)
        {
            Search.Query.Text = session.Mirror.Snapshot.GetText(session.Selection.Range);
        }

        (replace ? Search.Replacement : Search.Query).Focus();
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

    /// <summary>
    /// Restores the saved session (if the file has one) and keeps the window's state in it from now on: it is written
    /// when the window closes.
    /// </summary>
    public void AttachSession(SessionStore store)
    {
        _session = store;
        ShellSession.Restore(_engine, Tabs, Editor, store.Load());
    }

    /// <summary>
    /// Offers the open workspace's unsaved text from an earlier session (see <see cref="RecoveryPrompt"/>). The app calls
    /// it once the window is shown, since the prompt is a modal dialog owned by the window.
    /// </summary>
    public Task OfferRecoveryAsync() => RecoveryPrompt.OfferAsync(_engine, Tabs, _dialogs);

    /// <summary>Offers the recoverable text of the folder open at startup, once the window is shown.</summary>
    protected override void OnOpened(EventArgs e)
    {
        _opened = true;
        base.OnOpened(e);
        _ = OfferRecoveryAsync();
    }

    /// <summary>
    /// Closing with unsaved tabs first resolves them one by one (save, discard or cancel); a cancel keeps the window
    /// open. The window closes once nothing is left unsaved.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || !Files.HasUnsaved)
        {
            return;
        }

        e.Cancel = true;
        if (!_resolvingClose)
        {
            // Captured before anything is saved or closed: the prompts close the tabs they resolve, and the session
            // must still record the tabs the user had open.
            _closingState = ShellSession.Capture(_engine, Tabs, Editor);
            _ = ResolveThenCloseAsync();
        }
    }

    private async Task ResolveThenCloseAsync()
    {
        _resolvingClose = true;
        try
        {
            if (!await Files.ResolveUnsavedAsync())
            {
                return;
            }
        }
        finally
        {
            _resolvingClose = false;
        }

        // Posted, not called: closing from inside the window's own Closing handler would re-enter it.
        _closeConfirmed = true;
        _dispatcher.Post(() => Close());
    }

    protected override void OnClosed(EventArgs e)
    {
        // The window is already closing, so a failed session write cannot be asked about; the previous file stays.
        _session?.Save(_closingState ?? ShellSession.Capture(_engine, Tabs, Editor));
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
        Toolbar.Detach();
        _engine.Trust?.Changed -= OnTrustChanged;
        _language.Dispose();
        Explorer.Detach();
        Git.Detach();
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

    /// <summary>
    /// Moves focus to the next or previous visible region: explorer, editor, bottom panel. Ctrl+Tab and Ctrl+Shift+Tab
    /// are the keyboard way out of the editor and the terminal, which take Tab for themselves.
    /// </summary>
    private void FocusRegion(int step)
    {
        var regions = new List<(Control Area, Func<bool> Focus)>(3);
        if (ExplorerPane.IsEffectivelyVisible)
        {
            regions.Add((Explorer, FocusExplorerRow));
        }

        regions.Add((Editor, () => Editor.TextArea.Focus()));
        if (BottomPanel.IsEffectivelyVisible && BottomPanel.SelectedId is not null)
        {
            regions.Add((BottomPanel, BottomPanel.FocusSelected));
        }

        var count = regions.Count;
        var current = regions.FindIndex(r => r.Area.IsKeyboardFocusWithin);
        var from = current >= 0 ? current : step > 0 ? -1 : count;
        // A region that cannot take focus right now (an empty list, say) is skipped rather than stalling the cycle.
        for (var i = 1; i <= count; i++)
        {
            if (regions[(((from + step * i) % count) + count) % count].Focus())
            {
                return;
            }
        }
    }

    /// <summary>Focuses the explorer's selected row; the list itself is not focusable, its rows are.</summary>
    private bool FocusExplorerRow() => Explorer.List.ContainerFromIndex(Math.Max(0, Explorer.List.SelectedIndex))?.Focus() ?? false;

    /// <summary>Runs the command bound to the gesture (see <see cref="ShortcutMap"/>); unbound keys go on to the editor.</summary>
    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (_shortcuts.CommandFor(e.Key, e.KeyModifiers) is not { } commandId)
        {
            return;
        }

        e.Handled = true;
        RunCommand(commandId);
    }

    /// <summary>
    /// Runs a command chosen from a shortcut or the menu bar. View commands run synchronously on the UI thread, so the
    /// layout has changed when the key event returns. A failed command opens the palette with its error.
    /// </summary>
    private async void RunCommand(string commandId)
    {
        var result = await _engine.Commands.InvokeAsync(commandId, null, CommandContext.Desktop, CancellationToken.None);
        RefreshMenu();
        if (!result.IsSuccess)
        {
            Palette.ShowFailure(result.Error!);
        }
    }

    /// <summary>Sets the menu items' enabled state from the open tabs, the editor and the focus.</summary>
    private void RefreshMenu() => _menu.Refresh(IsMenuEnabled);

    /// <summary>Whether a menu item for <paramref name="commandId"/> can act now (the registry has no enabled state; the menu's own rule).</summary>
    internal bool IsMenuEnabled(string commandId) => commandId switch
    {
        SaveFileCommand or SaveFileAsCommand or CloseTabCommand => Tabs.Active is not null,
        SaveAllCommand => Tabs.Tabs.Any(tab => tab.IsDirty),
        CloseFolderCommand or NewFileCommand => _engine.Workspaces.Current is not null,
        _ => _edit.IsEnabled(commandId),
    };

    /// <summary>Saves each dirty tab in turn; a conflict or a cancelled dialog stops only that tab.</summary>
    private async Task SaveAllAsync()
    {
        foreach (var tab in Tabs.Tabs.Where(tab => tab.IsDirty).ToList())
        {
            Tabs.Activate(tab);
            await Files.SaveAsync();
        }
    }

    /// <summary>Closes the active tab through the same confirm-and-close flow as its close button.</summary>
    private async Task CloseActiveTabAsync()
    {
        if (Tabs.Active is { } tab)
        {
            await Tabs.CloseAsync(tab);
        }
    }

    /// <summary>
    /// Registers an Edit command. It runs on the UI thread, against whichever control has the focus (see
    /// <see cref="EditCommands"/>), and reports the failure when nothing editable has it.
    /// </summary>
    private void RegisterEditCommand(string id, string title) =>
        _engine.Commands.Register(new CommandDescriptor(id, title, "Edit", UiOnly: true), async (_, _, _) =>
        {
            var result = _dispatcher.CheckAccess()
                ? await _edit.RunAsync(id)
                : await _dispatcher.InvokeAsync(() => _edit.RunAsync(id));
            return result.IsSuccess
                ? OperationResult.Success<JsonElement?>(null)
                : OperationResult<JsonElement?>.Failure(result.Error);
        });

    /// <summary>
    /// Registers a view command in the engine's one command registry (shortcut mapping and the palette find it
    /// there). It is UI-only, so MCP never sees it, and it always runs on the UI thread.
    /// </summary>
    private void RegisterUiCommand(string id, string title, string category, Func<OperationResult<Unit>> run) =>
        _engine.Commands.Register(new CommandDescriptor(id, title, category, UiOnly: true), async (_, _, _) =>
        {
            // The result goes back to whoever invoked the command, failures included.
            var result = _dispatcher.CheckAccess() ? run() : await _dispatcher.InvokeAsync(run);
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

    /// <summary>
    /// Registers a file command in the engine's registry. It is UI-only (it opens dialogs) and runs on the UI thread,
    /// where the palette and the shortcuts invoke it.
    /// </summary>
    private void RegisterFileCommand(string id, string title, Func<Task> run) =>
        _engine.Commands.Register(new CommandDescriptor(id, title, "File", UiOnly: true), async (_, _, _) =>
        {
            await run();
            return OperationResult.Success<JsonElement?>(null);
        });

    /// <summary>The trust decision of the open workspace, which decides whether its own grammars are used; null when none is open.</summary>
    private static ProviderWorkspace? ProviderWorkspaceOf(GerrisEngine engine) =>
        engine.Workspaces.Current?.Root is { } root ? new ProviderWorkspace(root, engine.IsTrusted(root)) : null;

    /// <summary>A trust change may be raised on another thread (an MCP grant); the open document is re-selected on the UI thread.</summary>
    private void OnTrustChanged(WorkspaceRoot _) => _dispatcher.Post(Editor.RefreshHighlighting);

    /// <summary>Workspaces open and close on any thread (MCP included); the shell re-reads the engine on the UI thread.</summary>
    private void OnWorkspaceChanged(Workspace? workspace)
    {
        if (_dispatcher.CheckAccess())
        {
            ShowWorkspaceAndOfferRecovery(workspace);
        }
        else
        {
            _dispatcher.Post(() => ShowWorkspaceAndOfferRecovery(workspace));
        }
    }

    /// <summary>The window paints the same surface as the editor for its theme, so the chrome is not a second black.</summary>
    private void ApplyChromeSurface() =>
        Background = new ImmutableSolidColorBrush(EditorAppearance.SurfaceFor(ActualThemeVariant == ThemeVariant.Dark));

    /// <summary>Shows the workspace; a folder opened after the window is up is offered its unsaved text from earlier sessions.</summary>
    private void ShowWorkspaceAndOfferRecovery(Workspace? workspace)
    {
        ShowWorkspace();
        if (workspace is not null && _opened)
        {
            _ = OfferRecoveryAsync();
        }
    }

    private void ShowWorkspace()
    {
        var root = _engine.Workspaces.Current?.Root.Path.Value;
        var name = root is null ? null : Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        Title = name is null ? "Gerris" : $"{name} — Gerris";
        _workspaceLabel.Text = name ?? "No folder open";
        _workspaceLabel.IsVisible = root is not null;
        _emptyFolder.IsVisible = root is null;
        ToolTip.SetTip(_workspaceLabel, root);
    }

    /// <summary>The explorer's body: the folder name sits under the header, the tree fills the rest, and with no folder open a centred Open Folder with its shortcut sits over the tree.</summary>
    private static Grid ExplorerBody(Control tree, Control label, Control emptyFolder)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        grid.Children.Add(label);
        grid.Children.Add(tree);
        grid.Children.Add(emptyFolder);
        Grid.SetRow(label, 0);
        Grid.SetRow(tree, 1);
        Grid.SetRow(emptyFolder, 1);
        return grid;
    }

    private static DockPanel Region(string name, string title, Control body)
    {
        var header = new Border
        {
            Height = FrameRowHeight,
            Child = new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0) },
        };
        DockPanel.SetDock(header, Dock.Top);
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
