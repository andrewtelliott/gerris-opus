using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Desktop.Git;
using Gerris.Engine;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// Watches and the debug console. Watches are evaluated in the selected frame and re-evaluated on every stop. Adding a
/// watch or a console expression is evaluated only when the workspace is trusted: an untrusted folder gets the message
/// and a "Trust this folder" action, which is the user's explicit choice (<see cref="GerrisEngine.Trust"/>).
/// Console output is read from the session's bounded buffer one page at a time.
/// </summary>
internal sealed class WatchConsolePanel : DockPanel
{
    /// <summary>Output entries shown per refresh; the buffer keeps its own bounded history.</summary>
    public const int OutputPageEntries = 200;

    /// <summary>Byte limit for one output page.</summary>
    public const int OutputPageBytes = 64 * 1024;

    /// <summary>Characters the console keeps; older text is dropped from its top.</summary>
    public const int ConsoleMaxChars = 64 * 1024;

    private readonly GerrisEngine _engine;
    private readonly DebugSelection _selection;
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly TextBox _watchInput = new() { Name = "WatchInput", PlaceholderText = "Add expression, Enter" };
    private readonly ListBox _watches = new() { Name = "WatchList", MaxHeight = 32 };
    private readonly TextBox _consoleInput = new() { Name = "ConsoleInput", PlaceholderText = "Evaluate expression, Enter", MinHeight = 24 };
    private readonly TextBox _console = new() { Name = "ConsoleOutput", IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 24, MaxHeight = 160 };
    private readonly TextBlock _status = new() { Name = "WatchStatus", FontSize = 11, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Button _trust = new() { Name = "WatchTrust", Content = "Trust this folder", IsVisible = false };
    private DebugSession? _watchSession;
    private WatchList? _watchList;
    private IReadOnlyList<Watch> _watchValues = [];
    private long _outputCursor;

    /// <summary>Creates the panel over the shared engine and selection.</summary>
    public WatchConsolePanel(GerrisEngine engine, DebugSelection selection)
    {
        Avalonia.Automation.AutomationProperties.SetName(_watchInput, "Watch expression");
        Avalonia.Automation.AutomationProperties.SetName(_consoleInput, "Console input");
        Avalonia.Automation.AutomationProperties.SetName(_console, "Console output");
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));

        var watchRow = new DockPanel();
        DockPanel.SetDock(_watchInput, Dock.Top);
        watchRow.Children.Add(Heading("Watch"));
        watchRow.Children.Add(_watchInput);
        watchRow.Children.Add(_watches);

        var prompt = new DockPanel();
        var glyph = new TextBlock { Text = ">", Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(glyph, Dock.Left);
        prompt.Children.Add(glyph);
        prompt.Children.Add(_consoleInput);

        var consoleRow = new DockPanel();
        DockPanel.SetDock(prompt, Dock.Bottom);
        consoleRow.Children.Add(Heading("Console"));
        consoleRow.Children.Add(prompt);
        consoleRow.Children.Add(_console);

        var body = new StackPanel();
        body.Children.Add(watchRow);
        body.Children.Add(consoleRow);
        body.Children.Add(_trust);
        body.Children.Add(_status);
        Children.Add(body);

        _watchInput.KeyDown += (_, e) => Submit(e, _watchInput, AddWatch);
        _consoleInput.KeyDown += (_, e) => Submit(e, _consoleInput, EvaluateConsole);
        _trust.Click += async (_, _) => await GrantTrustAsync();
        _selection.Changed += () => _dispatcher.Post(Refresh);
        _selection.VariablesChanged += () => _dispatcher.Post(Refresh);
    }

    /// <summary>Renders the watches and reads new console output for the current session.</summary>
    public void Refresh()
    {
        var session = _selection.Session;
        if (session is null)
        {
            ShowStatus("No debug session.");
            return;
        }

        if (!ReferenceEquals(session, _watchSession))
        {
            // The watches belong to the managed session, shared with the MCP tools; the selection shows that session.
            _watchSession = session;
            _watchList = _engine.Debugging.Active is { } managed && ReferenceEquals(managed.Session, session) ? managed.Watches : null;
            if (_watchList is not null)
            {
                _watchList.Changed += () => _dispatcher.Post(RenderWatches);
            }
            _watchValues = [];
            _outputCursor = 0;
        }

        _watchList?.SetFrame(_selection.Frame);
        ReadOutput(session);
    }

