using Gerris.Core.Results;

namespace Gerris.Core.Documents;

/// <summary>
/// Size guards for opening files. Files above <see cref="LargeFileBytes"/> open in <see cref="LoadMode.LargeFile"/>
/// (core buffer only: no syntax, language server or rich editor control — G-005/G-011 decision 3); files above
/// <see cref="MaxFileBytes"/> are refused. The 8 MiB default reflects G-005: AvaloniaEdit's edit+render p95 was
/// 8.28 ms at 1 MiB and 15.62 ms at 10 MiB, already beyond the 8 ms budget.
/// </summary>
public sealed record LoadLimits(long LargeFileBytes = 8L * 1024 * 1024, long MaxFileBytes = 512L * 1024 * 1024, int BinarySniffBytes = 8192)
{
    public static LoadLimits Default { get; } = new();
}

public enum LoadMode
{
    Normal,

    /// <summary>Safe mode for very large files: expensive features stay disabled.</summary>
    LargeFile,
}

/// <summary>The one place that decides which expensive features a document may use.</summary>
public static class LoadModeFeatures
{
    /// <summary>
    /// True when syntax parsing, highlighting, folding, semantic markers, language-server sync and word wrap are
    /// allowed. False for <see cref="LoadMode.LargeFile"/>: the editor shows plain text and language tools report
    /// <c>unsupported</c> with reason <c>large_file</c>. Decided at load; a document that grows past the limit while
    /// open keeps its mode until it is opened again.
    /// </summary>
    public static bool AllowsExpensiveFeatures(this LoadMode mode) => mode == LoadMode.Normal;
}

/// <summary>What was on disk when a document was loaded or saved; used to detect external changes (G-042).</summary>
public sealed record FileStamp(long Length, DateTime LastWriteTimeUtc)
{
    public static FileStamp Of(FileInfo file) => new(file.Length, file.LastWriteTimeUtc);
}

public sealed record LoadedDocument(Document Document, LoadMode Mode, FileStamp Stamp);

public static class DocumentLoader
{
    public static OperationResult<LoadedDocument> Load(string path, LoadLimits? limits = null)
    {
        limits ??= LoadLimits.Default;
        if (Directory.Exists(path))
        {
            return OperationResult<LoadedDocument>.Failure(ErrorCodes.InvalidArgument, $"'{path}' is a directory, not a file.");
        }

        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return OperationResult<LoadedDocument>.Failure(ErrorCodes.NotFound, $"'{path}' does not exist.");
        }

        if (file.Length > limits.MaxFileBytes)
        {
            return OperationResult<LoadedDocument>.Failure(ErrorCodes.LimitExceeded,
                $"'{file.Name}' is {file.Length:N0} bytes; files larger than {limits.MaxFileBytes:N0} bytes are not opened.",
                new Dictionary<string, string> { ["bytes"] = file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            var stamp = FileStamp.Of(file);
            if (LooksBinary(stream, limits.BinarySniffBytes))
            {
                return OperationResult<LoadedDocument>.Failure(ErrorCodes.Unsupported, $"'{file.Name}' looks like a binary file (contains NUL bytes) and is not opened as text.");
            }

            stream.Position = 0;
            var decoded = TextFileCodec.Read(stream);
            if (!decoded.IsSuccess)
            {
                return OperationResult<LoadedDocument>.Failure(decoded.Error);
            }

            var mode = file.Length > limits.LargeFileBytes ? LoadMode.LargeFile : LoadMode.Normal;
            return OperationResult.Success(new LoadedDocument(new Document(decoded.Value.Buffer, decoded.Value.Format), mode, stamp));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult<LoadedDocument>.Failure(OperationError.FromException(exception));
        }
    }

    /// <summary>NUL bytes in the first window mean binary, unless a UTF-16 BOM explains them.</summary>
    private static bool LooksBinary(Stream stream, int sniffBytes)
    {
        var window = new byte[sniffBytes];
        var read = stream.ReadAtLeast(window, window.Length, throwOnEndOfStream: false);
        var bytes = window.AsSpan(0, read);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) || bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return false;
        }

        return bytes.IndexOf((byte)0) >= 0;
    }
}
