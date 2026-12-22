using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Git;
using Gerris.Engine;
using Gerris.Tools.Execution;

namespace Gerris.Desktop.Build;

/// <summary>
/// The build region of the bottom panel: Build and Cancel buttons, the status of the newest build, its diagnostics
/// (selecting one opens its file at its line) and the tail of its output. It shows the engine's own operations, so a
/// build that an MCP client started appears here too. It starts and cancels only through <see cref="BuildCommands"/>.
/// </summary>
internal sealed class BuildPanel : Grid
{
    private const int MaxDiagnostics = 1000;
    private const int OutputTailChars = 16_384;
    private const string UntrustedMessage = "This folder is not trusted, so builds cannot run here. Use Trust this folder to allow them.";

    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly GerrisEngine _engine;
    private readonly Action<string, int, int> _open;
    private readonly Button _start = new() { Name = "BuildStart", Content = "Build", Margin = new Thickness(4, 2) };
    private readonly Button _cancel = new() { Name = "BuildCancel", Content = "Cancel", Margin = new Thickness(4, 2), IsEnabled = false };
    private readonly Button _trust = new() { Name = "BuildTrust", Content = "Trust this folder", Margin = new Thickness(4, 2), IsVisible = false };
    private readonly TextBlock _status = new() { Name = "BuildStatus", Margin = new Thickness(8, 2), FontSize = 11 };
    private readonly ListBox _diagnostics = new() { Name = "BuildDiagnostics" };
    private readonly TextBox _output = new() { Name = "BuildOutput", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap };

    private ExecutionService? _service;
    private ExecutionOperation? _operation;
    private HashSet<string>? _buildIds;   // null until the workspace configuration has been read off the UI thread
    private bool _trusted;
    private int _generation;              // bumped on workspace change and on adopting another build; drops stale results
    private string? _parsedOperation;
    private int _redrawPending;           // 0/1; set from any thread, so change events coalesce into one post
    private bool _restoringSelection;

    /// <summary>Creates the panel. <paramref name="open"/> opens a workspace file at a line and column (1-based).</summary>
    public BuildPanel(GerrisEngine engine, Action<string, int, int> open)
    {
        Avalonia.Automation.AutomationProperties.SetName(_output, "Build output");
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(open);
        _engine = engine;
        _open = open;

        _start.Click += (_, _) => Invoke(BuildCommands.StartId);
        _cancel.Click += (_, _) => Invoke(BuildCommands.CancelId);
        _trust.Click += (_, _) => GrantTrust();
        _diagnostics.SelectionChanged += (_, _) => OpenSelected();

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Children = { _start, _cancel, _trust, _status } };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*") };
        Grid.SetColumn(_diagnostics, 0);
        Grid.SetColumn(_output, 1);
        body.Children.Add(_diagnostics);
        body.Children.Add(_output);

