using Avalonia.Controls;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Languages;

/// <summary>
/// The diagnostics list for the bottom panel. A severity filter chooses which entries are listed: each choice includes
/// its severity and every more severe one. Selecting an entry selects its exact range in the editor. A range past the
/// end of the document (a stale result) is clamped to it, so navigation never throws.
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
    private List<DiagnosticEntry> _all = [];
    private List<DiagnosticEntry> _visible = [];
    private bool _refreshing;

    /// <param name="editor">The editor whose selection the entries navigate.</param>
    public DiagnosticsPanel(CodeEditor editor)
    {
        _editor = editor;
        Content = new StackPanel { Children = { _filter, _list } };
        _filter.SelectionChanged += (_, _) => Refresh();
        _list.SelectionChanged += (_, _) => Navigate();
    }

    /// <summary>The entries currently listed, after the severity filter.</summary>
    public IReadOnlyList<DiagnosticEntry> Visible => _visible;

    /// <summary>The severity filter choice (index into the labels: All, Information and up, Warnings and up, Errors only).</summary>
    internal ComboBox Filter => _filter;

    /// <summary>The list; selecting an entry navigates to its range.</summary>
    internal ListBox List => _list;

    /// <summary>Replaces all entries and lists those the filter allows. Replacing the list does not navigate.</summary>
    public void Show(IReadOnlyList<DiagnosticEntry> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        _all = diagnostics.ToList();
        Refresh();
    }

    private void Refresh()
    {
        var threshold = FilterThresholds[Math.Max(0, _filter.SelectedIndex)];
        _refreshing = true;
        try
        {
            _visible = _all.Where(entry => entry.Severity <= threshold).ToList();
            _list.ItemsSource = _visible.Select(Format).ToList();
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

        var entry = _visible[_list.SelectedIndex];
        var snapshot = session.Mirror.Snapshot;
        session.Select(new TextSelection(OffsetOf(snapshot, entry.StartLine, entry.StartColumn), OffsetOf(snapshot, entry.EndLine, entry.EndColumn)));
        _editor.TextArea.Caret.BringCaretToView();
    }

    /// <summary>The offset of a 1-based line and column, clamped to the document.</summary>
    private static int OffsetOf(TextSnapshot snapshot, int line, int column)
    {
        var lineIndex = Math.Clamp(line - 1, 0, snapshot.LineCount - 1);
        var lineStart = snapshot.GetLineStart(lineIndex);
        return Math.Min(lineStart + Math.Max(0, column - 1), snapshot.Length);
    }

    private static string Format(DiagnosticEntry entry) => $"{entry.Severity}  {entry.StartLine}:{entry.StartColumn}  {entry.Message}";
}
