using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Navigation;

/// <summary>
/// The quick file picker (Command+P): a popup over the editor with one text box and the matching file names of the
/// workspace it was opened on, best match first, at most <see cref="FileQueryController.MaxResults"/>. The workspace's
/// files are listed once, in the background, when the picker opens; each keystroke ranks that list in memory. A change
/// to the workspace's files while the picker is open starts a new listing, and the previous one stays in use until the
/// new one is complete. Up and Down move the selection, Enter opens the selected file and closes, Escape closes without
/// opening. Closing stops the listing and gives the keyboard back to the editor.
/// </summary>
internal sealed class QuickOpenPopup : Popup
{
    private readonly GerrisEngine _engine;
    private readonly NavigationController _navigation;
    private readonly CodeEditor _editor;
    private readonly FileQueryController _query;
    private readonly DispatcherTimer _progress = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Action<IReadOnlyList<FileChange>> _onFilesChanged;
    private List<WorkspacePath> _matches = [];
    private Workspace? _workspace;

    /// <summary>The last complete listing; queries rank it. Null until the first listing completes.</summary>
    private FileListing? _shown;

    /// <summary>The newest listing, still walking or waiting to replace <see cref="_shown"/>.</summary>
    private FileListing? _latest;

    /// <summary>The query text of the result on screen, or null while a query is in flight.</summary>
    private string? _published;

    public QuickOpenPopup(GerrisEngine engine, NavigationController navigation, CodeEditor editor)
    {
        Avalonia.Automation.AutomationProperties.SetName(Input, "Go to file");
        _engine = engine;
        _navigation = navigation;
        _editor = editor;
        _query = new FileQueryController((text, token) => SearchAsync(text, token));
        _query.Changed += OnResults;
        _onFilesChanged = _ => Dispatcher.UIThread.Post(OnWorkspaceChanged);
        _progress.Tick += OnProgressTick;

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
        Input.TextChanged += (_, _) => RunQuery(Input.Text ?? string.Empty);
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

    /// <summary>How many file walks this picker has started; one per open, and one per workspace change while open.</summary>
    internal int ListingsStarted { get; private set; }

    /// <summary>The listing that queries currently rank, or null while closed.</summary>
    internal FileListing? CurrentListing => _shown ?? _latest;

    /// <summary>True when no listing is replacing the current one and the result on screen belongs to the text in the box.</summary>
    internal bool IsSettled => _latest is null && _published == (Input.Text ?? string.Empty);

    /// <summary>Styles written for popups apply to this one.</summary>
    protected override Type StyleKeyOverride => typeof(Popup);

    /// <summary>Opens the picker, empty, with the keyboard in its text box. Does nothing while no workspace is open.</summary>
    public void ShowPicker()
    {
        if (_engine.Workspaces.Current is not { } workspace)
        {
            return;
        }

        if (IsOpen)
        {
            Close();
        }

        _workspace = workspace;
        workspace.FilesChanged += _onFilesChanged;
        StartListing(workspace);
        Input.Text = string.Empty;
        RunQuery(string.Empty);
        Open();
        Input.Focus();
    }

    /// <summary>Starts a listing of <paramref name="workspace"/>, stopping the newest listing it replaces.</summary>
    private void StartListing(Workspace workspace)
    {
        _latest?.Dispose();
        _latest = new FileListing(workspace);
        ListingsStarted++;
        if (!_progress.IsEnabled)
        {
            _progress.Start();
        }
    }

    /// <summary>A change to the workspace's files: relist, keeping the current listing on screen until the new one is complete.</summary>
    private void OnWorkspaceChanged()
    {
        if (IsOpen && _workspace is { } workspace)
        {
            StartListing(workspace);
        }
    }

    /// <summary>Runs on the UI thread while a listing is walking, and once more when it completes, so results follow the files found.</summary>
    private void OnProgressTick(object? sender, EventArgs e)
    {
        if (_latest is not { } latest)
        {
            _progress.Stop();
            return;
        }

        if (latest.IsFinished)
        {
            _shown?.Dispose();
            _shown = latest;
            _latest = null;
            _progress.Stop();
            RunQuery(Input.Text ?? string.Empty);
        }
        else if (_shown is null)
        {
            RunQuery(Input.Text ?? string.Empty);
        }
    }

    /// <summary>Starts a query for <paramref name="text"/>; the result on screen no longer belongs to the text until it publishes.</summary>
    private void RunQuery(string text)
    {
        _published = null;
        _query.Update(text);
    }

    private Task<OperationResult<FileNameSearchResult>> SearchAsync(string text, CancellationToken token)
    {
        // The listing is read on the UI thread, where queries start; only the ranking runs on the pool.
        if (CurrentListing is not { } listing)
        {
            return Task.FromResult(OperationResult<FileNameSearchResult>.Failure(ErrorCodes.InvalidState, "No workspace is open."));
        }

        var chunks = listing.Snapshot();
        return Task.Run(() => FileNameRanking.Rank(chunks.SelectMany(chunk => chunk), new FileNameQuery(text), FileQueryController.MaxResults, token), token);
    }

    private void OnResults(FileQueryResult result)
    {
        _published = result.Query;
        _matches = result.Matches.Select(match => match.Path).ToList();
        Results.ItemsSource = _matches.Select(path => path.Value).ToList();
        Results.SelectedIndex = _matches.Count > 0 ? 0 : -1;

        if (result.Error is not null)
        {
            ShowStatus(result.Error.Message);
        }
        else if (_shown is null)
        {
            ShowStatus("Listing files…");
        }
        else if (_shown.IsTruncated)
        {
            ShowStatus($"Only the first {FileListing.MaxFiles} files are listed; keep typing to narrow the list.");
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

    /// <summary>
    /// Runs for every close, light dismiss included: the query in flight is dropped, the listing is stopped, the workspace's
    /// change notifications are released, and the keyboard goes back to the editor.
    /// </summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        _query.Cancel();
        _progress.Stop();
        if (_workspace is { } workspace)
        {
            workspace.FilesChanged -= _onFilesChanged;
        }

        _workspace = null;
        _latest?.Dispose();
        _shown?.Dispose();
        _latest = null;
        _shown = null;
        _published = null;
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
