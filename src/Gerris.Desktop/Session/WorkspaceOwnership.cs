using Avalonia.Threading;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;

namespace Gerris.Desktop.Session;

/// <summary>
/// Holds the cross-host owner lock (G-286) for the open workspace. A conflict only warns: the user may knowingly keep
/// editing, and saves already refuse to overwrite a file changed on disk. The lock is released when the workspace
/// closes or changes, and on <see cref="Dispose"/>.
/// </summary>
internal sealed class WorkspaceOwnership : IDisposable
{
    private readonly GerrisEngine _engine;
    private readonly string _dataFolder;
    private WorkspaceOwnerLock? _lock;

    /// <param name="dataFolder">Folder that holds the owner lock files (outside the workspace).</param>
    public WorkspaceOwnership(GerrisEngine engine, string dataFolder)
    {
        _engine = engine;
        _dataFolder = dataFolder;
        _engine.Workspaces.CurrentChanged += OnCurrentChanged;
        OnCurrentChanged(_engine.Workspaces.Current);
    }

    /// <summary>The warning to show while another host owns the open workspace; null when this desktop owns it or none is open.</summary>
    public string? Warning { get; private set; }

    /// <summary>Raised on the UI thread after the owner changes.</summary>
    public event Action? Changed;

    private void OnCurrentChanged(Workspace? workspace)
    {
        _lock?.Dispose();
        _lock = null;
        Warning = null;
        if (workspace is not null)
        {
            var acquired = WorkspaceOwnerLock.Acquire(_dataFolder, workspace.Root.Path.Value, "desktop");
            if (acquired.IsSuccess)
            {
                _lock = acquired.Value;
            }
            else
            {
                Warning = acquired.Error!.Code == ErrorCodes.Conflict
                    ? $"{acquired.Error.Message} Edits made here can conflict with that host's saves."
                    : $"{acquired.Error.Message} Saves from another host are not prevented while this workspace is open.";
            }
        }

        // The owner can change on any thread that closes or opens a workspace; subscribers touch UI, so raise it there.
        Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    public void Dispose()
    {
        _engine.Workspaces.CurrentChanged -= OnCurrentChanged;
        _lock?.Dispose();
        _lock = null;
    }
}