        RowDefinitions = new RowDefinitions("Auto,*");
        Grid.SetRow(toolbar, 0);
        Grid.SetRow(body, 1);
        Children.Add(toolbar);
        Children.Add(body);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _engine.Workspaces.CurrentChanged += OnWorkspaceChanged;
        Rebind();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _engine.Workspaces.CurrentChanged -= OnWorkspaceChanged;
        Unbind();
    }

    // Any thread.
    private void OnWorkspaceChanged(Workspace? _) => _dispatcher.Post(Rebind);

    // Any thread: a new operation may be a build; re-read the newest one on the UI thread.
    private void OnStarted(ExecutionOperation _) => _dispatcher.Post(Refresh);

    // Any thread: coalesce output bursts into at most one redraw in flight.
    private void OnOperationChanged()
    {
        if (Interlocked.Exchange(ref _redrawPending, 1) == 0)
        {
            _dispatcher.Post(Redraw);
        }
    }

    private void Rebind()
    {
        Unbind();
        _generation++;
        _buildIds = null;
        _trusted = false;
        _trust.IsVisible = false;
        _service = _engine.Execution;
        if (_engine.Workspaces.Current is not { } workspace || _service is null)
        {
            _status.Text = "No workspace is open.";
            _start.IsEnabled = false;
            return;
        }

        _service.Started += OnStarted;
        LoadAsync(workspace.Root, _generation);
    }

    private void Unbind()
    {
        if (_service is not null)
        {
            _service.Started -= OnStarted;
        }

        DetachOperation();
        _service = null;
    }

    private void DetachOperation()
    {
        if (_operation is not null)
        {
            _operation.Changed -= OnOperationChanged;
        }

        _operation = null;
    }

    // Reads the configuration and the trust store off the UI thread. A failure is shown, never thrown out of this async void.
    private async void LoadAsync(WorkspaceRoot root, int generation)
    {
        try
        {
            var (ids, trusted) = await Task.Run(() => (BuildCommands.BuildCommandIds(root), _engine.IsTrusted(root)));
            if (generation != _generation)
            {
                return;
            }

            _buildIds = ids;
            _trusted = trusted;
            _trust.IsVisible = !trusted;
            Refresh();
        }
        catch (Exception ex) when (generation == _generation)
        {
            _status.Text = $"Could not read the build configuration: {ex.Message}";
        }
    }

    private void Refresh()
    {
        if (_service is null || _buildIds is null)
        {
            return;
        }

        var latest = _service.List().LastOrDefault(operation => _buildIds.Contains(operation.CommandId));
        if (latest is null)
        {
            _start.IsEnabled = true;
            _status.Text = _trusted ? "No build yet. Build commands come from .gerris/execution.json." : UntrustedMessage;
            return;
        }

        if (ReferenceEquals(latest, _operation))
        {
            return;
        }

        DetachOperation();
        _generation++;
        _operation = latest;
        _parsedOperation = null;
        _diagnostics.Items.Clear();
        latest.Changed += OnOperationChanged;
        OnOperationChanged();
    }

    private void Redraw()
    {
        Interlocked.Exchange(ref _redrawPending, 0);
        if (_operation is null)
        {
            return;
        }

        var snapshot = _operation.Snapshot();
        var running = snapshot.State == ExecutionState.Running;
        _start.IsEnabled = !running;
        _cancel.IsEnabled = running;
        _status.Text = Describe(snapshot);

        var text = snapshot.Output.Text;
        _output.Text = Tail(text);
        if (!running && _parsedOperation != snapshot.Id)
        {
            _parsedOperation = snapshot.Id;
            ParseAsync(text, _generation);
        }
    }

    private async void ParseAsync(string text, int generation)
    {
        try
        {
            var diagnostics = await Task.Run(() => BuildOutputParser.Parse(text));
            if (generation != _generation)
            {
                return;
            }

            ShowDiagnostics(diagnostics);
        }
        catch (Exception ex) when (generation == _generation)
        {
            _status.Text = $"Could not read the build output: {ex.Message}";
        }
    }

    private void ShowDiagnostics(IReadOnlyList<BuildDiagnostic> diagnostics)
    {
        var previous = (_diagnostics.SelectedItem as DiagnosticRow)?.Diagnostic;
        var selectedIndex = -1;
        _restoringSelection = true;
        _diagnostics.Items.Clear();
        foreach (var diagnostic in diagnostics.Take(MaxDiagnostics))
        {
            if (diagnostic == previous)
            {
                selectedIndex = _diagnostics.Items.Count;
            }

            _diagnostics.Items.Add(new DiagnosticRow(diagnostic));
        }

        _diagnostics.SelectedIndex = selectedIndex;
        _restoringSelection = false;
    }

    private void OpenSelected()
    {
        if (_restoringSelection || _diagnostics.SelectedItem is not DiagnosticRow { Diagnostic: { File: { } file } diagnostic })
        {
            return;
        }

        _open(file, diagnostic.Line ?? 1, diagnostic.Column ?? 1);
    }

    private async void Invoke(string commandId)
    {
        try
        {
            var error = await PanelCommands.InvokeAsync(_engine, commandId);
            if (error is not null)
            {
                _status.Text = error;
            }
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
    }

    // The same UI-only command the Git panel and the debug toolbar use, so every "Trust this folder" button agrees.
    private async void GrantTrust()
    {
        try
        {
            var error = await PanelCommands.InvokeAsync(_engine, GitPanel.TrustFolderCommand);
            if (error is not null)
            {
                _status.Text = error;
                return;
            }

            Rebind();
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
    }

    private static string Describe(ExecutionSnapshot snapshot) => snapshot.State switch
    {
        ExecutionState.Running => "Building...",
        ExecutionState.Succeeded => "Build succeeded.",
        ExecutionState.Cancelled => "Build cancelled.",
        _ => snapshot.Error is { } error
            ? $"Build could not run: {error.Message}"
            : $"Build failed with exit code {snapshot.ExitCode}.",
    };

    /// <summary>The newest output only, cut at a line boundary, so a long build never grows the text box without bound.</summary>
    private static string Tail(string text)
    {
        if (text.Length <= OutputTailChars)
        {
            return text;
        }

        var start = text.Length - OutputTailChars;
        var newline = text.IndexOf('\n', start);
        return newline < 0 ? text[start..] : text[(newline + 1)..];
    }

    private sealed record DiagnosticRow(BuildDiagnostic Diagnostic)
    {
        public override string ToString() =>
            $"{Diagnostic.File ?? "(no file)"}({Diagnostic.Line}): {Diagnostic.Severity} {Diagnostic.Code}: {Diagnostic.Message}";
    }
}
