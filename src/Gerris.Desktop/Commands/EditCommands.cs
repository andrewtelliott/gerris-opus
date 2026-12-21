using Avalonia.Controls;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Commands;

/// <summary>
/// The Edit menu's commands. Each acts on the control that has the focus: the editor when the editor has it, or a text
/// box when one does (the commit message, a branch name). A text box keeps its own edits, so the editor never takes a
/// copy or paste meant for a text box. With neither focused, a command fails rather than editing something unexpected.
/// Undo and redo act only on the editor, because a text box exposes no history to the menu.
/// </summary>
internal sealed class EditCommands(CodeEditor editor)
{
    public const string UndoCommand = "gerris.edit.undo";
    public const string RedoCommand = "gerris.edit.redo";
    public const string CutCommand = "gerris.edit.cut";
    public const string CopyCommand = "gerris.edit.copy";
    public const string PasteCommand = "gerris.edit.paste";
    public const string SelectAllCommand = "gerris.edit.select-all";

    /// <summary>The commands in menu order, with their titles.</summary>
    internal static readonly (string Id, string Title)[] Commands =
    [
        (UndoCommand, "Undo"),
        (RedoCommand, "Redo"),
        (CutCommand, "Cut"),
        (CopyCommand, "Copy"),
        (PasteCommand, "Paste"),
        (SelectAllCommand, "Select All"),
    ];

    /// <summary>
    /// Whether the command can act now: the focused control is the editor with a document open, or a text box. Undo and
    /// redo also need history in the document. Other command IDs are always enabled.
    /// </summary>
    public bool IsEnabled(string commandId) => (commandId, Target()) switch
    {
        (UndoCommand, CodeEditor { Session: { } session }) => session.Document.CanUndo,
        (RedoCommand, CodeEditor { Session: { } session }) => session.Document.CanRedo,
        (UndoCommand or RedoCommand, _) => false,
        (_, CodeEditor { Session: not null }) => true,
        (_, TextBox) => true,
        (_, _) when Commands.Any(command => command.Id == commandId) => false,
        _ => true,
    };

    /// <summary>Runs the edit on the focused control. Call on the UI thread.</summary>
    public async Task<OperationResult<Unit>> RunAsync(string commandId)
    {
        switch (Target())
        {
            case TextBox box:
                return RunInTextBox(box, commandId);
            case CodeEditor { Session: { } session }:
                await RunInEditorAsync(session, commandId).ConfigureAwait(true);
                return OperationResult.Success();
            default:
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "Focus the editor or a text box first.");
        }
    }

    private Control? Target()
    {
        if (TopLevel.GetTopLevel(editor)?.FocusManager?.GetFocusedElement() is TextBox box)
        {
            return box;
        }

        return editor.IsKeyboardFocusWithin ? editor : null;
    }

    private static OperationResult<Unit> RunInTextBox(TextBox box, string commandId)
    {
        switch (commandId)
        {
            case CutCommand:
                box.Cut();
                return OperationResult.Success();
            case CopyCommand:
                box.Copy();
                return OperationResult.Success();
            case PasteCommand:
                box.Paste();
                return OperationResult.Success();
            case SelectAllCommand:
                box.SelectAll();
                return OperationResult.Success();
            default:
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "A text box has no undo history for the menu.");
        }
    }

    private static async Task RunInEditorAsync(EditorSession session, string commandId)
    {
        switch (commandId)
        {
            case UndoCommand:
                session.Undo();
                break;
            case RedoCommand:
                session.Redo();
                break;
            case CutCommand:
                await session.CutAsync().ConfigureAwait(true);
                break;
            case CopyCommand:
                await session.CopyAsync().ConfigureAwait(true);
                break;
            case PasteCommand:
                await session.PasteAsync().ConfigureAwait(true);
                break;
            case SelectAllCommand:
                session.SelectAll();
                break;
            default:
                throw new ArgumentException($"Not an edit command: {commandId}", nameof(commandId));
        }
    }
}
