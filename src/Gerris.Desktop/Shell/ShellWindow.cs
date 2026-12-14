using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using Gerris.Core.Workspaces;
using Gerris.Engine;

namespace Gerris.Desktop.Shell;

/// <summary>
/// The main window: explorer pane on the left, editor area in the centre and a bottom panel under it, all in front
/// of the one shared <see cref="GerrisEngine"/>. The shell only reflects engine state; it opens no workspace and
/// starts no provider by itself.
/// </summary>
internal sealed class ShellWindow : Window
{
    private readonly GerrisEngine _engine;
    private readonly TextBlock _workspaceLabel = new() { Margin = new Thickness(12, 4), TextTrimming = TextTrimming.CharacterEllipsis };

    public ShellWindow(GerrisEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        Width = 1200;
        Height = 800;

        Editor = new TextEditor { IsReadOnly = true, ShowLineNumbers = true };
        ExplorerPane = Region("ExplorerPane", "EXPLORER", _workspaceLabel);
        EditorArea = new Panel { Name = "EditorArea", Children = { Editor } };
        BottomPanel = Region("BottomPanel", "OUTPUT", new Panel());

        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("260,*"),
            RowDefinitions = new RowDefinitions("*,200"),
        };
        Place(layout, ExplorerPane, column: 0, row: 0, rowSpan: 2);
        Place(layout, EditorArea, column: 1, row: 0);
        Place(layout, BottomPanel, column: 1, row: 1);
        Content = layout;

        engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        ShowWorkspace();
    }

    public Control ExplorerPane { get; }

    public Panel EditorArea { get; }

    public TextEditor Editor { get; }

    public Control BottomPanel { get; }

    protected override void OnClosed(EventArgs e)
    {
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
        base.OnClosed(e);
    }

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
