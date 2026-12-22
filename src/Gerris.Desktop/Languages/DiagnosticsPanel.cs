using Avalonia.Controls;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using Gerris.Languages.Lsp;

namespace Gerris.Desktop.Languages;

/// <summary>
/// The diagnostics list for the bottom panel. A severity filter chooses which entries are listed: each choice includes
/// its severity and every more severe one. Selecting an entry selects its exact range in the editor. The ranges come
/// from <see cref="LanguageFeatures"/>, which keeps them on their line; a range past the end of the current document
/// (the text changed after the list was shown) is clamped to it, so navigation never throws.
/// </summary>
internal sealed class DiagnosticsPanel : UserControl
{
    // Index-matched to the filter labels: the least severe severity each choice still lists.
    private static readonly string[] FilterLabels = ["All", "Information and up", "Warnings and up", "Errors only"];
    private static readonly DiagnosticSeverity[] FilterThresholds =
        [DiagnosticSeverity.Hint, DiagnosticSeverity.Information, DiagnosticSeverity.Warning, DiagnosticSeverity.Error];

    private readonly CodeEditor _editor;
    private readonly ComboBox _filter = new() { ItemsSource = FilterLabels, SelectedIndex = 0 };
    private readonly ListBox _list = new();
    private readonly TextBlock _empty = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Avalonia.Thickness(8, 4), IsVisible = false };
    private List<DiagnosticEntry> _all = [];
    private List<DiagnosticEntry> _visible = [];
    private TextSnapshot? _snapshot;
    private bool _refreshing;

    /// <param name="editor">The editor whose selection the entries navigate.</param>
    public DiagnosticsPanel(CodeEditor editor)
    {
        _editor = editor;
        Content = new StackPanel
        {
            Children =
            {
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = "Severity", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }, _filter } },
                _list,
                _empty,
            },
        };
        Avalonia.Automation.AutomationProperties.SetName(_filter, "Severity filter");
        _filter.SelectionChanged += (_, _) => Refresh();
        _list.SelectionChanged += (_, _) => Navigate();
    }

    /// <summary>The entries currently listed, after the severity filter.</summary>
    public IReadOnlyList<DiagnosticEntry> Visible => _visible;

    /// <summary>The severity filter choice (index into the labels: All, Information and up, Warnings and up, Errors only).</summary>
    internal ComboBox Filter => _filter;

    /// <summary>The list; selecting an entry navigates to its range.</summary>
    internal ListBox List => _list;

    /// <summary>
    /// Replaces all entries and lists those the filter allows. <paramref name="snapshot"/> is the text the ranges were
    /// parsed against; it gives the line and column the list shows. Replacing the list does not navigate.
    /// </summary>
    public void Show(IReadOnlyList<DiagnosticEntry> diagnostics, TextSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(snapshot);
        _all = diagnostics.ToList();
        _snapshot = snapshot;
        Refresh();
        Shown?.Invoke();
    }

    /// <summary>Raised after each <see cref="Show"/> applies its list; tests wait on it for the shown rows.</summary>
    internal event Action? Shown;

    private void Refresh()
    {
        var threshold = FilterThresholds[Math.Max(0, _filter.SelectedIndex)];
        _refreshing = true;
        try
        {
            _visible = _all.Where(entry => entry.Severity <= threshold).ToList();
            _list.ItemsSource = _visible.Select(entry => Format(entry, _snapshot!)).ToList();
            _empty.Text = _all.Count == 0 ? "No problems in open files." : "No problems match this severity.";
            _empty.IsVisible = _visible.Count == 0;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void Navigate()
    {
        if (_refreshing || _editor.Session is not { } session || _list.SelectedIndex < 0 || _list.SelectedIndex >= _visible.Count)
        {
            return;
        }

        var snapshot = session.Mirror.Snapshot;
        var range = _visible[_list.SelectedIndex].Range;
        var start = Math.Min(range.Start, snapshot.Length);
        var end = Math.Min(range.End, snapshot.Length);
        session.Select(new TextSelection(start, end));
        _editor.TextArea.Caret.BringCaretToView();
    }

    private static string Format(DiagnosticEntry entry, TextSnapshot snapshot)
    {
        var line = snapshot.GetLineIndex(Math.Min(entry.Range.Start, snapshot.Length));
        var column = Math.Min(entry.Range.Start, snapshot.Length) - snapshot.GetLineStart(line) + 1;
        return $"{entry.Severity}  {line + 1}:{column}  {entry.Message}";
    }
}
