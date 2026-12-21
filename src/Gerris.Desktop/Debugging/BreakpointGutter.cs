using Avalonia.Threading;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Breakpoints;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// Binds the gutter of the shown document to the engine's <see cref="BreakpointStore"/>, the store MCP writes.
/// Gutter clicks and <see cref="ToggleAtCaret"/> change the store; store and session changes, from any thread, are
/// posted to the dispatcher captured at construction and coalesced into one redraw. Text edits move the stored
/// breakpoints with their lines. The store is engine-level, so a breakpoint survives closing its tab.
/// </summary>
internal sealed class BreakpointGutter
{
    private readonly GerrisEngine _engine;
    private readonly EditorTabs _tabs;
    private readonly CodeEditor _editor;
    private readonly Dispatcher _dispatcher;
    private BreakpointStore? _store;
    private DebugSession? _session;
    private string? _path;
    private int _refreshQueued;

    /// <summary>Connects the gutter of <paramref name="editor"/> to the breakpoints of the tab it shows. Must run on the UI thread.</summary>
    public BreakpointGutter(GerrisEngine engine, EditorTabs tabs, CodeEditor editor)
    {
        _engine = engine;
        _tabs = tabs;
        _editor = editor;
        _dispatcher = Dispatcher.UIThread;
        tabs.ActiveChanged += OnActiveChanged;
        editor.Markers.LineClicked += OnLineClicked;
        editor.Markers.Edited += OnEdited;
        engine.Debugging.Changed += Queue;
    }

    /// <summary>Toggles the breakpoint on the 0-based <paramref name="line"/> of the shown document: removes it if set, adds it otherwise.</summary>
    public OperationResult<Unit> ToggleLine(int line)
    {
        if (_path is null || _store is null)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "Open a file in a workspace to set breakpoints.");
        }

        var result = _store.Find(_path, line + 1) is null
            ? _store.Add(_path, line + 1)
            : _store.Remove(_path, line + 1);
        Refresh();
        return result.Error is { } error ? OperationResult<Unit>.Failure(error) : OperationResult<Unit>.Success(default);
    }

    /// <summary>Toggles the breakpoint on the caret's line of the shown document (the F9 command).</summary>
    public OperationResult<Unit> ToggleAtCaret()
    {
        if (_editor.Session is not { } session)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "Open a file to set a breakpoint.");
        }

        var line = session.Mirror.Text.GetLineByOffset(session.Selection.Caret).LineNumber - 1;
        return ToggleLine(line);
    }

    private void OnActiveChanged()
    {
        _path = _tabs.Active?.Open.Location.Absolute.Value;
        Sync();
    }

    private void OnLineClicked(int line) => ToggleLine(line);

    /// <summary>
    /// Moves the stored breakpoints the edit moved: each is removed at its old line and added at its new one with
    /// its condition, hit condition, log message and enabled flag. A breakpoint whose line was deleted is removed.
    /// A breakpoint moved onto a line that already has one collapses into it.
    /// </summary>
    private void OnEdited()
    {
        var moves = _editor.Markers.BreakpointMoves();
        if (moves.Count == 0 || _store is null || _path is null)
        {
            return;
        }

        var kept = new List<(StoredBreakpoint Stored, int To)>(moves.Count);
        foreach (var (from, to) in moves)
        {
            if (_store.Find(_path, from + 1) is { } stored)
            {
                kept.Add((stored, to));
            }
        }

        foreach (var (stored, _) in kept)
        {
            _store.Remove(_path, stored.Line);
        }

        foreach (var (stored, to) in kept)
        {
            if (to >= 0)
            {
                _store.Add(_path, to + 1, stored.Condition, stored.HitCondition, stored.LogMessage, stored.Enabled);
            }
        }

        Refresh();
    }

    /// <summary>Any thread: a store or session change asks for one redraw on the UI thread.</summary>
    private void Queue()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
        {
            _dispatcher.Post(Sync);
        }
    }

    private void Sync()
    {
        Volatile.Write(ref _refreshQueued, 0);
        Follow();
        Refresh();
    }

    /// <summary>Re-subscribes to the engine's current store and running session. UI thread only.</summary>
    private void Follow()
    {
        if (!ReferenceEquals(_engine.Breakpoints, _store))
        {
            if (_store is not null)
            {
                _store.Changed -= OnStoreChanged;
            }

            _store = _engine.Breakpoints;
            if (_store is not null)
            {
                _store.Changed += OnStoreChanged;
            }
        }

        var session = _engine.Debugging.Active?.Session;
        if (!ReferenceEquals(session, _session))
        {
            if (_session is not null)
            {
                _session.BreakpointsChanged -= Queue;
            }

            _session = session;
            if (_session is not null)
            {
                _session.BreakpointsChanged += Queue;
            }
        }
    }

    private void OnStoreChanged(BreakpointStoreChange change) => Queue();

    /// <summary>Shows the shown document's breakpoints as the store and the running session see them now. UI thread only.</summary>
    private void Refresh()
    {
        var stored = _store is not null && _path is not null ? _store.InFile(_path) : [];
        HashSet<int>? verified = null;
        if (_session is not null)
        {
            verified = [];
            var fileKey = stored.Count > 0 ? stored[0].FileKey : null;
            foreach (var breakpoint in _session.Breakpoints)
            {
                if (breakpoint.Verified && breakpoint.Requested.FileKey == fileKey)
                {
                    verified.Add(breakpoint.Requested.Line);
                }
            }
        }

        _editor.Markers.ReplaceBreakpoints(stored.Select(breakpoint => (breakpoint.Line - 1, LookOf(breakpoint, verified))));
    }

    /// <summary>Disabled wins over unverified, unverified over conditional. Without a running session nothing is unverified.</summary>
    private static BreakpointLook LookOf(StoredBreakpoint breakpoint, HashSet<int>? verified)
    {
        if (!breakpoint.Enabled)
        {
            return BreakpointLook.Disabled;
        }

        if (verified is not null && !verified.Contains(breakpoint.Line))
        {
            return BreakpointLook.Unverified;
        }

        return breakpoint.Condition is null && breakpoint.HitCondition is null && breakpoint.LogMessage is null
            ? BreakpointLook.Verified
            : BreakpointLook.Conditional;
    }
}
