using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;

namespace Gerris.Core.Search;

/// <param name="Column">Zero-based UTF-16 column of the match start within its line.</param>
/// <param name="LineText">The match's line without its terminator, capped at <see cref="WorkspaceSearch.MaxPreviewLength"/>.</param>
/// <param name="MatchText">The matched text's first <see cref="TextSearch.MaxMatchTextLength"/> UTF-16 units (never ending mid surrogate pair). The full length is <c>Range.Length</c>.</param>
public sealed record WorkspaceMatch(TextRange Range, int Line, int Column, string LineText, string MatchText);

/// <param name="Truncated">The file has more matches than <see cref="WorkspaceSearch.MaxMatchesPerFile"/>.</param>
public sealed record FileSearchHit(WorkspacePath Path, IReadOnlyList<WorkspaceMatch> Matches, bool Truncated);

/// <summary>Files passed over: binary content, over the size cap, or unreadable/undecodable.</summary>
public sealed record SearchSkips(int Binary, int TooLarge, int Unreadable);

/// <param name="NextCursor">Continue after the last returned file; null when the whole workspace was searched.</param>
public sealed record WorkspaceSearchPage(IReadOnlyList<FileSearchHit> Files, string? NextCursor, int FilesScanned, SearchSkips Skipped);

/// <param name="Text">A file name fragment, or a path fragment when it contains '/'.</param>
public sealed record FileNameQuery(string Text, bool MatchCase = false);

public enum FileNameMatchKind
{
    Exact,
    Prefix,
    Substring,
}

public sealed record FileNameMatch(WorkspacePath Path, FileNameMatchKind Kind);

/// <param name="Truncated">More files matched than were returned.</param>
public sealed record FileNameSearchResult(IReadOnlyList<FileNameMatch> Matches, bool Truncated, int FilesScanned);

/// <summary>
/// Searches the workspace one file at a time in a stable order (lexicographic by path segments), so memory holds one
/// file plus results, never the workspace. Excluded directories are never entered and links are not followed.
/// Open documents are searched as they are in the editor (unsaved edits included); other files are loaded with the
/// strict decoder, and binary, oversized or undecodable files are skipped and counted. Pages hold up to a number of
/// files with matches; the cursor is the last returned path, so paging resumes without rescanning earlier files.
/// </summary>
public sealed class WorkspaceSearch(WorkspaceRoot root, IgnoreRules exclusions, DocumentRegistry documents, LoadLimits? limits = null)
{
    public const int MaxMatchesPerFile = 1_000;
    public const int MaxPreviewLength = 300;
    public const long MaxFileBytes = 64L * 1024 * 1024;

    private readonly LoadLimits _limits = limits ?? LoadLimits.Default;

