using Gerris.Core.Results;

namespace Gerris.Core.Documents;

/// <summary>
/// Atomic, conflict-checked saving. Text is written to a temporary file in the target's directory, flushed to
/// disk, and renamed over the target in one step, so a failure at any point leaves the original untouched.
/// If the file changed on disk since it was loaded or last saved, the save is refused unless forced.
/// </summary>
public static class DocumentSaver
{
    /// <summary>Saves <paramref name="savePoint"/> to <paramref name="path"/>; returns the new disk stamp.</summary>
    /// <param name="expectedDisk">Disk state the document was based on; null for a new file that must not exist yet.</param>
    public static OperationResult<FileStamp> Save(string path, SavePoint savePoint, DocumentFormat format, FileStamp? expectedDisk, bool force)
    {
        var conflict = force ? null : CheckConflict(path, expectedDisk);
        if (conflict is not null)
        {
            return OperationResult<FileStamp>.Failure(conflict);
        }

        var directory = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.gerris-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var written = TextFileCodec.Write(stream, savePoint.Snapshot, format);
                if (!written.IsSuccess)
                {
                    stream.Dispose();
                    File.Delete(temp);
                    return OperationResult<FileStamp>.Failure(written.Error);
                }

                stream.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows() && File.Exists(path))
            {
                File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            }

            conflict = force ? null : CheckConflict(path, expectedDisk);
            if (conflict is not null)
            {
                File.Delete(temp);
                return OperationResult<FileStamp>.Failure(conflict);
            }

            File.Move(temp, path, overwrite: true);
            return OperationResult.Success(FileStamp.Of(new FileInfo(path)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            return OperationResult<FileStamp>.Failure(OperationError.FromException(exception));
        }
    }

    private static OperationError? CheckConflict(string path, FileStamp? expected)
    {
        var file = new FileInfo(path);
        if (expected is null)
        {
            return file.Exists
                ? new OperationError(ErrorCodes.AlreadyExists, $"'{file.Name}' already exists on disk; refusing to overwrite it.")
                : null;
        }

        if (!file.Exists)
        {
            return new OperationError(ErrorCodes.Conflict, $"'{file.Name}' was deleted on disk after it was opened. Save with force to recreate it.");
        }

        var actual = FileStamp.Of(file);
        return actual == expected
            ? null
            : new OperationError(ErrorCodes.Conflict, $"'{file.Name}' was modified on disk after it was opened. Reload, or save with force to overwrite.",
                new Dictionary<string, string>
                {
                    ["expectedLength"] = expected.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["actualLength"] = actual.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The temporary file could not be created or is already gone; nothing else to clean up.
        }
    }
}
