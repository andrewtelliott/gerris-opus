using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;
using Gerris.Engine;

namespace Gerris.Desktop.Shell;

/// <summary>What the user decided about closing a tab whose document has unsaved changes.</summary>
internal enum CloseDecision
{
    Save,
    Discard,
    Cancel,
}

/// <summary>
/// One open document in the tab strip. It holds no text: title and dirty marker are read from the shared
/// <see cref="OpenDocument"/>, on the UI thread, whenever the core reports a change.
/// </summary>
internal sealed class EditorTab
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly TextBlock _title = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _dirtyMarker = new()
    {
        Text = "●",
        FontSize = 9,
        Margin = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal EditorTab(OpenDocument open)
    {
        Open = open;
        CloseButton = new Button
        {
            Content = "×",
            Padding = new Thickness(5, 0),
            Margin = new Thickness(4, 0, 0, 0),
            MinWidth = 0,
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderThickness = default,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(CloseButton, "Close");
        Avalonia.Automation.AutomationProperties.SetName(CloseButton, "Close tab");

        // The theme sizes tab headers for page-level tabs; a document tab is a compact single line.
        Header = new TabStripItem
        {
            Tag = this,
            FontSize = 12,
            MinHeight = 30,
            Padding = new Thickness(10, 0, 4, 0),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { _title, _dirtyMarker, CloseButton } },
        };

        // Subscribed before the first read: a flip in between only posts one more refresh.
        open.Document.DirtyChanged += OnDirtyChanged;
        Refresh();
    }

    public OpenDocument Open { get; }

    public Document Document => Open.Document;

    /// <summary>The file name; the header's tooltip carries the workspace path.</summary>
    public string Title => _title.Text ?? string.Empty;

    /// <summary>The document's dirty state as the tab currently shows it.</summary>
    public bool IsDirty { get; private set; }

    /// <summary>The tab's item in the strip.</summary>
    public TabStripItem Header { get; }

    public Control DirtyMarker => _dirtyMarker;

    public Button CloseButton { get; }

    /// <summary>Where the caret was when the tab was last left; restored when it is shown again.</summary>
    internal TextSelection Selection { get; set; }

    /// <summary>True while a close of this tab is waiting for the user's decision.</summary>
    internal bool IsClosing { get; set; }

    /// <summary>Re-reads title and dirty state from the core. UI thread only.</summary>
    internal void Refresh()
    {
        // Save-as moves the document to another path; the location is replaced as a whole, so this read is consistent.
        var path = Open.Location.Relative;
        _title.Text = path.Name;
        ToolTip.SetTip(Header, path.Value);
        IsDirty = Document.IsDirty;
        _dirtyMarker.IsVisible = IsDirty;
    }

    internal void Release() => Document.DirtyChanged -= OnDirtyChanged;

    /// <summary>
    /// The core raises this on whichever thread changed the document, under the document's write lock: nothing is
    /// done here but the hop to the UI thread, which then reads the state that is current by then.
    /// </summary>
    private void OnDirtyChanged(bool dirty) => _dispatcher.Post(Refresh);
}

