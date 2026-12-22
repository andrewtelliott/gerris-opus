using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Git;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.Languages.Lsp;

namespace Gerris.Desktop.Languages;

/// <summary>
/// Connects <see cref="LanguageUi"/> to the active document. Its requests go through the engine's language sessions.
/// Typing starts completion and signature help, and pointer movement starts hover. The status line says why the
/// document has no language help when its folder is not trusted. A language without a server shows nothing: no
/// process starts and no popup opens.
/// </summary>
internal sealed class LanguageHelp : IDisposable
{
    public const string UntrustedMessage = "Language help is off: this folder is not trusted, so its language server does not start.";

    /// <summary>Shown when the active document was opened in large-file mode.</summary>
    public const string LargeFileMessage = "Large file: colouring, folding and language help are off";

    private readonly GerrisEngine _engine;
    private readonly EditorTabs _tabs;
    private readonly CodeEditor _editor;
    private readonly TextBlock _message = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Text = UntrustedMessage };
    private int _hoverOffset = -1;
    private bool _disposed;
    private int _diagnosticsQueued;

    /// <summary>Completion, hover and signature help over the editor, and the DIAGNOSTICS panel.</summary>
    public LanguageUi Ui { get; }

    /// <summary>Shown only while the status applies; its trust button runs <see cref="GitPanel.TrustFolderCommand"/>.</summary>
    public Control StatusLine { get; }

    internal Button TrustButton { get; }

    /// <summary>The last completion or signature request started by typing; finished when its result is shown.</summary>
    internal Task LastRequest { get; private set; } = Task.CompletedTask;

    /// <summary>The message on the status line.</summary>
    internal string Message => _message.Text ?? string.Empty;

    public LanguageHelp(GerrisEngine engine, EditorTabs tabs, CodeEditor editor, Action<string> runCommand)
    {
        _engine = engine;
        _tabs = tabs;
        _editor = editor;
        Ui = new LanguageUi(editor, new LanguageUiRequests(CompleteAsync, HoverAsync, SignatureAsync));
        TrustButton = new Button { Content = "Trust this folder", Margin = new Thickness(8, 0), FontSize = 11, MinHeight = 22, Padding = new Thickness(8, 0) };
        TrustButton.Click += (_, _) => runCommand(GitPanel.TrustFolderCommand);
        StatusLine = new StackPanel
        {
            Name = "LanguageStatus",
            Orientation = Orientation.Horizontal,
            Height = 26,
            Margin = new Thickness(12, 0),
            IsVisible = false,
            Children = { _message, TrustButton },
        };
        editor.AddHandler(InputElement.TextInputEvent, OnTextInput, RoutingStrategies.Tunnel);
        editor.TextArea.PointerMoved += OnPointerMoved;
        tabs.ActiveChanged += OnActiveChanged;
        engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        engine.LanguageSessions.DiagnosticsChanged += OnDiagnosticsChanged;
        if (engine.Trust is { } trust)
        {
            trust.Changed += OnTrustChanged;
        }
    }

    /// <summary>The command that asks for completion at the caret; Ctrl+Space is bound to it on both platforms.</summary>
    public const string TriggerCompletionCommand = "gerris.edit.trigger-completion";

    /// <summary>Asks for completion at the caret of the active document; fails when no document is open.</summary>
    internal OperationResult<Unit> TriggerCompletion()
    {
        if (_tabs.Active is null)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "Open a file first.");
        }

        LastRequest = Ui.RequestCompletionAsync(CancellationToken.None);
        return OperationResult.Success();
    }

    /// <summary>
    /// Unsubscribes from the engine, the tabs and the editor, so a closed shell is not called or kept alive by them.
    /// A refresh already posted when this runs does nothing.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        _editor.RemoveHandler(InputElement.TextInputEvent, OnTextInput);
        _editor.TextArea.PointerMoved -= OnPointerMoved;
        _tabs.ActiveChanged -= OnActiveChanged;
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
        _engine.LanguageSessions.DiagnosticsChanged -= OnDiagnosticsChanged;
        if (_engine.Trust is { } trust)
        {
            trust.Changed -= OnTrustChanged;
        }
    }

    private void OnWorkspaceChanged(Workspace? _) => RefreshLater();

    private void OnTrustChanged(WorkspaceRoot _) => RefreshLater();

    private void OnActiveChanged()
    {
        Refresh();
        RefreshDiagnosticsLater();
    }

    // A publish or a clear arrives on the thread that made the change; only the refresh is posted to the UI.
    private void OnDiagnosticsChanged(WorkspaceRoot _, AbsolutePath __) => RefreshDiagnosticsLater();

    // A burst of changes posts one refresh. The flag clears when the refresh starts, so a change that lands while it runs posts another.
    private void RefreshDiagnosticsLater()
    {
        if (Interlocked.Exchange(ref _diagnosticsQueued, 1) == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Volatile.Write(ref _diagnosticsQueued, 0);
                _ = RefreshDiagnosticsAsync();
            });
        }
    }

    // The active document's published diagnostics, shown in the DIAGNOSTICS list and as markers. Nothing is listed when
    // there is no session for the document: no document open, an untrusted folder, or a language without a server.
    private async Task RefreshDiagnosticsAsync()
    {
        if (_disposed)
        {
            return;
        }

        IReadOnlyList<Gerris.Languages.Lsp.DiagnosticEntry> entries = [];
        if (_tabs.Active is { } tab && _engine.Workspaces.Current is { } workspace)
        {
            var path = tab.Open.Location.Absolute;
            var session = await _engine.LanguageSessions.GetAsync(workspace.Root, path);
            if (session.IsSuccess)
            {
                entries = LanguageFeatures.DiagnosticEntriesOf(session.Value!, tab.Document, path);
            }
        }

        Ui.ShowDiagnostics(entries);
    }

    // The owner or trust can change on any thread; the status line is UI.
    private void RefreshLater() => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed)
        {
            Refresh();
        }
    });

    /// <summary>Shows the status line when the active document's language has a server but its folder is not trusted.</summary>
    internal void Refresh()
    {
        var largeFile = _tabs.Active is { } tab && !tab.Open.Mode.AllowsExpensiveFeatures();
        _message.Text = largeFile ? LargeFileMessage : UntrustedMessage;
        TrustButton.IsVisible = !largeFile;
        StatusLine.IsVisible = largeFile || Untrusted();
    }

    private bool Untrusted()
    {
        if (_tabs.Active is not { } tab || _engine.Workspaces.Current is not { } workspace)
        {
            return false;
        }

        return _engine.Languages.Detect(tab.Open.Location.Absolute.Value).LanguageServer is not null
            && !_engine.IsTrusted(workspace.Root);
    }

    // Tunnelled, so it sees the input before the editor inserts it; the request is posted to run after the insertion,
    // when the caret is past the typed character.
    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        Refresh();
        if (e.Text is not { Length: 1 } text)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => StartTypingRequest(text[0]), DispatcherPriority.Input);
    }

    private void StartTypingRequest(char typed)
    {
        if (typed is '(' or ',')
        {
            LastRequest = Ui.RequestSignatureAsync(CancellationToken.None);
        }
        else if (char.IsLetterOrDigit(typed) || typed is '_' or '.')
        {
            LastRequest = Ui.RequestCompletionAsync(CancellationToken.None);
        }
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var view = _editor.TextArea.TextView;
        if (view.GetPositionFloor(e.GetPosition(view)) is not { } position)
        {
            return;
        }

        var offset = _editor.TextArea.Document.GetOffset(position.Location);
        if (offset == _hoverOffset)
        {
            return;
        }

        _hoverOffset = offset;
        _ = Ui.RequestHoverAsync(offset, CancellationToken.None);
    }

    private Task<CompletionList?> CompleteAsync(int offset, CancellationToken cancellationToken) =>
        WithSessionAsync((session, document, path) => LanguageFeatures.CompleteAsync(session, document, path, offset, cancellationToken));

    private Task<HoverInfo?> HoverAsync(int offset, CancellationToken cancellationToken) =>
        WithSessionAsync((session, document, path) => LanguageFeatures.HoverAsync(session, document, path, offset, cancellationToken));

    private Task<SignatureInfo?> SignatureAsync(int offset, CancellationToken cancellationToken) =>
        WithSessionAsync((session, document, path) => LanguageFeatures.SignatureHelpAsync(session, document, path, offset, cancellationToken));

    // Runs a request against the active document's session. Null when nothing is open, the language has no server, the
    // folder is untrusted, or the active tab changed while the server answered.
    private async Task<TResult?> WithSessionAsync<TResult>(Func<LanguageServerSession, Document, AbsolutePath, Task<OperationResult<TResult>>> request)
    {
        if (_tabs.Active is not { } tab || _engine.Workspaces.Current is not { } workspace)
        {
            return default;
        }

        var path = tab.Open.Location.Absolute;
        var document = tab.Document;
        var session = await _engine.LanguageSessions.GetAsync(workspace.Root, path);
        if (!session.IsSuccess || _tabs.Active != tab)
        {
            return default;
        }

        var result = await request(session.Value, document, path);
        return result.IsSuccess ? result.Value : default;
    }
}
