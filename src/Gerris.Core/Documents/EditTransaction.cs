using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>What a staged transaction would do to one document.</summary>
/// <param name="Edits">Staged edits, sorted, in <paramref name="BaseVersion"/> coordinates.</param>
/// <param name="Original">The text the edits were staged against.</param>
/// <param name="Proposed">The text after the edits (computed on a private fork; the document is untouched).</param>
public sealed record DocumentPreview(DocumentId Id, DocumentVersion BaseVersion, IReadOnlyList<TextEdit> Edits, TextSnapshot Original, TextSnapshot Proposed);

/// <summary>
/// Stages edits to several documents, previews them without changing anything, then commits them all-or-nothing
/// <em>in memory</em>: if any document moved past the version its edits were staged against, no document changes.
/// Commit never writes files; saving the changed documents afterwards is separate and per file, so disk writes
/// across files are not atomic. Rollback (or Dispose) discards the stage.
/// </summary>
public sealed class EditTransaction(DocumentRegistry registry) : IDisposable
{
    private readonly List<Staged> _staged = [];
    private readonly Lock _gate = new();
    private bool _finished;

    /// <summary>
    /// Adds <paramref name="edits"/> for the document at <paramref name="path"/> (opened if needed), made against
    /// <paramref name="expectedVersion"/>. Edits staged for one document must share a version and not overlap.
    /// </summary>
    public OperationResult<Unit> Stage(string path, DocumentVersion expectedVersion, IReadOnlyList<TextEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        lock (_gate)
        {
            if (_finished)
            {
                return Finished();
            }

            var wasOpen = registry.Find(path) is not null;
            var opened = registry.Open(path);
            if (!opened.IsSuccess)
            {
                return OperationResult<Unit>.Failure(opened.Error);
            }

            var open = opened.Value;
            var index = _staged.FindIndex(s => s.Open == open);
            var existing = index >= 0 ? _staged[index] : null;
            if (existing is not null && existing.Snapshot.Version != expectedVersion)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.StaleVersion,
                    $"'{open.Id}' already has edits staged against version {existing.Snapshot.Version}, not {expectedVersion}.");
            }

            var snapshot = existing?.Snapshot ?? open.Document.CaptureSnapshot();
            if (snapshot.Version != expectedVersion)
            {
                snapshot.Dispose();
                CloseIfOpenedHere(open, !wasOpen);
                return OperationResult<Unit>.Failure(ErrorCodes.StaleVersion,
                    $"Edits for '{open.Id}' were made against version {expectedVersion} but it is at version {snapshot.Version}.",
                    new Dictionary<string, string> { ["document"] = open.Id.ToString(), ["expected"] = expectedVersion.ToString(), ["actual"] = snapshot.Version.ToString() });
            }

            var combined = Document.Sort([.. existing?.Edits ?? [], .. edits]);
            var invalid = Document.ValidateSorted(combined, snapshot.Text.Length);
            if (invalid is not null)
            {
                if (existing is null)
                {
                    snapshot.Dispose();
                    CloseIfOpenedHere(open, !wasOpen);
                }

                return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, $"'{open.Id}': {invalid}");
            }

            var staged = new Staged(open, snapshot, combined, existing?.OpenedHere ?? !wasOpen);
            if (index >= 0)
            {
                _staged[index] = staged;
            }
            else
            {
                _staged.Add(staged);
            }

            return OperationResult.Success(Unit.Value);
        }
    }

    /// <summary>Proposed result per document, in staging order. Nothing is applied.</summary>
    public IReadOnlyList<DocumentPreview> Preview()
    {
        lock (_gate)
        {
            return [.. _staged.Select(s => new DocumentPreview(s.Open.Id, s.Snapshot.Version, s.Edits, s.Snapshot.Text, Propose(s)))];
        }
    }

    /// <summary>
    /// Applies every staged batch, one new version and undo step per document, or none of them. On failure the
    /// error names the document (<c>details.document</c>) and the stage is kept for inspection until rolled back.
    /// </summary>
    public OperationResult<IReadOnlyList<DocumentChange>> Commit()
    {
        lock (_gate)
        {
            if (_finished)
            {
                return OperationResult<IReadOnlyList<DocumentChange>>.Failure(ErrorCodes.InvalidState, "The transaction was already committed or rolled back.");
            }

            var batches = _staged.Select(s => (s.Open.Document, s.Snapshot.Version, (IReadOnlyList<TextEdit>)s.Edits)).ToList();
            var result = Document.CommitAll(batches, out var failed);
            if (!result.IsSuccess)
            {
                var details = new Dictionary<string, string>(result.Error.Details ?? new Dictionary<string, string>()) { ["document"] = _staged[failed].Open.Id.ToString() };
                return OperationResult<IReadOnlyList<DocumentChange>>.Failure(result.Error.Code, $"'{_staged[failed].Open.Id}': {result.Error.Message} No document was changed.", details);
            }

            Finish(closeOpenedDocuments: false);
            return result;
        }
    }

    /// <summary>Discards the stage; documents opened only for staging are closed again.</summary>
    public void Rollback()
    {
        lock (_gate)
        {
            if (!_finished)
            {
                Finish(closeOpenedDocuments: true);
            }
        }
    }

    public void Dispose() => Rollback();

    private static TextSnapshot Propose(Staged staged)
    {
        var buffer = TextBuffer.Fork(staged.Snapshot.Text);
        for (var i = staged.Edits.Count - 1; i >= 0; i--)
        {
            buffer.Replace(staged.Edits[i].Range.Start, staged.Edits[i].Range.Length, staged.Edits[i].NewText);
        }

        return buffer.Snapshot;
    }

    private static OperationResult<Unit> Finished() =>
        OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The transaction was already committed or rolled back.");

    private void Finish(bool closeOpenedDocuments)
    {
        foreach (var staged in _staged)
        {
            staged.Snapshot.Dispose();
            CloseIfOpenedHere(staged.Open, closeOpenedDocuments && staged.OpenedHere);
        }

        _staged.Clear();
        _finished = true;
    }

    private void CloseIfOpenedHere(OpenDocument open, bool openedHere)
    {
        if (openedHere)
        {
            registry.Close(open.Id, DirtyClosePolicy.Reject);
        }
    }

    private sealed record Staged(OpenDocument Open, DocumentSnapshot Snapshot, List<TextEdit> Edits, bool OpenedHere);
}
