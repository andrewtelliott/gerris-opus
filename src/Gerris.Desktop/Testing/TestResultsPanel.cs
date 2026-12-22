using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Build;
using Gerris.Desktop.Git;
using Gerris.Engine;
using Gerris.Tools.Testing;

namespace Gerris.Desktop.Testing;

/// <summary>
/// The test region of the bottom panel: Run and Cancel buttons, the status of the newest test run, its cases and the
/// failure message of the selected case. It shows the engine's <see cref="TestRunService"/> runs, so a run that an MCP
/// client started appears here too. It starts and cancels only through <see cref="TestCommands"/>. Snapshots are read
/// on a worker thread, coalesced, and dropped when the run they belong to is no longer the one shown.
/// </summary>
internal sealed class TestResultsPanel : Grid
{
    private const int MaxCases = 5000;
    private const string UntrustedMessage = "This folder is not trusted, so tests cannot run here. Use Trust this folder to allow them.";

    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly GerrisEngine _engine;
    private readonly Button _runButton = new() { Name = "TestRun", Content = "Run tests", Margin = new Thickness(4, 2) };
    private readonly Button _cancel = new() { Name = "TestCancel", Content = "Cancel", Margin = new Thickness(4, 2), IsEnabled = false };
    private readonly Button _trust = new() { Name = "TestTrust", Content = "Trust this folder", Margin = new Thickness(4, 2), IsVisible = false };
    private readonly TextBlock _status = new() { Name = "TestStatus", Margin = new Thickness(8, 2), FontSize = 11 };
    private readonly ListBox _cases = new() { Name = "TestCases" };
    private readonly TextBox _detail = new() { Name = "TestDetail", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };

    private readonly HashSet<string> _startedIds = [];   // runs this panel started and has not released
    private readonly Action<string, int, int> _openAt;

    private TestRunService? _runs;
    private TestRun? _run;
    private bool _trusted;
    private int _generation;            // bumped when another run is adopted or the workspace changes
    private bool _snapshotInFlight;
    private bool _snapshotDirty;        // a change arrived while a snapshot was being read
    private int _redrawPending;         // 0/1; set from any thread so change events coalesce
    private bool _restoringSelection;

