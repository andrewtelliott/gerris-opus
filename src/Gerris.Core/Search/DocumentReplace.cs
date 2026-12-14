using Gerris.Core.Documents;
using Gerris.Core.Results;

namespace Gerris.Core.Search;

/// <summary>A replacement preview tied to the document version it was computed against.</summary>
public sealed record DocumentReplacePreview(DocumentVersion Version, ReplacementPreview Preview);

/// <summary>
/// Find/replace on one open document through the normal edit path: a preview records the version it saw, and applying
/// it is a single version-checked <see cref="Document.ApplyEdits"/> batch, so a replace-all is one undo step and a
/// preview made stale by later edits is rejected (<c>stale_version</c>) instead of corrupting text.
/// </summary>
public static class DocumentReplace
{
    public static OperationResult<DocumentReplacePreview> Preview(Document document, SearchQuery query, string replacement, int maxMatches = int.MaxValue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var pattern = SearchPattern.Create(query);
        if (!pattern.IsSuccess)
        {
            return OperationResult<DocumentReplacePreview>.Failure(pattern.Error);
        }

        using var snapshot = document.CaptureSnapshot();
        var preview = pattern.Value.PreviewReplace(snapshot.Text, replacement, maxMatches, cancellationToken);
        return preview.IsSuccess
            ? OperationResult.Success(new DocumentReplacePreview(snapshot.Version, preview.Value))
            : OperationResult<DocumentReplacePreview>.Failure(preview.Error);
    }

    /// <summary>Applies a preview as one edit batch; fails without changes if the document moved past the preview's version.</summary>
    public static OperationResult<DocumentChange> Apply(Document document, DocumentReplacePreview preview)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(preview);
        return document.ApplyEdits(preview.Version, preview.Preview.ToEdits());
    }

    /// <summary>Replaces every match in the current text as one undoable change.</summary>
    public static OperationResult<DocumentChange> ReplaceAll(Document document, SearchQuery query, string replacement, CancellationToken cancellationToken = default)
    {
        var preview = Preview(document, query, replacement, int.MaxValue, cancellationToken);
        return preview.IsSuccess ? Apply(document, preview.Value) : OperationResult<DocumentChange>.Failure(preview.Error);
    }
}
