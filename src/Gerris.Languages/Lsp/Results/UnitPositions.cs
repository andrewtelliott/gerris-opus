using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Features;

namespace Gerris.Languages.Lsp.Results;

/// <summary>
/// Converts server ranges to the UTF-16 columns and offsets every MCP tool reports. A server answers in the encoding it
/// negotiated and counts the text it was sent. For the requesting document that is the live snapshot; any other file
/// comes from the open buffer when <c>openSnapshot</c> returns one, otherwise from disk, at most <see cref="MaxFileReads"/>
/// times per instance and only when it is at most <see cref="MaxFileBytes"/>.
/// A position that cannot be converted keeps its line, reports character 0 and sets
/// <see cref="SourcePosition.CharacterUnknown"/>; it is never reported as a wrong column.
/// </summary>
internal sealed class UnitPositions
{
    /// <summary>The largest file whose text is read to convert positions.</summary>
    public const long MaxFileBytes = 8 * 1024 * 1024;

    /// <summary>The number of files read from disk per instance; later files are unreadable.</summary>
    public const int MaxFileReads = 64;

    private readonly Document _document;
    private readonly string _documentPath;
    private readonly PositionEncoding _encoding;
    private readonly Func<AbsolutePath, TextSnapshot?>? _openSnapshot;
    private readonly Dictionary<string, TextSnapshot?> _files = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a converter for one request against <paramref name="document"/> at <paramref name="documentPath"/>.
    /// <paramref name="openSnapshot"/> returns the live snapshot of another open document, or null when none is open;
    /// null means every other file is read from disk.
    /// </summary>
    public UnitPositions(Document document, AbsolutePath documentPath, PositionEncoding encoding, Func<AbsolutePath, TextSnapshot?>? openSnapshot)
    {
        _document = document;
        _documentPath = documentPath.Value;
        _encoding = encoding;
        _openSnapshot = openSnapshot;
    }

    /// <summary>
    /// Converts a server range in <paramref name="file"/> to UTF-16 columns. A null file (no local path) or an
    /// unreadable one yields the start and end lines with character 0 and <see cref="SourcePosition.CharacterUnknown"/> set.
    /// </summary>
    public (SourcePosition Start, SourcePosition End) Range(AbsolutePath? file, LspRange range)
    {
        var snapshot = SnapshotOf(file);
        if (snapshot is not null &&
            LspPositionConversion.ToOffset(snapshot, range.Start, _encoding) is { IsSuccess: true } startOffset &&
            LspPositionConversion.ToOffset(snapshot, range.End, _encoding) is { IsSuccess: true } endOffset &&
            TextCoordinates.ToPosition(snapshot, startOffset.Value, PositionEncoding.Utf16) is { IsSuccess: true } start &&
            TextCoordinates.ToPosition(snapshot, endOffset.Value, PositionEncoding.Utf16) is { IsSuccess: true } end)
        {
            return (new SourcePosition(start.Value.Line, start.Value.Character, startOffset.Value),
                new SourcePosition(end.Value.Line, end.Value.Character, endOffset.Value));
        }

        return (new SourcePosition(range.Start.Line, 0, CharacterUnknown: true),
            new SourcePosition(range.End.Line, 0, CharacterUnknown: true));
    }

    private TextSnapshot? SnapshotOf(AbsolutePath? file)
    {
        if (file is not { } path)
        {
            return null;
        }

        if (string.Equals(path.Value, _documentPath, StringComparison.Ordinal))
        {
            return _document.Snapshot;
        }

        if (_files.TryGetValue(path.Value, out var cached))
        {
            return cached;
        }

        var snapshot = _openSnapshot?.Invoke(path) ?? (_files.Count < MaxFileReads ? ReadFile(path) : null);
        _files[path.Value] = snapshot;
        return snapshot;
    }

    private static TextSnapshot? ReadFile(AbsolutePath file)
    {
        try
        {
            var info = new FileInfo(file.Value);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return null;
            }

            using var stream = info.OpenRead();
            var decoded = TextFileCodec.Read(stream);
            return decoded.IsSuccess ? decoded.Value!.Buffer.Snapshot : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
