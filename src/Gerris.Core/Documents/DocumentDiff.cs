using Gerris.Core.Results;

namespace Gerris.Core.Documents;

/// <summary>Differences between an open document's text and what is on disk.</summary>
public static class DocumentDiff
{
    /// <summary>
    /// The changed lines between the file on disk (the saved text) and the document's current text. Fails with the
    /// load error when the file cannot be read, and with <c>limit_exceeded</c> as <see cref="LineDiff.Compare"/> does.
    /// </summary>
    public static OperationResult<IReadOnlyList<DiffLine>> AgainstSaved(OpenDocument open)
    {
        ArgumentNullException.ThrowIfNull(open);
        var saved = DocumentLoader.Load(open.Location.Absolute.Value);
        if (!saved.IsSuccess)
        {
            return OperationResult<IReadOnlyList<DiffLine>>.Failure(saved.Error!);
        }

        return LineDiff.Compare(saved.Value.Document.Snapshot.GetText(), open.Document.Current.Snapshot.GetText());
    }
}