    /// <summary>
    /// Files whose name (or, for queries containing '/', workspace path) matches <paramref name="query"/>: exact
    /// matches first, then prefixes, then substrings; within each tier in stable path order. Excluded trees are not
    /// searched. Returns at most <paramref name="maxResults"/>, flagging truncation. Reads directory listings only.
    /// </summary>
    public OperationResult<FileNameSearchResult> FindFiles(FileNameQuery query, int maxResults, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var invalid = TextSearchValidation.ValidatePattern(query.Text);
        if (invalid is not null || maxResults < 1)
        {
            return OperationResult<FileNameSearchResult>.Failure(ErrorCodes.InvalidArgument, invalid ?? "The result limit must be positive.");
        }

        var comparison = query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var byPath = query.Text.Contains('/', StringComparison.Ordinal);
        var tiers = new[] { new List<FileNameMatch>(), new List<FileNameMatch>(), new List<FileNameMatch>() };
        var total = 0;
        var scanned = 0;
        try
        {
            foreach (var (path, _) in WorkspaceWalker.Files(root, exclusions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;
                var candidate = byPath ? path.Value : path.Name;
                FileNameMatchKind? kind = candidate.Equals(query.Text, comparison) ? FileNameMatchKind.Exact
                    : candidate.StartsWith(query.Text, comparison) ? FileNameMatchKind.Prefix
                    : candidate.Contains(query.Text, comparison) ? FileNameMatchKind.Substring
                    : null;
                if (kind is { } matched)
                {
                    total++;
                    var tier = tiers[(int)matched];
                    if (tier.Count < maxResults)
                    {
                        tier.Add(new FileNameMatch(path, matched));
                    }
                }
            }
        }
        catch (OperationCanceledException exception)
        {
            return OperationResult<FileNameSearchResult>.Failure(OperationError.FromException(exception));
        }

        var matches = tiers.SelectMany(t => t).Take(maxResults).ToList();
        return OperationResult.Success(new FileNameSearchResult(matches, total > matches.Count, scanned));
    }

    public OperationResult<WorkspaceSearchPage> SearchPage(SearchQuery query, int maxFiles, string? cursor, CancellationToken cancellationToken = default)
    {
        if (maxFiles < 1)
        {
            return OperationResult<WorkspaceSearchPage>.Failure(ErrorCodes.InvalidArgument, "The page size must be positive.");
        }

        var pattern = SearchPattern.Create(query);
        if (!pattern.IsSuccess)
        {
            return OperationResult<WorkspaceSearchPage>.Failure(pattern.Error);
        }

        IReadOnlyList<string>? after = null;
        if (cursor is not null)
        {
            after = DecodeCursor(cursor);
            if (after is null)
            {
                return OperationResult<WorkspaceSearchPage>.Failure(ErrorCodes.InvalidArgument, "The cursor is malformed.");
            }
        }

        var hits = new List<FileSearchHit>();
        int scanned = 0, binary = 0, tooLarge = 0, unreadable = 0;
        try
        {
            foreach (var (path, fullPath) in WorkspaceWalker.Files(root, exclusions, after))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;
                var text = Load(path, fullPath, ref binary, ref tooLarge, ref unreadable);
                if (text is null)
                {
                    continue;
                }

                var found = pattern.Value.FindAll(text, MaxMatchesPerFile, cancellationToken);
                if (!found.IsSuccess)
                {
                    return OperationResult<WorkspaceSearchPage>.Failure(found.Error);
                }

                if (found.Value.Matches.Count == 0)
                {
                    continue;
                }

                hits.Add(new FileSearchHit(path, [.. found.Value.Matches.Select(m => Describe(text, m))], found.Value.Truncated));
                if (hits.Count == maxFiles)
                {
                    return OperationResult.Success(new WorkspaceSearchPage(hits, EncodeCursor(path), scanned, new SearchSkips(binary, tooLarge, unreadable)));
                }
            }
        }
        catch (OperationCanceledException exception)
        {
            return OperationResult<WorkspaceSearchPage>.Failure(OperationError.FromException(exception));
        }

        return OperationResult.Success(new WorkspaceSearchPage(hits, null, scanned, new SearchSkips(binary, tooLarge, unreadable)));
    }

    private TextSnapshot? Load(WorkspacePath path, string fullPath, ref int binary, ref int tooLarge, ref int unreadable)
    {
        // Traversal starts at the canonical root and never follows links, so the path is already canonical.
        if (documents.Find(DocumentId.For(path, root.Rules)) is { } open)
        {
            return open.Document.Snapshot;
        }

        long size;
        try
        {
            size = new FileInfo(fullPath).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            unreadable++; // vanished or inaccessible since it was listed
            return null;
        }

        if (size > MaxFileBytes)
        {
            tooLarge++;
            return null;
        }

        var loaded = DocumentLoader.Load(fullPath, _limits);
        if (loaded.IsSuccess)
        {
            return loaded.Value.Document.Snapshot;
        }

        if (loaded.Error.Code == ErrorCodes.Unsupported)
        {
            binary++;
        }
        else
        {
            unreadable++;
        }

        return null;
    }

    private static WorkspaceMatch Describe(TextSnapshot text, SearchMatch match)
    {
        var (lineStart, lineLength, _) = text.GetLine(match.Line);
        var column = match.Range.Start - lineStart;
        var previewStart = lineLength <= MaxPreviewLength ? lineStart : Math.Max(lineStart, Math.Min(match.Range.Start - (MaxPreviewLength / 3), lineStart + lineLength - MaxPreviewLength));
        var previewLength = Math.Min(MaxPreviewLength, lineStart + lineLength - previewStart);
        return new WorkspaceMatch(match.Range, match.Line, column, text.GetText(previewStart, previewLength), TextSearch.BoundedMatchText(text, match.Range));
    }

    private static string EncodeCursor(WorkspacePath last) => Convert.ToBase64String(Encoding.UTF8.GetBytes("v1\0" + last.Value));

    private IReadOnlyList<string>? DecodeCursor(string cursor)
    {
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return text.StartsWith("v1\0", StringComparison.Ordinal)
                && WorkspacePath.TryParse(text[3..], root.Rules, out var path, out _) && !path.IsRoot
                ? path.Segments
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
