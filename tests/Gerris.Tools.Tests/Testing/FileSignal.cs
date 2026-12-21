namespace Gerris.Tools.Tests.Testing;

/// <summary>Waits, with a bounded time, for a file that a fake runner or a test fixture creates.</summary>
internal static class FileSignal
{
    /// <summary>Returns once <paramref name="path"/> exists. Fails with a timeout when it does not appear within <paramref name="limit"/>.</summary>
    public static async Task WaitForAsync(string path, TimeSpan limit)
    {
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        watcher.Created += (_, _) => created.TrySetResult();
        watcher.Renamed += (_, _) => created.TrySetResult();
        watcher.EnableRaisingEvents = true;
        if (File.Exists(path))
        {
            return;
        }

        await created.Task.WaitAsync(limit).ConfigureAwait(false);
    }
}
