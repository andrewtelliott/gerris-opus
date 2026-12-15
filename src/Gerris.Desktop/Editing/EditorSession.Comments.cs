using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Editing;

/// <summary>The comment command (<see cref="CommentCommands"/>).</summary>
internal sealed partial class EditorSession
{
    /// <summary>
    /// Comments or uncomments the lines the selection touches with the <see cref="Language"/>'s line marker, or its
    /// block markers when it has no line marker, as one core batch (one undo step). The selection keeps covering
    /// the same text. False when nothing was committed: no language, a language without comment markers, or only
    /// blank lines.
    /// </summary>
    public bool ToggleLineComment()
    {
        var comments = Language?.Comments ?? CommentSettings.None;
        var tabSize = (Language?.Indentation ?? IndentationSettings.Default).Size;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            Mirror.Flush();
            if (CommentCommands.Toggle(Mirror.Snapshot, Selection, comments, tabSize) is not { } toggle)
            {
                return false;
            }

            var committed = Document.ApplyEdits(Mirror.Version, toggle.Edits);
            if (committed.IsSuccess)
            {
                // The replay moves the selection as it does for anyone's edits, which takes a marker added exactly
                // at its end into it; the command's selection (the same text as before) replaces that.
                Mirror.Flush();
                if (Mirror.Version == committed.Value.NewVersion && Selection != toggle.Selection)
                {
                    Select(toggle.Selection);
                }

                return true;
            }
        }

        return false;
    }
}
