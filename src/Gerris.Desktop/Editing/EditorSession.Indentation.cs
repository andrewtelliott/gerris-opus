using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Editing;

/// <summary>The document's language and the indentation commands (<see cref="IndentCommands"/>). Each command is one core batch, so one undo step.</summary>
internal sealed partial class EditorSession
{
    /// <summary>
    /// The language whose editing settings the commands use. Null (nothing detected yet, or a document without a
    /// path) means <see cref="IndentationSettings.Default"/> and <see cref="CommentSettings.None"/>.
    /// </summary>
    public LanguageDefinition? Language
    {
        get => _language;
        set
        {
            if (_language != value)
            {
                _language = value;
                LanguageChanged?.Invoke();
            }
        }
    }

    private LanguageDefinition? _language;

    /// <summary>Raised when <see cref="Language"/> is set to a different language. UI thread only.</summary>
    public event Action? LanguageChanged;

    /// <summary>
    /// Tab: indents the lines of a selection that spans lines, otherwise replaces the selection with one
    /// indentation unit. False when nothing was committed.
    /// </summary>
    public bool Indent() => CommitIndentation(outdent: false);

    /// <summary>Shift+Tab: removes up to one indentation level from every line the selection touches. False when there was none to remove.</summary>
    public bool Outdent() => CommitIndentation(outdent: true);

    private bool CommitIndentation(bool outdent)
    {
        var indentation = Language?.Indentation ?? IndentationSettings.Default;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            Mirror.Flush();
            var change = outdent
                ? IndentCommands.Outdent(Mirror.Snapshot, Selection, indentation)
                : IndentCommands.Indent(Mirror.Snapshot, Selection, indentation);
            if (change is null)
            {
                return false;
            }

            var committed = Document.ApplyEdits(Mirror.Version, change.Edits);
            if (committed.IsSuccess)
            {
                // The replay puts a bare caret; the command's selection (the same text as before) replaces it.
                _own = (committed.Value.NewVersion, change.Selection.Caret);
                Mirror.Flush();
                if (Mirror.Version == committed.Value.NewVersion && Selection != change.Selection)
                {
                    Select(change.Selection);
                }

                return true;
            }
        }

        return false;
    }
}
