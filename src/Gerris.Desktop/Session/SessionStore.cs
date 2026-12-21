using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Desktop.Session;

/// <summary>
/// The session file at a host-supplied path. Writes are atomic (a flushed temp file in the same folder, renamed over
/// the old one), so a crash leaves either the old or the new file. Reads never throw: a missing, oversized, corrupt or
/// other-version file is a fresh start.
/// </summary>
internal sealed class SessionStore(string path)
{
    /// <summary>A session file larger than this is not one this build wrote.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    /// <summary>The saved session, or null for a fresh start.</summary>
    public SessionState? Load()
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaxFileBytes)
            {
                return null;
            }

            var state = JsonSerializer.Deserialize(File.ReadAllBytes(path), SessionJson.Default.SessionState);
            return state is { Version: SessionState.CurrentVersion, Tabs: { Count: <= SessionState.MaxTabs } tabs } && tabs.All(tab => tab is not null)
                ? state
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Replaces the session file with <paramref name="state"/>; a failure leaves the previous file in place.</summary>
    public OperationResult<Unit> Save(SessionState state)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state, SessionJson.Default.SessionState);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            return OperationResult.Success();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            return OperationError.FromException(ex);
        }
    }
}
