using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Navigation;

/// <summary>
/// Connects the navigation history to the editor: it reads the caret's position, opens a new location and records the
/// position it left, and steps back or forward by reopening the file and placing the caret. A user tab activation and a
/// go-to-line jump are new locations and record the position they leave. Restoring a position records nothing. UI thread only.
/// </summary>
internal sealed class NavigationController
{
    private readonly GerrisEngine _engine;
    private readonly EditorTabs _tabs;
    private readonly CodeEditor _editor;
    private readonly NavigationHistory _history = new();

    public NavigationController(GerrisEngine engine, EditorTabs tabs, CodeEditor editor)
    {
        _engine = engine;
        _tabs = tabs;
        _editor = editor;

        // The strip raises this before it switches away, so the caret is still where the user left it.
        tabs.UserActivating += () =>
        {
            if (editor.Session is { } session)
            {
                RecordLeft(session.Selection.Caret);
            }
        };

        // Raised with the caret offset from before the jump.
        editor.GoToLinePrompt.Jumped += RecordLeft;
    }

    /// <summary>
    /// Opens <paramref name="path"/> as a new location. The position being left is recorded only when the file opens, so a
    /// failed open leaves the history as it was.
    /// </summary>
    public OperationResult<EditorTab> OpenNewLocation(WorkspacePath path)
    {
        var left = CurrentPosition();
        var opened = _tabs.Open(path.Value);
        if (opened.IsSuccess && left is { } position)
        {
            _history.Record(position);
        }

        return opened;
    }

    /// <summary>Moves to the newest earlier position whose file still exists. Files that no longer exist are reported in the result's <see cref="NavigationStep.Skipped"/>.</summary>
    public OperationResult<NavigationStep> Back() => Go(_history.Back);

    /// <summary>Moves to the newest later position whose file still exists, the mirror of <see cref="Back"/>.</summary>
    public OperationResult<NavigationStep> Forward() => Go(_history.Forward);

    private OperationResult<NavigationStep> Go(Func<NavigationPosition, Func<WorkspacePath, bool>, OperationResult<NavigationStep>> step)
    {
        if (_engine.Workspaces.Current is not { } workspace)
        {
            return OperationResult<NavigationStep>.Failure(ErrorCodes.InvalidState, "No workspace is open.");
        }

        if (CurrentPosition() is not { } current)
        {
            return OperationResult<NavigationStep>.Failure(ErrorCodes.InvalidState, "No file is open.");
        }

        var result = step(current, path => workspace.Documents.Find(path.Value) is not null || workspace.Files.GetMetadata(path.Value).IsSuccess);
        if (!result.IsSuccess)
        {
            return result;
        }

        var target = result.Value.Target;
        var opened = _tabs.Open(target.Path.Value);
        if (opened.Error is { } error)
        {
            return OperationResult<NavigationStep>.Failure(error);
        }

        // The position is clamped by GoTo: the text may have shrunk since it was recorded.
        var session = _editor.Session!;
        session.GoTo(Math.Min(target.Line, session.Mirror.Snapshot.LineCount), target.Column);
        _editor.TextArea.Caret.BringCaretToView();
        return result;
    }

    /// <summary>Records the position of <paramref name="offset"/> in the active document as the one being left.</summary>
    private void RecordLeft(int offset)
    {
        if (_tabs.Active is { } tab && _editor.Session is { } session)
        {
            _history.Record(PositionAt(tab, session, offset));
        }
    }

    private NavigationPosition? CurrentPosition() =>
        _tabs.Active is { } tab && _editor.Session is { } session ? PositionAt(tab, session, session.Selection.Caret) : null;

    private static NavigationPosition PositionAt(EditorTab tab, EditorSession session, int offset)
    {
        session.Mirror.Flush();
        var text = session.Mirror.Snapshot;
        var index = text.GetLineIndex(offset);
        return new NavigationPosition(tab.Open.Location.Relative, index + 1, offset - text.GetLineStart(index) + 1);
    }
}
