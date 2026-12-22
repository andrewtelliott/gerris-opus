using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Core.Results;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Explorer;

/// <summary>
/// The explorer pane: the open workspace's tree, listed one folder at a time on demand.
/// Opening a workspace lists only its root. Expanding a folder lists that folder. Listings run off the UI thread;
/// a result is applied only if its folder is still expanded, its listing is still the latest, and the workspace is still current.
/// Folders are paged (<see cref="PageSize"/>) with a "Load more…" row. Watcher changes refresh only the loaded folders they touch.
/// Enter or double-click opens a file through <see cref="EditorTabs"/>.
/// </summary>
internal sealed class ExplorerTree : DockPanel
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    /// <summary>Entries read per page; a folder with more shows a "Load more…" row. Settable internally so tests can page small folders.</summary>
    internal int PageSize { get; set; } = 500;

    private readonly GerrisEngine _engine;
    private readonly EditorTabs _tabs;
    private readonly CodeEditor _editor;
    private readonly ObservableCollection<ExplorerRow> _rows = [];
    private readonly Dictionary<string, TreeNode> _registered = [];
    private readonly List<Task> _pending = [];
    private readonly TextBlock _notice;
    private readonly ListBox _list;
    private Workspace? _workspace;
    private TreeNode? _root;
    private Workspace? _watched;
    private Action<IReadOnlyList<FileChange>>? _onBatch;

    /// <summary>Creates the explorer bound to the engine's current workspace.</summary>
    /// <param name="engine">The engine whose workspace is shown.</param>
    /// <param name="tabs">Receives file activations.</param>
    /// <param name="editor">Receives focus after a file opens.</param>
    public ExplorerTree(GerrisEngine engine, EditorTabs tabs, CodeEditor editor)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(tabs);
        ArgumentNullException.ThrowIfNull(editor);
        _engine = engine;
        _tabs = tabs;
        _editor = editor;
        _notice = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(4, 2) };
        _list = new ListBox
        {
            ItemsSource = _rows,
            ItemTemplate = new FuncDataTemplate<ExplorerRow>(static (row, _) => RowView(row)),
            SelectionMode = SelectionMode.Single,
            Background = Brushes.Transparent,
        };
        // handledEventsToo: the list's own arrow handling would otherwise mark Right and Left as handled before the explorer sees them.
        _list.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        _list.DoubleTapped += (_, _) =>
        {
            if (_list.SelectedItem is ExplorerRow row)
            {
                Activate(row);
            }
        };
        DockPanel.SetDock(_notice, Dock.Top);
        Children.Add(_notice);
        Children.Add(_list);
        engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        ShowWorkspace(engine.Workspaces.Current);
    }

    /// <summary>Gets the visible rows, top to bottom.</summary>
    internal IReadOnlyList<ExplorerRow> Rows => _rows;

    /// <summary>Gets the list control that displays <see cref="Rows"/>.</summary>
    internal ListBox List => _list;

    /// <summary>Gets the number of folder listings started since the tree was created; a measure of what was traversed.</summary>
    internal int ListingCount { get; private set; }

    /// <summary>Raised on the UI thread after each watcher batch has been applied.</summary>
    internal event Action? BatchApplied;

    /// <summary>Stops watching, unsubscribes from workspace changes and drops all rows. Called when the shell closes.</summary>
    public void Detach()
    {
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
        ShowWorkspace(null);
    }

    /// <summary>Completes when every listing started so far has been applied or dropped.</summary>
    internal async Task Settle()
    {
        Task[] busy;
        while ((busy = _pending.Where(t => !t.IsCompleted).ToArray()).Length > 0)
        {
            await Task.WhenAll(busy);
        }
    }

    /// <summary>Applies a watcher batch: refreshes each loaded folder that a change touches. Must run on the UI thread.</summary>
    /// <param name="batch">The changes reported by the watcher.</param>
    internal void ApplyBatch(IReadOnlyList<FileChange> batch)
    {
        if (_root is null)
        {
            return;
        }

        if (batch.Any(change => change.Kind == FileChangeKind.Rescan))
        {
            foreach (var node in _registered.Values.ToList())
            {
                Refresh(node);
            }
        }
        else
        {
            var parents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in batch)
            {
                parents.Add(change.Path.Parent.Value);
                if (change.OldPath is { } old)
                {
                    parents.Add(old.Parent.Value);
                }
            }

            foreach (var key in parents)
            {
                if (_registered.TryGetValue(key, out var node))
                {
                    Refresh(node);
                }
            }
        }

        BatchApplied?.Invoke();
    }

    /// <summary>Acts on a row as Enter does: toggles a folder, opens a file, or loads the next page.</summary>
    /// <param name="row">The row to act on; must be a current row.</param>
    internal void Activate(ExplorerRow row)
    {
        switch (row.Kind)
        {
            case RowKind.LoadMore when row.Node.Cursor is { } cursor:
                Start(row.Node, cursor);
                break;
            case RowKind.Entry when row.Node.IsDirectory:
                if (row.Node.Expanded)
                {
                    Collapse(row.Node);
                }
                else
                {
                    Expand(row.Node);
                }

                break;
            case RowKind.Entry:
                OpenFile(row.Node);
                break;
        }
    }

    private void OnWorkspaceChanged(Workspace? _)
    {
        if (_dispatcher.CheckAccess())
        {
            ShowWorkspace(_engine.Workspaces.Current);
        }
        else
        {
            _dispatcher.Post(() => ShowWorkspace(_engine.Workspaces.Current));
        }
    }

    private void ShowWorkspace(Workspace? workspace)
    {
        StopWatching();
        foreach (var node in _registered.Values)
        {
            node.Generation++;
        }

        _registered.Clear();
        _rows.Clear();
        _root = null;
        _workspace = workspace;
        SetNotice(null);
        if (workspace is null)
        {
            return;
        }

        _root = new TreeNode(WorkspacePath.Root, isDirectory: true, depth: -1) { Expanded = true };
        _registered[_root.Key] = _root;
        if (workspace.ExternalChanges is not null)
        {
            StartWatching(workspace);
        }
        else if (workspace.WatchError is { } error)
        {
            SetNotice($"Changes on disk are not shown: {error.Message}");
        }

        Start(_root, null);
    }

    private void StartWatching(Workspace workspace)
    {
        _watched = workspace;
        _onBatch = batch => _dispatcher.Post(() =>
        {
            if (ReferenceEquals(workspace, _workspace))
            {
                ApplyBatch(batch);
            }
        });
        workspace.FilesChanged += _onBatch;
    }

    private void StopWatching()
    {
        if (_watched is { } watched && _onBatch is { } handler)
        {
            watched.FilesChanged -= handler;
        }

        _watched = null;
        _onBatch = null;
    }

    private void SetNotice(string? message)
    {
        _notice.Text = message;
        _notice.IsVisible = message is not null;
    }

    private void Expand(TreeNode node)
    {
        node.Expanded = true;
        _registered[node.Key] = node;
        UpdateRow(node);
        Start(node, null);
    }

    private void Collapse(TreeNode node)
    {
        Unregister(node);
        node.Expanded = false;
        node.Children = null;
        node.Cursor = null;
        node.Status = null;
        UpdateRow(node);
        Replace(node);
    }

    /// <summary>Re-lists a loaded folder as many entries as it had loaded, so extra pages are not lost.</summary>
    private void Refresh(TreeNode node)
    {
        if (node.Children is { } children)
        {
            Start(node, null, children.Count);
        }
    }

    /// <summary>
    /// Starts a listing off the UI thread: one page from <paramref name="cursor"/>, or, when <paramref name="atLeast"/> is positive,
    /// as many pages as needed to read at least that many entries. Shows a Loading line when the folder has no children yet or the page is a continuation.
    /// </summary>
    private void Start(TreeNode node, string? cursor, int atLeast = 0)
    {
        var workspace = _workspace!;
        var generation = ++node.Generation;
        ListingCount++;
        if (cursor is not null || node.Children is null)
        {
            node.Status = StatusRow(node, "Loading…", isError: false);
            Replace(node);
        }

        var files = workspace.Files;
        var path = node.Key;
        var pageSize = PageSize;
        var listing = Task.Run(() => ListPages(files, path, pageSize, cursor, atLeast));
        _pending.RemoveAll(t => t.IsCompleted);
        _pending.Add(ApplyListing(workspace, node, generation, cursor, listing));
    }

    /// <summary>Reads pages from <paramref name="cursor"/> until the folder ends or at least <paramref name="atLeast"/> entries are read.</summary>
    private static OperationResult<FilePage> ListPages(WorkspaceFiles files, string path, int pageSize, string? cursor, int atLeast)
    {
        var entries = new List<FileEntry>();
        var next = cursor;
        do
        {
            var page = files.ListPage(path, pageSize, next);
            if (!page.IsSuccess)
            {
                return page.Error;
            }

            entries.AddRange(page.Value.Entries);
            next = page.Value.NextCursor;
        }
        while (next is not null && entries.Count < atLeast);

        return OperationResult.Success(new FilePage(entries, next));
    }

    private async Task ApplyListing(Workspace workspace, TreeNode node, int generation, string? cursor, Task<OperationResult<FilePage>> listing)
    {
        var result = await listing;
        if (ReferenceEquals(workspace, _workspace) && node.Generation == generation && IsAttached(node))
        {
            Apply(node, result, cursor is null);
        }
    }

    private void Apply(TreeNode node, OperationResult<FilePage> result, bool first)
    {
        node.Status = null;
        if (!result.IsSuccess)
        {
            node.Status = StatusRow(node, $"Cannot list: {result.Error.Message}", isError: true);
            Replace(node);
            return;
        }

        var page = result.Value;
        if (first)
        {
            node.Children = Merge(node, page.Entries);
        }
        else
        {
            foreach (var entry in page.Entries)
            {
                node.Children!.Add(Child(node, entry.Path, entry.Kind == FileEntryKind.Directory));
            }
        }

        node.Cursor = page.NextCursor;
        Replace(node);
    }

    /// <summary>
    /// Builds the children for a fresh first page, reusing existing nodes by name and kind so expanded subfolders stay expanded.
    /// Nodes that disappeared are unregistered.
    /// </summary>
    private List<TreeNode> Merge(TreeNode parent, IReadOnlyList<FileEntry> entries)
    {
        var previous = parent.Children is null
            ? new Dictionary<(string, bool), TreeNode>()
            : parent.Children.ToDictionary(child => (child.Name, child.IsDirectory));
        var merged = new List<TreeNode>(entries.Count);
        foreach (var entry in entries)
        {
            var isDirectory = entry.Kind == FileEntryKind.Directory;
            merged.Add(previous.Remove((entry.Name, isDirectory), out var kept)
                ? kept
                : Child(parent, entry.Path, isDirectory));
        }

        foreach (var gone in previous.Values)
        {
            Unregister(gone);
        }

        return merged;
    }

    private static TreeNode Child(TreeNode parent, WorkspacePath path, bool isDirectory)
    {
        var node = new TreeNode(path, isDirectory, parent.Depth + 1);
        node.Row = EntryRow(node);
        return node;
    }

    /// <summary>Unregisters a node and its listed descendants and bumps their generations, dropping any listing still in flight.</summary>
    private void Unregister(TreeNode node)
    {
        if (_registered.TryGetValue(node.Key, out var attached) && ReferenceEquals(attached, node))
        {
            _registered.Remove(node.Key);
        }

        node.Generation++;
        if (node.Children is { } children)
        {
            foreach (var child in children)
            {
                Unregister(child);
            }
        }
    }

    private bool IsAttached(TreeNode node) =>
        _registered.TryGetValue(node.Key, out var attached) && ReferenceEquals(attached, node);

    private void OpenFile(TreeNode node)
    {
        var opened = _tabs.Open(node.Key);
        node.OpenError = opened.IsSuccess ? null : opened.Error.Message;
        UpdateRow(node);
        if (opened.IsSuccess)
        {
            _editor.TextArea.Focus();
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_list.SelectedItem is not ExplorerRow row)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                Activate(row);
                break;
            case Key.Right when row.Kind == RowKind.Entry && row.Node.IsDirectory && !row.Node.Expanded:
                Expand(row.Node);
                KeepKeyboardOn(row.Node);
                break;
            case Key.Left when row.Kind == RowKind.Entry && row.Node.IsDirectory && row.Node.Expanded:
                Collapse(row.Node);
                KeepKeyboardOn(row.Node);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Rebuilding a node's row replaces its item container and drops the keyboard focus; this reselects the new row and
    /// returns the focus to its container once the list has realised it.
    /// </summary>
    private void KeepKeyboardOn(TreeNode node)
    {
        _list.SelectedItem = node.Row;
        _dispatcher.Post(() => _list.ContainerFromIndex(_list.SelectedIndex)?.Focus());
    }

    /// <summary>Replaces a node's own row with a rebuilt one, keeping its place in the list.</summary>
    private void UpdateRow(TreeNode node)
    {
        var index = _rows.IndexOf(node.Row!);
        node.Row = EntryRow(node);
        _rows[index] = node.Row;
    }

    /// <summary>
    /// Replaces the rows under a node with the rows flattened from its current state, touching only the difference:
    /// rows still present keep their object and place (so selection and focus survive), stale rows are removed, new rows inserted.
    /// Rows under a node are the following rows with a greater depth.
    /// </summary>
    private void Replace(TreeNode node)
    {
        var start = node.Row is null ? -1 : _rows.IndexOf(node.Row);
        var end = start + 1;
        while (end < _rows.Count && _rows[end].Depth > node.Depth)
        {
            end++;
        }

        var fresh = new List<ExplorerRow>();
        Flatten(node, fresh);
        var keep = new HashSet<ExplorerRow>(fresh);
        for (var i = end - 1; i > start; i--)
        {
            if (!keep.Contains(_rows[i]))
            {
                _rows.RemoveAt(i);
            }
        }

        for (var i = 0; i < fresh.Count; i++)
        {
            var at = start + 1 + i;
            if (at < _rows.Count && ReferenceEquals(_rows[at], fresh[i]))
            {
                continue;
            }

            var moved = _rows.IndexOf(fresh[i]);
            if (moved >= 0)
            {
                _rows.RemoveAt(moved);
            }

            _rows.Insert(at, fresh[i]);
        }
    }

    private static void Flatten(TreeNode node, List<ExplorerRow> into)
    {
        if (node.Children is { } children)
        {
            foreach (var child in children)
            {
                into.Add(child.Row!);
                if (child.Expanded)
                {
                    Flatten(child, into);
                }
            }
        }

        if (node.Status is { } status)
        {
            into.Add(status);
        }
        else if (node.Children is not null && node.Cursor is not null)
        {
            into.Add(node.MoreRow ??= new ExplorerRow(RowKind.LoadMore, node, node.Depth + 1, "Load more…"));
        }
    }

    private static ExplorerRow EntryRow(TreeNode node)
    {
        var text = node.Name + (node.OpenError is null ? string.Empty : " — " + node.OpenError);
        return new ExplorerRow(RowKind.Entry, node, node.Depth, text, isError: node.OpenError is not null);
    }

    private static ExplorerRow StatusRow(TreeNode node, string text, bool isError) =>
        new(RowKind.Status, node, node.Depth + 1, text, isError);

    private static Control? RowView(ExplorerRow? row)
    {
        if (row is null)
        {
            return null;
        }

        var text = new TextBlock
        {
            Text = row.Text,
            Margin = new Thickness(4, 1, 4, 1),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (row.IsError)
        {
            // Set only here: a null foreground would not mean the theme's colour but no paint at all.
            text.Foreground = Brushes.IndianRed;
        }

        // A fixed-width arrow column on every row keeps file and folder names aligned; only folders draw an arrow.
        var arrow = new TextBlock
        {
            Text = row.Kind == RowKind.Entry && row.Node.IsDirectory ? (row.Node.Expanded ? "▾" : "▸") : string.Empty,
            Width = 12,
            FontSize = 10,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        DockPanel.SetDock(arrow, Dock.Left);
        return new DockPanel
        {
            Margin = new Thickness(Math.Max(row.Depth, 0) * 12 + 4, 0, 0, 0),
            Children = { arrow, text },
        };
    }
}
