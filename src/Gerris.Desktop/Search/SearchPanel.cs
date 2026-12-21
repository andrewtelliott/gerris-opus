using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using System.Collections.ObjectModel;

namespace Gerris.Desktop.Search;

/// <summary>Where a search looks: every file in the workspace, or only the active document.</summary>
internal enum SearchScope
{
    Workspace,
    Document,
}

/// <summary>Where the panel is in a workspace search. A new search, a cancel or a scope change ends the previous run.</summary>
internal enum SearchState
{
    Idle,
    Searching,
    Done,
    Cancelled,
}

/// <summary>One line of results: a file header (<see cref="Range"/> null) or a match, which opens at <see cref="Range"/>.</summary>
public sealed record SearchRow(string Text, string? Path, TextRange? Range);

/// <summary>
/// G-090: the search panel in the bottom region. It searches the workspace or the active document, pages file results
/// in on request, opens a result at its exact match, and replaces only from a preview that is still current. Matching
/// and replacing are Core's; this panel only drives them and shows what they return.
/// </summary>
internal sealed class SearchPanel : DockPanel
{
    /// <summary>Files searched per page; "Show more" loads the next page.</summary>
    public const int FilesPerPage = 50;

    private readonly WorkspaceService _workspaces;
    private readonly EditorTabs _tabs;
    private readonly CodeEditor _editor;
    private CancellationTokenSource? _cts;
    private int _generation;
    private SearchQuery? _query;
    private string? _cursor;
    private StagedReplacement? _preview;
    private int _previewGeneration;

