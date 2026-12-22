using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// The DEBUG bottom tab: the call stack, variables, and watches with the console, each in its own headed column that
/// scrolls by itself. Below <see cref="NarrowWidth"/> the watch column moves under the other two. Without a session the
/// tab shows one sentence on what to do instead. It owns one <see cref="DebugSelection"/> that follows
/// <see cref="Gerris.Debugging.DebugSessionManager.Active"/>, so every section shows the same session, thread and frame.
/// </summary>
internal sealed class DebugPanel : Grid
{
    /// <summary>Width below which the three columns become two rows.</summary>
    public const double NarrowWidth = 900;

    private readonly DebugSelection _selection;
    private readonly GerrisEngine _engine;
    private readonly TextBlock _empty = new() { Name = "DebugEmpty", Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
    private readonly Grid _layout = new();
    private readonly DockPanel _stackColumn;
    private readonly DockPanel _variablesColumn;
    private readonly DockPanel _watchColumn;
    private readonly GridSplitter _firstSplitter = new() { ResizeDirection = GridResizeDirection.Columns };
    private readonly GridSplitter _secondSplitter = new() { ResizeDirection = GridResizeDirection.Columns };
    private readonly GridSplitter _rowSplitter = new() { ResizeDirection = GridResizeDirection.Rows };
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private bool? _narrow;

    /// <summary>Creates the tab over the engine's debugger, opening frame sources in <paramref name="tabs"/> and <paramref name="editor"/>.</summary>
    public DebugPanel(GerrisEngine engine, EditorTabs tabs, CodeEditor editor)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _selection = new DebugSelection();
        var manager = engine.Debugging;

        _stackColumn = Column("Call stack", new CallStackPanel(_selection, tabs, editor));
        _variablesColumn = Column("Variables", new VariablesPanel(_selection));
        _watchColumn = Column("Watch and console", new WatchConsolePanel(engine, _selection));

        Children.Add(_empty);
        Children.Add(_layout);
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        manager.Changed += () => _dispatcher.Post(() => _selection.SetSession(manager.Active?.Session));
        _selection.Changed += UpdateEmptyState;
        _selection.SetSession(manager.Active?.Session);
        UpdateEmptyState();
    }

    /// <summary>A column: its heading above a scroll viewer that holds the section.</summary>
    private static DockPanel Column(string heading, Control content)
    {
        var column = new DockPanel();
        var title = new TextBlock { Text = heading, FontSize = 11, FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 2, 8, 0) };
        DockPanel.SetDock(title, Dock.Top);
        column.Children.Add(title);
        column.Children.Add(new ScrollViewer { Content = content, Padding = new Thickness(0, 0, 8, 0) });
        return column;
    }

    /// <summary>Shows the columns with a session, otherwise the sentence that says how to start one.</summary>
    private void UpdateEmptyState()
    {
        var hasSession = _selection.Session is not null;
        _layout.IsVisible = hasSession;
        _empty.IsVisible = !hasSession;
        if (!hasSession)
        {
            _empty.Text = _engine.DebugConfigurations.Current.Entries.Count == 0
                ? "No debug session yet: create .gerris/debug.json with a \"configurations\" list, then press Start (F5)."
                : "No debug session yet: choose a configuration and press Start (F5).";
        }
    }

    /// <summary>Lays the columns out for <paramref name="width"/>; re-lays out only when the wide or narrow arrangement changes.</summary>
    private void Arrange(double width)
    {
        var narrow = width < NarrowWidth;
        if (narrow == _narrow)
        {
            return;
        }

        _narrow = narrow;
        _layout.Children.Clear();
        _layout.ColumnDefinitions.Clear();
        _layout.RowDefinitions.Clear();
        var star = new GridLength(1, GridUnitType.Star);
        if (narrow)
        {
            _layout.ColumnDefinitions.AddRange([new ColumnDefinition(star), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(star)]);
            _layout.RowDefinitions.AddRange([new RowDefinition(star), new RowDefinition(GridLength.Auto), new RowDefinition(star)]);
            Place(_stackColumn, 0, 0, 1, 1);
            Place(_firstSplitter, 0, 1, 1, 1);
            Place(_variablesColumn, 0, 2, 1, 1);
            Place(_rowSplitter, 1, 0, 1, 3);
            Place(_watchColumn, 2, 0, 1, 3);
        }
        else
        {
            _layout.ColumnDefinitions.AddRange([new ColumnDefinition(star), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(star), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(star)]);
            _layout.RowDefinitions.Add(new RowDefinition(star));
            Place(_stackColumn, 0, 0, 1, 1);
            Place(_firstSplitter, 0, 1, 1, 1);
            Place(_variablesColumn, 0, 2, 1, 1);
            Place(_secondSplitter, 0, 3, 1, 1);
            Place(_watchColumn, 0, 4, 1, 1);
        }
    }

    private void Place(Control control, int row, int column, int rowSpan, int columnSpan)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Grid.SetRowSpan(control, rowSpan);
        Grid.SetColumnSpan(control, columnSpan);
        _layout.Children.Add(control);
    }
}
