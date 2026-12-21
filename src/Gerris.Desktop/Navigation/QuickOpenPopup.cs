using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Navigation;

/// <summary>
/// The quick file picker (Command+P): a popup over the editor with one text box and the matching file names of the
/// open workspace, best match first, at most <see cref="FileQueryController.MaxResults"/>. Typing runs a new query and
/// cancels the one before it. Up and Down move the selection, Enter opens the selected file and closes, Escape closes
/// without opening. Closing gives the keyboard back to the editor.
/// </summary>
internal sealed class QuickOpenPopup : Popup
{
    private readonly GerrisEngine _engine;
    private readonly NavigationController _navigation;
    private readonly CodeEditor _editor;
    private readonly FileQueryController _query;
    private List<WorkspacePath> _matches = [];

    public QuickOpenPopup(GerrisEngine engine, NavigationController navigation, CodeEditor editor)
    {
        Avalonia.Automation.AutomationProperties.SetName(Input, "Go to file");
        _engine = engine;
        _navigation = navigation;
        _editor = editor;
        _query = new FileQueryController((text, token) => SearchAsync(text, token));
        _query.Changed += OnResults;

        Child = new FlyoutPresenter { Content = new StackPanel { Spacing = 6, Children = { Input, Results, Status } } };
        PlacementTarget = editor;
        Placement = PlacementMode.AnchorAndGravity;
        PlacementAnchor = PopupAnchor.Top;
        PlacementGravity = PopupGravity.Bottom;
        VerticalOffset = 4;
        ShouldUseOverlayLayer = true;
        IsLightDismissEnabled = true;

        // Tunnel: the picker's keys are its own before the text box or anything around it interprets them.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Input.TextChanged += (_, _) => _query.Update(Input.Text ?? string.Empty);
        Results.AddHandler(InputElement.TappedEvent, OnResultTapped, RoutingStrategies.Bubble);
        Closed += OnClosed;

        // The box joins the visual tree when the popup's content is laid out, which is after Open returns.
        Input.AttachedToVisualTree += (_, _) => Input.Focus();
    }

    /// <summary>Where the file name is typed.</summary>
    public TextBox Input { get; } = new() { PlaceholderText = "Go to file", MinWidth = 360 };

    /// <summary>The matching file names, best match first; the selected one is opened by Enter.</summary>
    public ListBox Results { get; } = new() { MaxHeight = 280, MinWidth = 360 };

    /// <summary>Why the list is empty or incomplete; hidden while there is nothing to say.</summary>
    public TextBlock Status { get; } = new()
    {
        IsVisible = false,
        Foreground = Brushes.IndianRed,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 360,
    };

    /// <summary>Styles written for popups apply to this one.</summary>
    protected override Type StyleKeyOverride => typeof(Popup);

    /// <summary>Opens the picker, empty, with the keyboard in its text box. Does nothing while no workspace is open.</summary>
    public void ShowPicker()
    {
        if (_engine.Workspaces.Current is null)
        {
            return;
        }

        Input.Text = string.Empty;
        _query.Update(string.Empty);
        Open();
        Input.Focus();
    }

    private Task<OperationResult<FileNameSearchResult>> SearchAsync(string text, CancellationToken token)
    {
        // Read on the UI thread, where queries start; only the walk itself runs on the pool.
        if (_engine.Workspaces.Current is not { } workspace)
        {
            return Task.FromResult(OperationResult<FileNameSearchResult>.Failure(ErrorCodes.InvalidState, "No workspace is open."));
        }

        return Task.Run(() => workspace.Search.FindFiles(new FileNameQuery(text), FileQueryController.MaxResults, token), token);
    }

    private void OnResults(FileQueryResult result)
    {
        _matches = result.Matches.Select(match => match.Path).ToList();
        Results.ItemsSource = _matches.Select(path => path.Value).ToList();
        Results.SelectedIndex = _matches.Count > 0 ? 0 : -1;

        if (result.Error is not null)
        {
            ShowStatus(result.Error.Message);
        }
        else if (string.IsNullOrWhiteSpace(result.Query))
        {
            ShowStatus(null);
        }
        else if (_matches.Count == 0)
        {
            ShowStatus("No matching files.");
        }
        else if (result.Truncated)
        {
            ShowStatus($"Showing the first {FileQueryController.MaxResults} matches; keep typing to narrow the list.");
        }
        else
        {
            ShowStatus(null);
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                OpenSelected();
                break;
            case Key.Escape:
                e.Handled = true;
                Dismiss();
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

    private void MoveSelection(int delta)
    {
        if (_matches.Count == 0)
        {
            return;
        }

        Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + delta, 0, _matches.Count - 1);
    }

    private void OpenSelected()
    {
        if (Results.SelectedIndex < 0 || Results.SelectedIndex >= _matches.Count)
        {
            ShowStatus("No file to open.");
            return;
        }

        var opened = _navigation.OpenNewLocation(_matches[Results.SelectedIndex]);
        if (opened.Error is { } error)
        {
            ShowStatus(error.Message);
            return;
        }

        Dismiss();
    }

    private void Dismiss() => Close();

    /// <summary>Runs for every close, light dismiss included: the query in flight is dropped and the keyboard goes back to the editor.</summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        _query.Cancel();
        _editor.TextArea.Focus();
    }

    /// <summary>A click on a result row opens that file, as Enter does for the selected row.</summary>
    private void OnResultTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<ListBoxItem>() is { } item)
        {
            Results.SelectedIndex = Results.IndexFromContainer(item);
            OpenSelected();
        }
    }

    private void ShowStatus(string? message)
    {
        Status.Text = message;
        Status.IsVisible = message is not null;
    }
}
