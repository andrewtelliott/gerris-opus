using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Dialogs;

/// <summary>
/// Folder-level actions: open a folder, close the open one, and create a new file in it. Unsaved documents are resolved
/// first, so a cancelled prompt keeps everything open; a dismissed folder picker changes nothing. Failures are shown to
/// the user through <see cref="IShellDialogs"/>, as the file commands do.
/// </summary>
internal sealed class WorkspaceCommands(GerrisEngine engine, EditorTabs tabs, FileCommands files, IShellDialogs dialogs)
{
    /// <summary>How many "untitled" names a new file tries before giving up; the first is <c>untitled.txt</c>.</summary>
    internal const int MaxNewFileNames = 100;

    /// <summary>Asks for a folder, then closes the open one and opens the chosen folder in its place.</summary>
    public async Task OpenFolderAsync()
    {
        var folder = await dialogs.PickFolderAsync();
        if (folder is null || !await files.ResolveUnsavedAsync())
        {
            return;
        }

        var closed = engine.Workspaces.Close(DirtyClosePolicy.Reject);
        if (!closed.IsSuccess)
        {
            await dialogs.ShowErrorAsync(closed.Error.Message);
            return;
        }

        var opened = engine.Workspaces.Open(Path.GetFullPath(folder));
        if (!opened.IsSuccess)
        {
            await dialogs.ShowErrorAsync(opened.Error.Message);
        }
    }

    /// <summary>Closes the open folder and its tabs, after the unsaved prompts; the empty window then offers Open Folder.</summary>
    public async Task CloseFolderAsync()
    {
        if (engine.Workspaces.Current is null || !await files.ResolveUnsavedAsync())
        {
            return;
        }

        var closed = engine.Workspaces.Close(DirtyClosePolicy.Reject);
        if (!closed.IsSuccess)
        {
            await dialogs.ShowErrorAsync(closed.Error.Message);
        }
    }

    /// <summary>
    /// Creates an empty <c>untitled.txt</c> (then <c>untitled-2.txt</c> and so on) in the folder and opens it in a tab.
    /// The file is created on a worker thread; the tab opens on the UI thread.
    /// </summary>
    public async Task NewFileAsync()
    {
        var workspace = engine.Workspaces.Current;
        if (workspace is null)
        {
            await dialogs.ShowErrorAsync("Open a folder first: new files are created inside the workspace.");
            return;
        }

        var name = "untitled.txt";
        var created = await Task.Run(() => workspace.Operations.CreateFile(name));
        for (var number = 2; !created.IsSuccess && number <= MaxNewFileNames; number++)
        {
            name = $"untitled-{number}.txt";
            created = await Task.Run(() => workspace.Operations.CreateFile(name));
        }

        if (!created.IsSuccess)
        {
            await dialogs.ShowErrorAsync(created.Error.Message);
            return;
        }

        var opened = tabs.Open(name);
        if (!opened.IsSuccess)
        {
            await dialogs.ShowErrorAsync(opened.Error.Message);
        }
    }
}
