using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Navigation;

/// <summary>
/// Connects the navigation history to the editor: it reads the caret's position, opens a new location and records the
/// position it left, and steps back or forward by reopening the file and placing the caret. Restoring a position does
/// not record one. UI thread only.
/// </summary>
internal sealed class NavigationController(GerrisEngine engine, EditorTabs tabs, CodeEditor editor)
{
    private readonly NavigationHistory _history = new();

    /// <summary>
    /// Opens <paramref name="path"/> as a new location. The position being left is recorded only when the file opens, so a
    /// failed open leaves the history as it was.
    /// </summary>
    public OperationResult<EditorTab> OpenNewLocation(WorkspacePath path)
    {
        var left = CurrentPosition();
        var opened = tabs.Open(path.Value);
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
        if (engine.Workspaces.Current is not { } workspace)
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
        var opened = tabs.Open(target.Path.Value);
        if (opened.Error is { } error)
        {
            return OperationResult<NavigationStep>.Failure(error);
        }

        // The position is clamped by GoTo: the text may have shrunk since it was recorded.
        var session = editor.Session!;
        session.GoTo(Math.Min(target.Line, session.Mirror.Snapshot.LineCount), target.Column);
        editor.TextArea.Caret.BringCaretToView();
        return result;
    }

    private NavigationPosition? CurrentPosition()
    {
        if (tabs.Active is not { } tab || editor.Session is not { } session)
        {
            return null;
        }

        session.Mirror.Flush();
        var text = session.Mirror.Snapshot;
        var offset = session.Selection.Caret;
        var index = text.GetLineIndex(offset);
        return new NavigationPosition(tab.Open.Location.Relative, index + 1, offset - text.GetLineStart(index) + 1);
    }
}