    private void AddWatch(string expression)
    {
        if (_watchList is null)
        {
            return;
        }

        var added = _watchList.Add(expression);
        if (added.Error is { } error)
        {
            ShowStatus(error.Message);
            _trust.IsVisible = error.Code == ErrorCodes.PermissionDenied;
            return;
        }

        _ = RefreshWatchesAsync();
    }

    private async void EvaluateConsole(string expression)
    {
        var session = _selection.Session;
        if (session is null)
        {
            ShowStatus("No debug session.");
            return;
        }

        var result = await session.EvaluateAsync(expression, EvaluateContext.Repl, Permission(), _selection.Frame);
        if (result.Error is { } error)
        {
            ShowStatus(error.Message);
            _trust.IsVisible = error.Code == ErrorCodes.PermissionDenied;
            return;
        }

        AppendConsole($"> {expression}{Environment.NewLine}{result.Value.Result}{Environment.NewLine}");
    }

    /// <summary>Grants trust through the shared <see cref="GitPanel.TrustFolderCommand"/>, like every other trust button.</summary>
    private async Task GrantTrustAsync()
    {
        var granted = await _engine.Commands.InvokeAsync(GitPanel.TrustFolderCommand, null, CommandContext.Desktop, CancellationToken.None);
        _trust.IsVisible = !granted.IsSuccess;
        ShowStatus(granted.IsSuccess ? "Folder trusted. Evaluation is now allowed." : granted.Error.Message);
    }

    /// <summary>Renders the list's state; the list itself evaluates once per stop.</summary>
    private void RenderWatches()
    {
        if (_watchList is null)
        {
            return;
        }

        _watchValues = _watchList.Watches;
        Show();
    }

    private async Task RefreshWatchesAsync()
    {
        if (_watchList is null || _selection.Session?.State != DebugSessionState.Stopped)
        {
            return;
        }

        var refreshed = await _watchList.RefreshAsync(_selection.Frame);
        if (refreshed.Error is { } error)
        {
            ShowStatus(error.Message);
            _trust.IsVisible = error.Code == ErrorCodes.PermissionDenied;
            return;
        }

        _trust.IsVisible = false;
        _watchValues = refreshed.Value;
        Show();
    }

    /// <summary>Execute only in a trusted workspace; everything else is inspection only.</summary>
    private EvaluationPermission Permission()
    {
        var root = _engine.Workspaces.Current?.Root;
        return root is not null && _engine.IsTrusted(root) ? EvaluationPermission.Execute : EvaluationPermission.ReadOnly;
    }

    private void ReadOutput(DebugSession session)
    {
        var page = session.Output.Read(_outputCursor, OutputPageEntries, OutputPageBytes);
        if (page.Error is { } error)
        {
            ShowStatus(error.Message);
            return;
        }

        foreach (var entry in page.Value.Entries)
        {
            AppendConsole(entry.Text);
        }

        _outputCursor = page.Value.NextCursor;
        if (page.Value.Truncated)
        {
            ShowStatus($"{page.Value.MissedEntries} older output lines were dropped.");
        }
    }

    private void AppendConsole(string text)
    {
        var combined = _console.Text + text;
        _console.Text = combined.Length > ConsoleMaxChars ? combined[^ConsoleMaxChars..] : combined;
    }

    private void Show()
    {
        _watches.ItemsSource = _watchValues
            .Select(w => w.Error is { } e ? $"{w.Expression}: {e.Message}" : $"{w.Expression} = {w.Value?.Result}")
            .ToList();
    }

    private void ShowStatus(string message) => _status.Text = message;

    private static TextBlock Heading(string text)
    {
        var heading = new TextBlock { Text = text, FontSize = 11, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Thickness(0, 2, 0, 0) };
        DockPanel.SetDock(heading, Dock.Top);
        return heading;
    }

    private static void Submit(KeyEventArgs e, TextBox box, Action<string> submit)
    {
        if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(box.Text))
        {
            return;
        }

        submit(box.Text.Trim());
        box.Text = string.Empty;
        e.Handled = true;
    }
}