/// <summary>
/// The tab strip above the editor: one tab per open document, and the active tab decides which document the one
/// <see cref="CodeEditor"/> shows. Documents are opened and closed through the workspace's
/// <see cref="DocumentRegistry"/> only, so a tab is a view of a document every other client (MCP) shares: its dirty
/// marker follows the core document, and a document another client closes loses its tab. UI thread only.
/// </summary>
internal sealed class EditorTabs : Decorator
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly GerrisEngine _engine;
    private readonly CodeEditor _editor;
    private readonly List<EditorTab> _tabs = [];
    private readonly TabStrip _strip = new()
    {
        // One row that scrolls instead of wrapping: more tabs never take height from the editor.
        ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal }),
    };

    /// <summary>The registry whose closes are being followed: the one the tabs' documents belong to.</summary>
    private DocumentRegistry? _documents;
    private int _reconcileQueued;

    public EditorTabs(GerrisEngine engine, CodeEditor editor)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(editor);
        _engine = engine;
        _editor = editor;
        _strip.SelectionChanged += OnStripSelectionChanged;
        _strip.AddHandler(PointerReleasedEvent, OnStripPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        Child = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _strip,
        };
    }

    /// <summary>
    /// Asked before a tab with unsaved changes closes. Until the close dialog exists (G-080) nobody can be asked,
    /// so the default keeps the tab: unsaved changes are never dropped without a decision.
    /// </summary>
    public Func<Document, Task<CloseDecision>> ConfirmClose { get; set; } = static _ => Task.FromResult(CloseDecision.Cancel);

    /// <summary>Raised when the user picks another tab in the strip, before the editor switches away from the active one.</summary>
    public event Action? UserActivating;

    /// <summary>Raised after the shown tab changed and the editor shows its document (null when none is shown).</summary>
    public event Action? ActiveChanged;

    /// <summary>The tabs in strip order.</summary>
    public IReadOnlyList<EditorTab> Tabs => _tabs;

    /// <summary>The tab whose document the editor shows; null when no tab is open.</summary>
    public EditorTab? Active { get; private set; }

    /// <summary>
    /// Opens <paramref name="path"/> in the workspace and activates its tab. A document that is already open, under
    /// any spelling of its path, keeps its one tab; a document that was closed and is opened again gets a new one.
    /// </summary>
    public OperationResult<EditorTab> Open(string path)
    {
        _dispatcher.VerifyAccess();
        if (_engine.Workspaces.Current is not { } workspace)
        {
            return OperationResult<EditorTab>.Failure(ErrorCodes.InvalidState, "No workspace is open.");
        }

        // Followed before the open: a close by another client right after it is not missed.
        Follow(workspace.Documents);
        var opened = workspace.Documents.Open(path);
        if (!opened.IsSuccess)
        {
            return OperationResult<EditorTab>.Failure(opened.Error);
        }

        // A close whose notification is still on its way must not leave the reopened file with two tabs.
        Reconcile();
        var tab = _tabs.Find(candidate => ReferenceEquals(candidate.Open, opened.Value)) ?? Add(opened.Value);
        Show(tab);
        return OperationResult.Success(tab);
    }

    public void Activate(EditorTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        _dispatcher.VerifyAccess();
        if (_tabs.Contains(tab))
        {
            Show(tab);
        }
    }

    /// <summary>
    /// Closes <paramref name="tab"/> and its document with the core's close semantics. A clean document closes at
    /// once. For a dirty one <see cref="ConfirmClose"/> decides: save then close, discard, or cancel
    /// (<c>cancelled</c>; tab, document and changes stay). A failed save keeps the tab and returns the save's error.
    /// The dirty check is the core's atomic one, so an edit arriving while the tab closes is never dropped unasked.
    /// When the active tab closes, the tab to its right (else to its left) becomes active.
    /// </summary>
    public async Task<OperationResult<Unit>> CloseAsync(EditorTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        _dispatcher.VerifyAccess();
        if (tab.IsClosing)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, $"'{tab.Title}' is already being closed.");
        }

        tab.IsClosing = true;
        try
        {
            var policy = DirtyClosePolicy.Reject;

            // Re-checked after every prompt: meanwhile another client may have closed the document, or reopened the file.
            while (_tabs.Contains(tab) && _documents is { } documents && ReferenceEquals(documents.Find(tab.Open.Id), tab.Open))
            {
                var closed = documents.Close(tab.Open.Id, policy);
                if (closed.IsSuccess || closed.Error.Code == ErrorCodes.NotFound)
                {
                    break;
                }

                if (!IsUnsavedChanges(closed.Error))
                {
                    return closed;
                }

                switch (await ConfirmClose(tab.Document))
                {
                    case CloseDecision.Save:
                        policy = DirtyClosePolicy.Save;
                        break;
                    case CloseDecision.Discard:
                        policy = DirtyClosePolicy.Discard;
                        break;
                    default:
                        return OperationResult<Unit>.Failure(ErrorCodes.Cancelled, $"Closing '{tab.Title}' was cancelled.");
                }
            }

            Reconcile();
            return OperationResult.Success();
        }
        finally
        {
            tab.IsClosing = false;
        }
    }

    /// <summary>Stops following the core and drops every tab without closing its document (the window is going away).</summary>
    public void Detach()
    {
        Follow(null);
        foreach (var tab in _tabs)
        {
            tab.Release();
        }

        _tabs.Clear();
        Show(null);
        _strip.Items.Clear();
    }

    private static bool IsUnsavedChanges(OperationError error) =>
        error.Code == ErrorCodes.InvalidState && error.Details is { } details
        && details.TryGetValue("reason", out var reason) && reason == "unsaved_changes";

    private EditorTab Add(OpenDocument open)
    {
        var tab = new EditorTab(open);
        tab.CloseButton.Click += async (_, _) => await CloseAsync(tab);
        _tabs.Add(tab);
        _strip.Items.Add(tab.Header);
        return tab;
    }

    private void Follow(DocumentRegistry? documents)
    {
        if (ReferenceEquals(documents, _documents))
        {
            return;
        }

        if (_documents is { } left)
        {
            left.Closed -= OnDocumentClosed;
        }

        _documents = documents;
        if (documents is not null)
        {
            documents.Closed += OnDocumentClosed;
        }
    }

    /// <summary>
    /// Any client closes documents on any thread, and closing a workspace closes all of them in a row: one queued
    /// pass on the UI thread drops every tab whose document is gone.
    /// </summary>
    private void OnDocumentClosed(OpenDocument closed)
    {
        if (Interlocked.Exchange(ref _reconcileQueued, 1) == 0)
        {
            _dispatcher.Post(Reconcile);
        }
    }

    /// <summary>Drops the tabs of closed documents; if the active one is among them, its nearest surviving neighbor takes over.</summary>
    private void Reconcile()
    {
        Volatile.Write(ref _reconcileQueued, 0);
        var gone = _tabs.FindAll(tab => tab.Document.IsClosed);
        if (gone.Count == 0)
        {
            return;
        }

        var next = Active;
        if (next is not null && gone.Contains(next))
        {
            var index = _tabs.IndexOf(next);
            next = _tabs.Skip(index + 1).FirstOrDefault(tab => !gone.Contains(tab))
                ?? _tabs.Take(index).LastOrDefault(tab => !gone.Contains(tab));
        }

        // The model first, then the successor, then the strip: the strip never has to pick a selection of its own,
        // and whatever it reports while items leave is ignored for tabs that are no longer in the model.
        _tabs.RemoveAll(gone.Contains);
        Show(next);
        foreach (var tab in gone)
        {
            tab.Release();
            _strip.Items.Remove(tab.Header);
        }
    }

    /// <summary>Makes <paramref name="tab"/> the active one: the single place that decides what the editor shows.</summary>
    private void Show(EditorTab? tab)
    {
        if (ReferenceEquals(tab, Active))
        {
            return;
        }

        if (Active is { } previous && _editor.Session is { } leaving)
        {
            previous.Selection = leaving.Selection;
        }

        Active = tab;
        if (tab is null)
        {
            _editor.CloseDocument();
            ActiveChanged?.Invoke();
            return;
        }

        tab.Refresh();
        _strip.SelectedItem = tab.Header;
        _editor.Open(tab.Document, tab.Open.Mode);
        _editor.Session!.Language = tab.Open.Mode.AllowsExpensiveFeatures() ? _engine.Languages.Detect(tab.Open.Location.Relative.Value) : null;
        _editor.Session!.Select(tab.Selection);
        ActiveChanged?.Invoke();
    }

    /// <summary>Pointer and keyboard selection in the strip activates the selected tab.</summary>
    private void OnStripSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_strip.SelectedItem is TabStripItem { Tag: EditorTab tab } && _tabs.Contains(tab) && !ReferenceEquals(tab, Active))
        {
            UserActivating?.Invoke();
            Show(tab);
        }
    }

    /// <summary>A click in the strip is about a document: typing continues in the editor, not in the strip.</summary>
    private void OnStripPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (Active is not null)
        {
            _editor.TextArea.Focus();
        }
    }
}
