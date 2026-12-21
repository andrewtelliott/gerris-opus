namespace Gerris.Desktop.Git;

/// <summary>
/// Watches the files of a Git directory that move a branch or the staged set: <c>HEAD</c> and <c>index</c>. Git writes both
/// through a lock file and a rename, so a rename into either name counts too. Raises <paramref name="changed"/> on a
/// threadpool thread; the panel marshals it to the UI.
/// </summary>
internal sealed class GitMetadataWatch : IDisposable
{
    private readonly FileSystemWatcher _watcher;

    /// <exception cref="IOException">The OS refused the watch (for example the inotify watch limit on Linux).</exception>
    public GitMetadataWatch(string gitDirectory, Action changed)
    {
        ArgumentException.ThrowIfNullOrEmpty(gitDirectory);
        ArgumentNullException.ThrowIfNull(changed);
        _watcher = new FileSystemWatcher(gitDirectory)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Created += (_, e) => Raise(e.Name, changed);
        _watcher.Changed += (_, e) => Raise(e.Name, changed);
        _watcher.Deleted += (_, e) => Raise(e.Name, changed);
        _watcher.Renamed += (_, e) => Raise(e.Name, changed);
        _watcher.EnableRaisingEvents = true;
    }

    private static void Raise(string? name, Action changed)
    {
        if (name is "HEAD" or "index")
        {
            changed();
        }
    }

    public void Dispose() => _watcher.Dispose();
}
