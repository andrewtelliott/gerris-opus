using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>Replace <see cref="Range"/> (in the coordinates of the version the edit was made against) with <see cref="NewText"/>.</summary>
public sealed record TextEdit(TextRange Range, string NewText)
{
    public static TextEdit Insert(int offset, string text) => new(TextRange.Caret(offset), text);

    public static TextEdit Delete(int start, int length) => new(TextRange.FromStartLength(start, length), string.Empty);

    public static TextEdit Replace(int start, int length, string text) => new(TextRange.FromStartLength(start, length), text);
}

/// <summary>Why a document changed; lets consumers (editor mirror, language servers, MCP) react appropriately.</summary>
public enum ChangeReason
{
    Edit,
    Undo,
    Redo,
    Reload,
}

/// <summary>
/// One committed change: <see cref="Edits"/> are in <see cref="OldVersion"/> coordinates, sorted by position and
/// non-overlapping, so applying them from last to first to the old text yields the new text.
/// </summary>
public sealed record DocumentChange(DocumentVersion OldVersion, DocumentVersion NewVersion, IReadOnlyList<TextEdit> Edits, ChangeReason Reason);

/// <summary>A consistent capture of a document for saving: its version, text, and content identity.</summary>
public sealed record SavePoint(DocumentVersion Version, Gerris.Core.Text.TextSnapshot Snapshot, long ContentState);
