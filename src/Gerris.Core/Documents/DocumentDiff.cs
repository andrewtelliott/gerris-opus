using Gerris.Core.Results;

namespace Gerris.Core.Documents;

/// <summary>
/// The differences of an open document against its saved text. <see cref="FinalNewlineChanged"/> is set when the two
/// texts differ only in whether they end with a newline: the lines are identical, so <see cref="Lines"/> is empty.
/// </summary>
public sealed record DocumentChanges(IReadOnlyList<DiffLine> Lines, bool FinalNewlineChanged);

/// <summary>Differences between an open document's text and what is on disk.</summary>
public static class DocumentDiff
{
    /// <summary>
    /// The changes between the file on disk (the saved text) and the document's current text. Fails with the load
    /// error when the file cannot be read, and with <c>limit_exceeded</c> as <see cref="LineDiff.Compare"/> does.
    /// </summary>
    public static OperationResult<DocumentChanges> AgainstSaved(OpenDocument open)
    {
        ArgumentNullException.ThrowIfNull(open);
        var saved = DocumentLoader.Load(open.Location.Absolute.Value);
        if (!saved.IsSuccess)
        {
            return OperationResult<DocumentChanges>.Failure(saved.Error!);
        }

        var savedText = saved.Value.Document.Snapshot.GetText();
        var currentText = open.Document.Current.Snapshot.GetText();
        var lines = LineDiff.Compare(savedText, currentText);
        if (!lines.IsSuccess)
        {
            return OperationResult<DocumentChanges>.Failure(lines.Error!);
        }

        return OperationResult.Success(new DocumentChanges(lines.Value, EndsWithNewline(savedText) != EndsWithNewline(currentText)));
    }

    private static bool EndsWithNewline(string text) => text.Length > 0 && text[^1] == '\n';
}