    public SearchPanel(WorkspaceService workspaces, EditorTabs tabs, CodeEditor editor)
    {
        ArgumentNullException.ThrowIfNull(workspaces);
        ArgumentNullException.ThrowIfNull(tabs);
        ArgumentNullException.ThrowIfNull(editor);
        _workspaces = workspaces;
        _tabs = tabs;
        _editor = editor;

        Scope = new ComboBox { ItemsSource = new[] { "Workspace", "Document" }, SelectedIndex = 0, MinWidth = 120 };
        Query = new TextBox { PlaceholderText = "Search", MinWidth = 160 };
        MatchCase = new CheckBox { Content = "Aa" };
        Regex = new CheckBox { Content = ".*" };
        SearchButton = new Button { Content = "Search" };
        CancelButton = new Button { Content = "Cancel", IsEnabled = false };
        Replacement = new TextBox { PlaceholderText = "Replace with", MinWidth = 160 };
        PreviewButton = new Button { Content = "Preview" };
        ApplyButton = new Button { Content = "Apply", IsEnabled = false };
        ShowMoreButton = new Button { Content = "Show more", IsEnabled = false };
        Message = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 4) };
        Status = new TextBlock { FontSize = 11, Margin = new Thickness(0, 4) };
        Rows = [];
        Results = new ListBox
        {
            ItemsSource = Rows,
            ItemTemplate = new FuncDataTemplate<SearchRow>((row, _) => new TextBlock
            {
                Text = row!.Text,
                FontWeight = row.Range is null ? FontWeight.SemiBold : FontWeight.Normal,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            }),
        };

        var searchBar = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(Scope, Dock.Left);
        DockPanel.SetDock(SearchButton, Dock.Right);
        DockPanel.SetDock(CancelButton, Dock.Right);
        DockPanel.SetDock(MatchCase, Dock.Right);
        DockPanel.SetDock(Regex, Dock.Right);
        searchBar.Children.Add(Scope);
        searchBar.Children.Add(SearchButton);
        searchBar.Children.Add(CancelButton);
        searchBar.Children.Add(MatchCase);
        searchBar.Children.Add(Regex);
        searchBar.Children.Add(Query);

        var replaceBar = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(PreviewButton, Dock.Right);
        DockPanel.SetDock(ApplyButton, Dock.Right);
        replaceBar.Children.Add(PreviewButton);
        replaceBar.Children.Add(ApplyButton);
        replaceBar.Children.Add(Replacement);

        var top = new StackPanel { Spacing = 4, Margin = new Thickness(8, 0) };
        top.Children.Add(searchBar);
        top.Children.Add(replaceBar);
        top.Children.Add(Message);
        DockPanel.SetDock(top, Dock.Top);

        DockPanel.SetDock(Status, Dock.Bottom);
        Status.Margin = new Thickness(8, 4);
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(8, 4) };
        DockPanel.SetDock(ShowMoreButton, Dock.Right);
        footer.Children.Add(ShowMoreButton);
        footer.Children.Add(Status);
        DockPanel.SetDock(footer, Dock.Bottom);

        Children.Add(top);
        Children.Add(footer);
        Children.Add(Results);

        Scope.SelectionChanged += (_, _) => { Cancel(); ClearResults(); DropPreview(); };
        Query.PropertyChanged += OnTextPropertyChanged;
        Replacement.PropertyChanged += OnTextPropertyChanged;
        MatchCase.IsCheckedChanged += (_, _) => DropPreview();
        Regex.IsCheckedChanged += (_, _) => DropPreview();
        SearchButton.Click += async (_, _) => await SearchAsync();
        CancelButton.Click += (_, _) => Cancel();
        ShowMoreButton.Click += async (_, _) => await ShowMoreAsync();
        PreviewButton.Click += async (_, _) => await PreviewAsync();
        ApplyButton.Click += async (_, _) => await ApplyAsync();
        Results.SelectionChanged += (_, _) => OpenSelected();
        Refresh();
    }

    public ComboBox Scope { get; }

    public TextBox Query { get; }

    public CheckBox MatchCase { get; }

    public CheckBox Regex { get; }

    public Button SearchButton { get; }

    public Button CancelButton { get; }

    public TextBox Replacement { get; }

    public Button PreviewButton { get; }

    /// <summary>Enabled only while a preview is current: it was made from the query and replacement now shown.</summary>
    public Button ApplyButton { get; }

    public Button ShowMoreButton { get; }

    /// <summary>Errors and conflicts: an invalid pattern, no open document, or a preview that went stale.</summary>
    public TextBlock Message { get; }

    public TextBlock Status { get; }

    public ListBox Results { get; }

    public ObservableCollection<SearchRow> Rows { get; }

    public SearchState State { get; private set; }

    /// <summary>True when the last page left files unsearched; <see cref="ShowMoreAsync"/> loads them.</summary>
    public bool HasMore => _cursor is not null;

    /// <summary>True when a preview is current and <see cref="ApplyAsync"/> would replace text.</summary>
    public bool CanApply => _preview is { } preview && preview.Query == CurrentQuery() && preview.Replacement == (Replacement.Text ?? string.Empty);

    /// <summary>Starts a search with the query shown. A pattern that does not compile is reported and nothing is searched.</summary>
    public async Task SearchAsync()
    {
        var query = CurrentQuery();
        var pattern = SearchPattern.Create(query);
        if (!pattern.IsSuccess)
        {
            ShowMessage(pattern.Error.Message);
            return;
        }

        Cancel();
        ClearResults();
        Message.Text = string.Empty;
        _query = query;
        var token = BeginRun();
        if (Scope.SelectedIndex == (int)SearchScope.Document)
        {
            SearchDocument(query, token);
            return;
        }

        await LoadPageAsync(query, token);
    }

    /// <summary>Loads the next page of workspace results, if the last page left files unsearched.</summary>
    public async Task ShowMoreAsync()
    {
        if (_query is null || _cursor is null || State == SearchState.Searching)
        {
            return;
        }

        await LoadPageAsync(_query, BeginRun());
    }

    /// <summary>Stops a pending search or page load: nothing more is added to the results.</summary>
    public void Cancel()
    {
        if (State != SearchState.Searching)
        {
            return;
        }

        _cts?.Cancel();
        _generation++;
        State = SearchState.Cancelled;
        Status.Text = "Search cancelled.";
        Refresh();
    }

    /// <summary>Stages a replacement of the query's matches and shows its size. Nothing is changed until <see cref="ApplyAsync"/>.</summary>
    public async Task PreviewAsync()
    {
        var query = CurrentQuery();
        var replacement = Replacement.Text ?? string.Empty;
        var pattern = SearchPattern.Create(query);
        if (!pattern.IsSuccess)
        {
            ShowMessage(pattern.Error.Message);
            return;
        }

        _previewGeneration++;
        DropPreview();
        var generation = _previewGeneration;
        if (Scope.SelectedIndex == (int)SearchScope.Document)
        {
            if (_editor.Session is not { } session)
            {
                ShowMessage("No document is open.");
                return;
            }

            var preview = DocumentReplace.Preview(session.Document, query, replacement);
            if (!preview.IsSuccess)
            {
                ShowMessage(preview.Error.Message);
                return;
            }

            _preview = StagedReplacement.ForDocument(query, replacement, session.Document, preview.Value);
            ShowMessage(_preview.Summary);
            Refresh();
            return;
        }

        if (_workspaces.Current is not { } workspace)
        {
            ShowMessage("No workspace is open.");
            return;
        }

        var staged = await Task.Run(() => WorkspaceReplacement.Stage(workspace, query, replacement));
        if (generation != _previewGeneration)
        {
            if (staged.IsSuccess)
            {
                staged.Value.Dispose();
            }

            return;
        }

        if (!staged.IsSuccess)
        {
            ShowMessage(staged.Error.Message);
            return;
        }

        _preview = StagedReplacement.ForWorkspace(query, replacement, staged.Value);
        ShowMessage(_preview.Summary);
        Refresh();
    }

    /// <summary>
    /// Replaces the previewed matches in memory; documents keep their unsaved changes. Does nothing without a current
    /// preview. A preview whose documents changed since it was made is rejected and discarded, and nothing is replaced.
    /// </summary>
    public async Task ApplyAsync()
    {
        if (_preview is not { } preview || !CanApply)
        {
            return;
        }

        _preview = null;
        var (error, summary) = preview.Commit();
        preview.Dispose();
        if (error is not null)
        {
            ShowMessage(error.Code == ErrorCodes.StaleVersion
                ? "The text changed after the preview. Preview again before applying."
                : error.Message);
            Refresh();
            return;
        }

        ShowMessage($"{summary} Documents keep their unsaved changes.");
        Refresh();
        await SearchAsync();
    }

    private SearchQuery CurrentQuery() => new(Query.Text ?? string.Empty, MatchCase.IsChecked == true, Regex.IsChecked == true);

    /// <summary>Ends the previous run and begins a new one; its results may only be applied while it stays current.</summary>
    private CancellationToken BeginRun()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _generation++;
        State = SearchState.Searching;
        Status.Text = "Searching…";
        Refresh();
        return _cts.Token;
    }

    private void SearchDocument(SearchQuery query, CancellationToken token)
    {
        if (_editor.Session is not { } session)
        {
            ShowMessage("No document is open.");
            State = SearchState.Idle;
            Refresh();
            return;
        }

        using var snapshot = session.Document.CaptureSnapshot();
        var found = TextSearch.FindAll(snapshot.Text, query, cancellationToken: token);
        if (token.IsCancellationRequested)
        {
            return;
        }

        if (!found.IsSuccess)
        {
            ShowMessage(found.Error.Message);
            State = SearchState.Idle;
            Refresh();
            return;
        }

        foreach (var match in found.Value.Matches)
        {
            Rows.Add(new SearchRow($"Line {match.Line}", null, match.Range));
        }

        State = SearchState.Done;
        Status.Text = $"{found.Value.Matches.Count} matches{(found.Value.Truncated ? " (truncated)" : string.Empty)}";
        Refresh();
    }

    private async Task LoadPageAsync(SearchQuery query, CancellationToken token)
    {
        var generation = _generation;
        if (_workspaces.Current is not { } workspace)
        {
            ShowMessage("No workspace is open.");
            State = SearchState.Idle;
            Refresh();
            return;
        }

        var cursor = _cursor;
        OperationResult<WorkspaceSearchPage> page;
        try
        {
            page = await Task.Run(() => workspace.Search.SearchPage(query, FilesPerPage, cursor, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        if (generation != _generation)
        {
            return;
        }

        if (!page.IsSuccess)
        {
            ShowMessage(page.Error.Message);
            State = SearchState.Idle;
            Refresh();
            return;
        }

        var matches = 0;
        var truncated = false;
        foreach (var hit in page.Value.Files)
        {
            Rows.Add(new SearchRow(hit.Path.Value, hit.Path.Value, null));
            foreach (var match in hit.Matches)
            {
                Rows.Add(new SearchRow($"{match.Line}:{match.Column}  {match.LineText.Trim()}", hit.Path.Value, match.Range));
            }

            matches += hit.Matches.Count;
            truncated |= hit.Truncated;
        }

        _cursor = page.Value.NextCursor;
        State = SearchState.Done;
        var files = page.Value.Files.Count;
        Status.Text = $"{matches} matches in {files} files this page{(truncated ? " (some truncated)" : string.Empty)}{(HasMore ? "; more files to search" : string.Empty)}.";
        Refresh();
    }

    /// <summary>Opens the selected match at its exact range. Headers have no range and open nothing.</summary>
    private void OpenSelected()
    {
        if (Results.SelectedItem is not SearchRow { Range: { } range } row)
        {
            return;
        }

        if (Scope.SelectedIndex == (int)SearchScope.Workspace)
        {
            var opened = _tabs.Open(row.Path!);
            if (!opened.IsSuccess)
            {
                ShowMessage(opened.Error.Message);
                return;
            }
        }

        _editor.Session?.Select(new TextSelection(range.Start, range.End));
    }

    private void OnTextPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty)
        {
            DropPreview();
        }
    }

    private void DropPreview()
    {
        _preview?.Dispose();
        _preview = null;
        Refresh();
    }

    private void ClearResults()
    {
        Rows.Clear();
        _query = null;
        _cursor = null;
        Status.Text = string.Empty;
    }

    private void ShowMessage(string text) => Message.Text = text;

    private void Refresh()
    {
        var searching = State == SearchState.Searching;
        SearchButton.IsEnabled = !searching;
        CancelButton.IsEnabled = searching;
        PreviewButton.IsEnabled = !searching;
        ShowMoreButton.IsEnabled = !searching && HasMore;
        ApplyButton.IsEnabled = CanApply;
    }

    /// <summary>A staged replacement: either a workspace stage or a document preview, with what Apply needs.</summary>
    private sealed class StagedReplacement : IDisposable
    {
        private readonly WorkspaceReplacement? _workspace;
        private readonly Document? _document;
        private readonly DocumentReplacePreview? _documentPreview;

        private StagedReplacement(SearchQuery query, string replacement, string summary, WorkspaceReplacement? workspace, Document? document, DocumentReplacePreview? documentPreview)
        {
            Query = query;
            Replacement = replacement;
            Summary = summary;
            _workspace = workspace;
            _document = document;
            _documentPreview = documentPreview;
        }

        /// <summary>The query and replacement this preview was made from; Apply needs the panel's current ones to match.</summary>
        public SearchQuery Query { get; }

        public string Replacement { get; }

        public string Summary { get; }

        public static StagedReplacement ForWorkspace(SearchQuery query, string replacement, WorkspaceReplacement stage) =>
            new(query, replacement, $"Preview: {stage.TotalReplacements} replacements in {stage.Files.Count} files. Apply replaces them.", stage, null, null);

        public static StagedReplacement ForDocument(SearchQuery query, string replacement, Document document, DocumentReplacePreview preview) =>
            new(query, replacement, $"Preview: {preview.Preview.Items.Count} replacements in this document. Apply replaces them.", null, document, preview);

        /// <summary>Commits the stage; a stale stage is rolled back and reported as <c>stale_version</c>.</summary>
        public (OperationError? Error, string Summary) Commit()
        {
            if (_workspace is not null)
            {
                var committed = _workspace.Commit(WorkspaceSavePolicy.LeaveUnsaved);
                if (!committed.IsSuccess)
                {
                    _workspace.Rollback();
                    return (committed.Error, string.Empty);
                }

                return (null, $"Replaced {committed.Value.Changes.Count} documents.");
            }

            var applied = DocumentReplace.Apply(_document!, _documentPreview!);
            return applied.IsSuccess ? (null, "Replaced in this document.") : (applied.Error, string.Empty);
        }

        public void Dispose() => _workspace?.Dispose();
    }
}
