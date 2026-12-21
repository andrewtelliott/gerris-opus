using System.Diagnostics;
using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Core.Security;

/// <summary>
/// The user's workspace trust grants, persisted at a path the host chooses (outside the workspace). A workspace is
/// trusted only when its canonical root (<see cref="WorkspaceRoot.Path"/>, links resolved) is listed exactly: a trusted
/// parent does not trust a child, and sibling names that share a prefix do not match.
/// </summary>
/// <remarks>
/// Grants are only ever written through <see cref="Grant"/>; nothing the workspace contains can add one. The store
/// file must not lie inside the workspace (by its own path or by where its links lead), because a workspace able to
/// write the file could grant itself trust. A missing file means no grants. A corrupt file holds no grants, and an
/// unreadable one (permission denied, a directory at the path) makes <see cref="IsTrusted"/> false. Every change
/// holds an exclusive lock file (<c>&lt;store&gt;.lock</c>, never deleted) across its read-modify-write, so processes
/// sharing a store never lose each other's grants. The lock is released by the OS if its holder dies. If the lock
/// stays busy for <see cref="LockTimeout"/>, the change fails with <c>timeout</c> and writes nothing. Saves are atomic
/// (temporary file, flushed, renamed over the target) and the file is owner-only on Unix. A link at the store path is
/// replaced, not followed.
/// </remarks>
public sealed class WorkspaceTrustStore
{
    /// <summary>Larger files are treated as corrupt, and larger grant lists are refused on save.</summary>
    public const int MaxFileBytes = 256 * 1024;

    /// <summary>How long a change waits for another holder of the lock file before failing with <c>timeout</c>.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private const int FormatVersion = 1;
    private const int LockRetryMilliseconds = 25;

    public WorkspaceTrustStore(string filePath)
    {
        FilePath = Path.GetFullPath(filePath);
    }

    public string FilePath { get; }

    /// <summary>True only when the store is readable, holds a grant for <paramref name="root"/>, and lies outside it.</summary>
    public bool IsTrusted(WorkspaceRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (LocatedInside(root, FilePath))
        {
            return false;
        }

        var roots = Load();
        return roots.IsSuccess && roots.Value.Any(entry => SameRoot(root, entry));
    }

    /// <summary>Persists a grant for <paramref name="root"/>; granting an already trusted workspace changes nothing.</summary>
    public OperationResult<Unit> Grant(WorkspaceRoot root) => Notify(root, Change(root, grant: true));

    /// <summary>Persists the removal of a grant; revoking an untrusted workspace changes nothing.</summary>
    public OperationResult<Unit> Revoke(WorkspaceRoot root) => Notify(root, Change(root, grant: false));

    /// <summary>
    /// Raised after a grant or revoke for a root succeeds, once the store's lock is released, so a handler may read the
    /// store. Raised even when nothing changed; handlers check <see cref="IsTrusted"/>.
    /// </summary>
    public event Action<WorkspaceRoot>? Changed;

    private OperationResult<Unit> Notify(WorkspaceRoot root, OperationResult<Unit> result)
    {
        if (result.IsSuccess)
        {
            Changed?.Invoke(root);
        }

        return result;
    }

    private OperationResult<Unit> Change(WorkspaceRoot root, bool grant)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (LocatedInside(root, FilePath))
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, $"The trust store '{FilePath}' lies inside the workspace, so workspace files cannot grant trust.");
        }

        var locked = AcquireLock();
        if (!locked.IsSuccess)
        {
            return OperationResult<Unit>.Failure(locked.Error);
        }

        using var lockFile = locked.Value;
        var loaded = Load();
        if (!loaded.IsSuccess)
        {
            return OperationResult<Unit>.Failure(loaded.Error);
        }

        var roots = loaded.Value;
        var index = roots.FindIndex(entry => SameRoot(root, entry));
        if (grant == (index >= 0))
        {
            return OperationResult.Success();
        }

        if (grant)
        {
            roots.Add(root.Path.Value);
        }
        else
        {
            roots.RemoveAt(index);
        }

        return Save(roots);
    }

    /// <summary>
    /// Opens the lock file with no sharing, so only one process or instance holds it at a time. Busy is retried until
    /// <see cref="LockTimeout"/>; any other failure is returned at once.
    /// </summary>
    private OperationResult<FileStream> AcquireLock()
    {
        var lockPath = FilePath + ".lock";
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                return OperationResult.Success(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1));
            }
            catch (IOException) when (timer.Elapsed < LockTimeout)
            {
                Thread.Sleep(LockRetryMilliseconds);
            }
            catch (IOException)
            {
                return OperationResult<FileStream>.Failure(ErrorCodes.Timeout, $"The trust store lock '{lockPath}' stayed busy for {LockTimeout.TotalSeconds}s; nothing was changed.");
            }
            catch (UnauthorizedAccessException exception)
            {
                return OperationResult<FileStream>.Failure(OperationError.FromException(exception));
            }
        }
    }

    private static bool SameRoot(WorkspaceRoot root, string entry) =>
        AbsolutePath.TryParse(entry, root.Path.Style, out var stored, out _)
        && string.Equals(root.Rules.Key(stored), root.Rules.Key(root.Path), StringComparison.Ordinal);

    /// <summary>
    /// True when the path lies inside the workspace lexically or once its links are followed. A resolution failure
    /// other than "outside" counts as inside: the store is never trusted to be elsewhere when that cannot be shown.
    /// </summary>
    private static bool LocatedInside(WorkspaceRoot root, string path)
    {
        if (AbsolutePath.TryParse(path, root.Path.Style, out var lexical, out _) && lexical.TryGetRelativeTo(root.Path, root.Rules, out _))
        {
            return true;
        }

        var resolved = root.Resolve(path);
        return resolved.IsSuccess || resolved.Error.Code != ErrorCodes.OutsideWorkspace;
    }

    /// <summary>Reads the grant list. Missing or corrupt content is an empty list; an unreadable file is a failure.</summary>
    private OperationResult<List<string>> Load()
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            if (stream.Length > MaxFileBytes)
            {
                return OperationResult.Success(new List<string>());
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return OperationResult.Success(new List<string>());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult<List<string>>.Failure(OperationError.FromException(exception));
        }

        return OperationResult.Success(ParseRoots(bytes));
    }

    private static List<string> ParseRoots(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var found) || found != FormatVersion
                || !root.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var entries = new List<string>();
            foreach (var item in roots.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return [];
                }

                entries.Add(item.GetString()!);
            }

            return entries;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private OperationResult<Unit> Save(List<string> roots)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", FormatVersion);
            writer.WriteStartArray("roots");
            foreach (var entry in roots)
            {
                writer.WriteStringValue(entry);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (buffer.Length > MaxFileBytes)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.LimitExceeded, $"The trust grants were not saved: they need {buffer.Length} bytes, more than the {MaxFileBytes} allowed.");
        }

        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            temp = Path.Combine(directory, $".{Path.GetFileName(FilePath)}.gerris-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, FilePath, overwrite: true);
            return OperationResult.Success();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (temp is not null)
            {
                TryDelete(temp);
            }

            return OperationResult<Unit>.Failure(OperationError.FromException(exception));
        }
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
