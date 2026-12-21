using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Gerris.Debugging;
using Gerris.Debugging.Protocol;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// The variables of the selected frame: each scope's variables as an indented list. A variable with children expands
/// in place and its children load in pages of <see cref="PageSize"/>. Enter on a value edits it through
/// <see cref="DebugSession.SetVariableAsync"/>; editing is disabled when the adapter lacks <c>supportsSetVariable</c>.
/// </summary>
internal sealed class VariablesPanel : DockPanel
{
    /// <summary>Children requested per page; the list never holds more than one page per expanded variable at a time.</summary>
    public const int PageSize = 100;

    private readonly DebugSelection _selection;
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly ListBox _list = new() { Name = "VariablesList" };
    private readonly TextBox _editor = new() { Name = "VariableEditor", IsVisible = false };
    private readonly TextBlock _status = new() { Name = "VariablesStatus", FontSize = 11, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly List<Row> _rows = [];
    private long _refresh;
    private Row? _editing;

    /// <summary>Creates the panel. It shows the selected frame and re-reads when the selection changes.</summary>
    public VariablesPanel(DebugSelection selection)
    {
        Avalonia.Automation.AutomationProperties.SetName(_editor, "Variable editor");
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        var body = new StackPanel();
        body.Children.Add(_list);
        body.Children.Add(_editor);
        body.Children.Add(_status);
        Children.Add(body);

        _list.KeyDown += OnListKeyDown;
        _editor.KeyDown += OnEditorKeyDown;
        _selection.Changed += () => _dispatcher.Post(() => Refresh());
        _selection.VariablesChanged += () => _dispatcher.Post(() => Refresh());
    }

    /// <summary>Reads the scopes of the selected frame and lists their variables. Nothing is listed without a selected frame.</summary>
    public async void Refresh()
    {
        var refresh = ++_refresh;
        var session = _selection.Session;
        var frame = _selection.Frame;
        _rows.Clear();
        if (session is null || frame is not { } handle)
        {
            Show(session is null ? "No debug session." : "Select a stack frame to see its variables.");
            return;
        }

        var scopes = await session.ScopesAsync(handle);
        if (refresh != _refresh)
        {
            return;
        }

        if (scopes.Error is { } scopeError)
        {
            Show(scopeError.Message);
            return;
        }

        foreach (var scope in scopes.Value)
        {
            _rows.Add(Row.ScopeRow(scope.Name, new VariablesHandle(scope.VariablesReference, handle.StopGeneration)));
        }

        Show(scopes.Value.Count == 0 ? "This frame has no scopes." : string.Empty);
        await LoadAsync(refresh, session, _rows.Where(r => r.Depth == 0).ToList());
    }

    /// <summary>Toggles the variable at <paramref name="row"/>: expands it (loading its first page) or collapses its children.</summary>
    public async Task ToggleAsync(Row row)
    {
        var session = _selection.Session;
        if (session is null)
        {
            return;
        }

        var refresh = _refresh;
        if (row.IsMore)
        {
            await LoadAsync(refresh, session, [row.Owner!]);
            return;
        }

        if (!row.HasChildren)
        {
            return;
        }

        if (row.Expanded)
        {
            Collapse(row);
            Rebuild();
            return;
        }

        row.Expanded = true;
        await LoadAsync(refresh, session, [row]);
    }

    /// <summary>Starts editing <paramref name="row"/>'s value when the adapter supports changing variables.</summary>
    public void BeginEdit(Row row)
    {
        var session = _selection.Session;
        if (session is null || row.IsScope || row.Variable is null)
        {
            return;
        }

        if (!session.Capabilities.Supports(DapCapability.SupportsSetVariable))
        {
            _status.Text = "This debug adapter cannot change variables.";
            return;
        }

        _editing = row;
        _editor.Text = row.Variable.Value;
        _editor.IsVisible = true;
        _editor.Focus();
    }

    private async void CommitEdit()
    {
        var row = _editing;
        var session = _selection.Session;
        var parent = row?.Parent;
        _editing = null;
        _editor.IsVisible = false;
        if (row?.Variable is null || session is null || parent is null)
        {
            return;
        }

        var result = await session.SetVariableAsync(parent.Value, row.Variable.Name, _editor.Text ?? string.Empty);
        if (result.Error is { } error)
        {
            _status.Text = error.Message;
            return;
        }

        _selection.NotifyVariablesChanged();
    }

    private async Task LoadAsync(long refresh, DebugSession session, IReadOnlyList<Row> containers)
    {
        foreach (var container in containers)
        {
            var page = await session.GetVariablesAsync(container.Reference!.Value, null, container.Loaded, PageSize);
            if (refresh != _refresh)
            {
                return;
            }

            if (page.Error is { } error)
            {
                _status.Text = error.Message;
                continue;
            }

            Insert(container, page.Value);
        }

        Rebuild();
    }

    private void Insert(Row container, VariablesPage page)
    {
        // The 'load more' row this page replaces goes first; the page lands after the children already loaded.
        var more = _rows.FindIndex(r => r.Owner == container);
        if (more >= 0)
        {
            _rows.RemoveAt(more);
        }

        var at = _rows.IndexOf(container) + 1;
        while (at < _rows.Count && _rows[at].Depth > container.Depth)
        {
            at++;
        }

        foreach (var variable in page.Variables)
        {
            _rows.Insert(at++, Row.VariableRow(variable, container.Depth + 1, container.Reference!.Value));
        }

        container.Loaded += page.Variables.Count;
        container.HasMore = page.HasMore;
        if (container.HasMore)
        {
            _rows.Insert(at, Row.MoreRow(container));
        }
    }

    private void Collapse(Row row)
    {
        var start = _rows.IndexOf(row) + 1;
        while (start < _rows.Count && _rows[start].Depth > row.Depth)
        {
            _rows.RemoveAt(start);
        }

        row.Expanded = false;
        row.Loaded = 0;
        row.HasMore = false;
    }

    private void Rebuild() => _list.ItemsSource = _rows.ToList();

    private void Show(string message)
    {
        _list.ItemsSource = _rows.ToList();
        _status.Text = message;
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (_list.SelectedItem is not Row row)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Right:
                _ = ToggleAsync(row);
                e.Handled = true;
                break;
            case Key.Enter when row.IsMore:
                _ = ToggleAsync(row);
                e.Handled = true;
                break;
            case Key.Enter:
                BeginEdit(row);
                e.Handled = true;
                break;
        }
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitEdit();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _editing = null;
            _editor.IsVisible = false;
            e.Handled = true;
        }
    }

    /// <summary>One visible line: a scope, or a variable with the handle of its container.</summary>
    internal sealed class Row
    {
        private Row(string name, string value, int depth, VariablesHandle? reference, DebugVariable? variable, VariablesHandle? parent, bool isScope)
        {
            Name = name;
            Value = value;
            Depth = depth;
            Reference = reference;
            Variable = variable;
            Parent = parent;
            IsScope = isScope;
        }

        public string Name { get; }

        public string Value { get; }

        public int Depth { get; }

        /// <summary>The handle of this row's own children; null for a variable without children.</summary>
        public VariablesHandle? Reference { get; }

        public DebugVariable? Variable { get; }

        /// <summary>The container that holds this variable; null for a scope.</summary>
        public VariablesHandle? Parent { get; }

        public bool IsScope { get; }

        public bool Expanded { get; set; }

        public int Loaded { get; set; }

        public bool HasMore { get; set; }

        public bool HasChildren => Variable is null ? Reference is not null : Variable.HasChildren;

        /// <summary>For a 'load more' row: the expanded variable whose next page it loads; null otherwise.</summary>
        public Row? Owner { get; private init; }

        public bool IsMore => Owner is not null;

        internal static Row ScopeRow(string name, VariablesHandle reference) =>
            new(name, string.Empty, 0, reference, null, null, isScope: true);

        internal static Row VariableRow(DebugVariable variable, int depth, VariablesHandle parent) =>
            new(variable.Name, variable.Value, depth, variable.HasChildren ? variable.Children : null, variable, parent, isScope: false);

        internal static Row MoreRow(Row owner) =>
            new("… load more", string.Empty, owner.Depth + 1, null, null, null, isScope: false) { Owner = owner };

        public override string ToString() => IsScope || IsMore ? Name : $"{Name} = {Value}";
    }
}
