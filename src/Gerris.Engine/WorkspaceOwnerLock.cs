using System.Security.Cryptography;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Engine;

/// <summary>
/// Exclusive ownership of one workspace root across hosts (G-286). A desktop and a headless process that both edit the
/// same folder can overwrite each other's saves, so each host holds this lock while the root is open. The lock is an
/// OS file lock (<see cref="FileShare.None"/>), released when the holder disposes it or its process dies. The holder also
/// writes a readable owner file so a refused host can name the process that holds the root. Both files live in the data
/// folder, never inside the workspace.
/// </summary>
public sealed class WorkspaceOwnerLock : IDisposable
{
    private readonly FileStream _lock;
    private readonly string _ownerPath;
    private int _disposed;

    private WorkspaceOwnerLock(FileStream @lock, string ownerPath)
    {
        _lock = @lock;
        _ownerPath = ownerPath;
    }

    /// <summary>
    /// Takes the lock for <paramref name="workspaceRoot"/>. Fails with <see cref="ErrorCodes.Conflict"/> when another live
    /// process holds it; the message and details name that owner's host and process id. Never blocks: a conflict returns at once.
    /// Fails with <see cref="ErrorCodes.NotFound"/> when the root directory does not exist, since the engine opens only existing roots.
    /// </summary>
    /// <param name="folder">The data folder; lock files go in its <c>locks</c> subfolder.</param>
    /// <param name="workspaceRoot">The full root path; the lock is keyed on it.</param>
    /// <param name="host">What this process is, shown to the other owner, e.g. <c>desktop</c> or <c>headless</c>.</param>
    public static OperationResult<WorkspaceOwnerLock> Acquire(string folder, string workspaceRoot, string host)
    {
        // Keyed on the engine's canonical root (macOS /var resolves to /private/var), so every spelling of one folder conflicts.
        var canonical = WorkspaceRoot.Open(workspaceRoot);
        if (!canonical.IsSuccess)
        {
            return OperationResult<WorkspaceOwnerLock>.Failure(canonical.Error);
        }

        workspaceRoot = canonical.Value.Path.Value;
        var directory = Path.Combine(folder, "locks");
        Directory.CreateDirectory(directory);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspaceRoot)))[..32];
        var lockPath = Path.Combine(directory, key + ".lock");
        var ownerPath = Path.Combine(directory, key + ".owner");
        FileStream stream;
        try
        {
            Directory.CreateDirectory(directory);
            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (UnauthorizedAccessException error)
        {
            return OperationResult<WorkspaceOwnerLock>.Failure(
                ErrorCodes.PermissionDenied,
                $"Could not take the workspace lock for '{workspaceRoot}': access to '{directory}' was denied ({error.Message}). Check that folder's permissions.");
        }
        catch (IOException error) when (IsSharingViolation(error))
        {
            return OperationResult<WorkspaceOwnerLock>.Failure(
                ErrorCodes.Conflict,
                $"'{workspaceRoot}' is already open in {OwnerDescription(ownerPath)}. Close it there first, or open it read-only in that host.",
                new Dictionary<string, string> { ["root"] = workspaceRoot });
        }
        catch (IOException error)
        {
            return OperationResult<WorkspaceOwnerLock>.Failure(
                ErrorCodes.Internal,
                $"Could not take the workspace lock for '{workspaceRoot}': {error.Message}");
        }

        try
        {
            File.WriteAllText(ownerPath, $"host={host}\npid={Environment.ProcessId}\nroot={workspaceRoot}\n");
        }
        catch (IOException error)
        {
            stream.Dispose();
            return OperationResult<WorkspaceOwnerLock>.Failure(
                ErrorCodes.Internal,
                $"Could not record the workspace owner in '{ownerPath}': {error.Message}");
        }

        return OperationResult<WorkspaceOwnerLock>.Success(new WorkspaceOwnerLock(stream, ownerPath));
    }

    /// <summary>Releases the lock and removes the owner file. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // The owner file goes first, so a host that acquires after this sees no stale owner.
        try
        {
            File.Delete(_ownerPath);
        }
        catch (IOException)
        {
            // Left behind, it is only read on conflict and replaced by the next holder.
        }

        _lock.Dispose();
    }

    /// <summary>
    /// True when the OS refused the lock because another process holds it: Windows ERROR_SHARING_VIOLATION (0x80070020),
    /// or EAGAIN/EWOULDBLOCK from the lock on Linux (11) and macOS (35). Other IO failures (disk full, bad path) are not conflicts.
    /// </summary>
    private static bool IsSharingViolation(IOException error) => error.HResult is unchecked((int)0x80070020) or 11 or 35;

    private static string OwnerDescription(string ownerPath)
    {
        if (!File.Exists(ownerPath))
        {
            return "another process";
        }

        string? host = null;
        string? pid = null;
        foreach (var line in File.ReadLines(ownerPath))
        {
            if (line.StartsWith("host=", StringComparison.Ordinal))
            {
                host = line["host=".Length..];
            }
            else if (line.StartsWith("pid=", StringComparison.Ordinal))
            {
                pid = line["pid=".Length..];
            }
        }

        return host is null ? "another process" : $"the {host} host (process {pid})";
    }
}
