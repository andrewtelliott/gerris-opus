using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using Gerris.Languages.Lsp;

namespace Gerris.Desktop.Languages;

/// <summary>
/// The requests the UI makes. Each takes the caret offset and returns null when the server has nothing; the editor
/// discards results whose document version has moved on.
/// </summary>
internal sealed record LanguageUiRequests(
    Func<int, CancellationToken, Task<CompletionList?>> Complete,
    Func<int, CancellationToken, Task<HoverInfo?>> Hover,
    Func<int, CancellationToken, Task<SignatureInfo?>> Signature);

/// <summary>
/// The language features' editor surface: completion, hover, signature help and the diagnostics panel, shown over one
/// <see cref="CodeEditor"/>. It is the only entry the rest of the desktop uses. It asks <see cref="LanguageUiRequests"/>
/// for results and shows only those computed at the document's current version; anything older is dropped. Results
/// are shown on the dispatcher captured at construction.
/// </summary>
internal sealed class LanguageUi
{
    private readonly CodeEditor _editor;
    private readonly LanguageUiRequests _requests;
    private readonly Dispatcher _dispatcher;
    private readonly CompletionPopup _completion;
    private readonly HoverPopup _hover;
    private readonly SignaturePopup _signature;

    /// <param name="editor">The editor the popups and the diagnostics markers belong to.</param>
    /// <param name="requests">Where results come from; the session supplies them later.</param>
    public LanguageUi(CodeEditor editor, LanguageUiRequests requests)
    {
        _editor = editor;
        _requests = requests;
        _dispatcher = Dispatcher.UIThread;
        _completion = new CompletionPopup(editor, () => RequestCompletionAsync(CancellationToken.None));
        _hover = new HoverPopup(editor);
        _signature = new SignaturePopup(editor);
        Diagnostics = new DiagnosticsPanel(editor);
        editor.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>The diagnostics list; add it to the bottom panel as a tab.</summary>
    public DiagnosticsPanel Diagnostics { get; }

    /// <summary>The completion popup, exposed for its open state.</summary>
    internal CompletionPopup Completion => _completion;

    /// <summary>The hover popup, exposed for its open state and placement.</summary>
    internal HoverPopup Hover => _hover;

    /// <summary>The signature popup, exposed for its open state and text.</summary>
    internal SignaturePopup Signature => _signature;

    /// <summary>Requests completions at the caret and shows them if the document has not changed since.</summary>
    public async Task RequestCompletionAsync(CancellationToken cancellationToken)
    {
        if (_editor.Session is not { } session)
        {
            return;
        }

        var version = session.Document.Version.Value;
        var list = await _requests.Complete(session.Selection.Caret, cancellationToken).ConfigureAwait(false);
        if (list is null)
        {
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (IsCurrent(version))
            {
                _completion.Show(list);
            }
        });
    }

    /// <summary>Requests hover text at a document offset and shows it at that offset if the document has not changed since.</summary>
    public async Task RequestHoverAsync(int offset, CancellationToken cancellationToken)
    {
        if (_editor.Session is not { } session)
        {
            return;
        }

        var version = session.Document.Version.Value;
        var info = await _requests.Hover(offset, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (IsCurrent(version))
            {
                _hover.Show(info, offset);
            }
        });
    }

    /// <summary>Requests signature help at the caret and shows it if the document has not changed since.</summary>
    public async Task RequestSignatureAsync(CancellationToken cancellationToken)
    {
        if (_editor.Session is not { } session)
        {
            return;
        }

        var version = session.Document.Version.Value;
        var info = await _requests.Signature(session.Selection.Caret, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (IsCurrent(version))
            {
                _signature.Show(info);
            }
        });
    }

    /// <summary>
    /// Replaces the diagnostics: the list, and the gutter markers (errors, warnings, and information and hints
    /// together, since the gutter has one information marker).
    /// </summary>
    public void ShowDiagnostics(IReadOnlyList<DiagnosticEntry> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        if (_editor.Session is not { } session)
        {
            return;
        }

        var snapshot = session.Mirror.Snapshot;
        Diagnostics.Show(diagnostics, snapshot);
        _editor.Markers.Replace(MarkerKind.Error, LinesOf(snapshot, diagnostics, DiagnosticSeverity.Error));
        _editor.Markers.Replace(MarkerKind.Warning, LinesOf(snapshot, diagnostics, DiagnosticSeverity.Warning));
        _editor.Markers.Replace(MarkerKind.Information, diagnostics
            .Where(entry => entry.Severity is DiagnosticSeverity.Information or DiagnosticSeverity.Hint)
            .Select(entry => LineOf(snapshot, entry)));
    }

    private bool IsCurrent(long version) => _editor.Session is { } session && session.Document.Version.Value == version;

    private static IEnumerable<int> LinesOf(TextSnapshot snapshot, IReadOnlyList<DiagnosticEntry> diagnostics, DiagnosticSeverity severity) =>
        diagnostics.Where(entry => entry.Severity == severity).Select(entry => LineOf(snapshot, entry));

    private static int LineOf(TextSnapshot snapshot, DiagnosticEntry entry) =>
        snapshot.GetLineIndex(Math.Min(entry.Range.Start, snapshot.Length));

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (_completion.IsOpen || _hover.IsOpen || _signature.IsOpen)
        {
            _completion.Dismiss();
            _hover.Close();
            _signature.Close();
            e.Handled = true;
        }
    }
}