    /// <summary>Creates the panel. The engine's test run service is read when the panel is attached. <paramref name="openAt"/> opens a failed case's source file at its line.</summary>
    public TestResultsPanel(GerrisEngine engine, Action<string, int, int> openAt)
    {
        Avalonia.Automation.AutomationProperties.SetName(_detail, "Test detail");
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(openAt);
        _engine = engine;
        _openAt = openAt;

        _runButton.Click += (_, _) => RunTests();
        _cancel.Click += (_, _) => Invoke(TestCommands.CancelId);
        _trust.Click += (_, _) => GrantTrust();
        _cases.SelectionChanged += (_, _) => ShowSelectedDetail();
        _cases.DoubleTapped += (_, _) => OpenSelectedSource();

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Children = { _runButton, _cancel, _trust, _status } };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*") };
        Grid.SetColumn(_cases, 0);
        Grid.SetColumn(_detail, 1);
        body.Children.Add(_cases);
        body.Children.Add(_detail);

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
        ReleaseStarted(closing: true);
        Unbind();
    }

    // Any thread.
    private void OnWorkspaceChanged(Workspace? _) => _dispatcher.Post(Rebind);

    // Any thread: a new run may have started; re-read the newest one on the UI thread.
    private void OnStarted(TestRun _) => _dispatcher.Post(Refresh);

    // Any thread: coalesce output bursts into at most one snapshot request in flight.
    private void OnRunChanged()
    {
        if (Interlocked.Exchange(ref _redrawPending, 1) == 0)
        {
            _dispatcher.Post(RequestSnapshot);
        }
    }

    private void Rebind()
    {
        Unbind();
        _generation++;
        _startedIds.Clear();
        _trusted = false;
        _trust.IsVisible = false;
        _runs = _engine.TestRuns;
        if (_engine.Workspaces.Current is not { } workspace || _runs is null)
        {
            _status.Text = "No workspace is open.";
            _runButton.IsEnabled = false;
            return;
        }

        _runs.Started += OnStarted;
        LoadTrustAsync(workspace.Root, _generation);
    }

    private void Unbind()
    {
        if (_runs is not null)
        {
            _runs.Started -= OnStarted;
        }

        DetachRun();
        _runs = null;
    }

    private void DetachRun()
    {
        if (_run is not null)
        {
            _run.Execution.Changed -= OnRunChanged;
        }

        _run = null;
    }

    private async void LoadTrustAsync(WorkspaceRoot root, int generation)
    {
        try
        {
            var trusted = await Task.Run(() => _engine.IsTrusted(root));
            if (generation != _generation)
            {
                return;
            }

            _trusted = trusted;
            _trust.IsVisible = !trusted;
            Refresh();
        }
        catch (Exception ex) when (generation == _generation)
        {
            _status.Text = $"Could not read the trust state of this folder: {ex.Message}";
        }
    }

    private void Refresh()
    {
        if (_runs is null)
        {
            return;
        }

        var latest = _runs.List().LastOrDefault();
        if (latest is null)
        {
            _runButton.IsEnabled = true;
            _status.Text = _trusted ? "No test run yet. Run starts the test project found in this workspace." : UntrustedMessage;
            return;
        }

        if (ReferenceEquals(latest, _run))
        {
            return;
        }

        DetachRun();
        _generation++;
        _run = latest;
        ReleaseStarted(closing: false);
        _cases.Items.Clear();
        _detail.Text = string.Empty;
        latest.Execution.Changed += OnRunChanged;
        OnRunChanged();
    }

    private void RequestSnapshot()
    {
        Interlocked.Exchange(ref _redrawPending, 0);
        if (_run is null)
        {
            return;
        }

        if (_snapshotInFlight)
        {
            _snapshotDirty = true;
            return;
        }

        _snapshotInFlight = true;
        ReadSnapshotAsync(_run, _generation);
    }

    private async void ReadSnapshotAsync(TestRun run, int generation)
    {
        try
        {
            var snapshot = await Task.Run(run.Snapshot);
            if (generation == _generation)
            {
                Show(snapshot);
            }
        }
        catch (Exception ex) when (generation == _generation)
        {
            _status.Text = $"Could not read the test results: {ex.Message}";
        }
        finally
        {
            _snapshotInFlight = false;
        }

        if (_snapshotDirty)
        {
            _snapshotDirty = false;
            RequestSnapshot();
        }
    }

    private void Show(TestRunSnapshot snapshot)
    {
        var running = snapshot.Status == TestRunStatus.Running;
        _runButton.IsEnabled = !running;
        _cancel.IsEnabled = running;
        _status.Text = Describe(snapshot);

        var selected = (_cases.SelectedItem as CaseRow)?.Result.Name;
        var selectedIndex = -1;
        _restoringSelection = true;
        _cases.Items.Clear();
        foreach (var result in snapshot.Cases.Take(MaxCases))
        {
            if (result.Name == selected)
            {
                selectedIndex = _cases.Items.Count;
            }

            _cases.Items.Add(new CaseRow(result));
        }

        _cases.SelectedIndex = selectedIndex;
        _restoringSelection = false;
        ShowSelectedDetail();
    }

    private void ShowSelectedDetail()
    {
        if (_restoringSelection)
        {
            return;
        }

        _detail.Text = _cases.SelectedItem is CaseRow { Result: var result }
            ? result.FailureMessage ?? $"{result.Name}: {result.RawOutcome}"
            : string.Empty;
    }

    private async void RunTests()
    {
        try
        {
            var result = await PanelCommands.InvokeResultAsync(_engine, TestCommands.RunId);
            if (!result.IsSuccess)
            {
                _status.Text = result.Error!.Message;
                return;
            }

            if (result.Value is { ValueKind: JsonValueKind.Object } value
                && value.TryGetProperty("runId", out var id) && id.GetString() is { } runId)
            {
                _startedIds.Add(runId);
            }
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
    }

    // Releases the finished runs this panel started; when the panel closes, every run it started (running ones are stopped).
    private void ReleaseStarted(bool closing)
    {
        foreach (var id in _startedIds.ToList())
        {
            var run = _runs?.List().FirstOrDefault(candidate => candidate.Execution.Id == id);
            if (run is null || closing || run.IsFinished)
            {
                _runs?.Release(id);
                _startedIds.Remove(id);
            }
        }
    }

    private void OpenSelectedSource()
    {
        if (_cases.SelectedItem is CaseRow { Result: { File: { } file, Line: { } line } })
        {
            _openAt(file, line, 1);
        }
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

    private static string Describe(TestRunSnapshot snapshot)
    {
        var counts = $"{snapshot.Passed} passed, {snapshot.Failed} failed, {snapshot.Skipped} skipped";
        var partial = snapshot.Partial ? " (partial: read from console output)" : string.Empty;
        return snapshot.Status switch
        {
            TestRunStatus.Running => $"Running: {counts}{partial}",
            TestRunStatus.Completed => $"Passed: {counts}",
            TestRunStatus.Cancelled => $"Cancelled: {counts}{partial}",
            TestRunStatus.NoMatch => "No test matched the filter.",
            _ => snapshot.Error is { } error ? $"Test run could not complete: {error}" : $"Failed: {counts}{partial}",
        };
    }

    private sealed record CaseRow(TestCaseResult Result)
    {
        public override string ToString() => $"{Result.RawOutcome}  {Result.Name}";
    }
}
