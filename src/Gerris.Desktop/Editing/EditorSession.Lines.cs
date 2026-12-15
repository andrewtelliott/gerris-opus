namespace Gerris.Desktop.Editing;

/// <summary>Whole-line commands (<see cref="LineCommands"/>). Each is one core edit, so one undo step.</summary>
internal sealed partial class EditorSession
{
    /// <summary>Copies the lines the selection touches directly below them and moves the selection onto the copy.</summary>
    public bool DuplicateLines() => CommitLines(delete: false);

    /// <summary>Removes the lines the selection touches, terminators included. False when there was nothing to remove.</summary>
    public bool DeleteLines() => CommitLines(delete: true);

    private bool CommitLines(bool delete)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            Mirror.Flush();
            var command = delete
                ? LineCommands.Delete(Mirror.Snapshot, Selection)
                : LineCommands.Duplicate(Mirror.Snapshot, Selection, Document.Format.NewlineText);
            if (command is not { } line)
            {
                return false;
            }

            var committed = Document.ApplyEdits(Mirror.Version, [line.Edit]);
            if (committed.IsSuccess)
            {
                // The replay puts a bare caret; the command's selection (the copy, for duplicate) replaces it.
                _own = (committed.Value.NewVersion, line.Selection.Caret);
                Mirror.Flush();
                if (Mirror.Version == committed.Value.NewVersion && Selection != line.Selection)
                {
                    Select(line.Selection);
                }

                return true;
            }
        }

        return false;
    }
}
