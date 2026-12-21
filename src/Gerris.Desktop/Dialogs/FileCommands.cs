using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Dialogs;

/// <summary>
/// Open, save, save-as and the close flows, driven by the user's answers from <see cref="IShellDialogs"/>. Every
/// action re-reads the engine state after each answer; a cancelled dialog leaves tabs, documents and files untouched.
/// A save conflict is asked about and never overwritten without an explicit yes.
/// </summary>
internal sealed class FileCommands(GerrisEngine engine, EditorTabs tabs, CodeEditor editor, IShellDialogs dialogs)
{
    /// <summary>True when any open tab has unsaved changes.</summary>
    public bool HasUnsaved => tabs.Tabs.Any(tab => tab.Document.IsDirty);

    /// <summary>Asks for a file and opens it as a tab in the current workspace.</summary>
    public async Task OpenAsync()
    {
        if (engine.Workspaces.Current is null)
        {
            await dialogs.ShowErrorAsync("Open a folder first: files open inside the workspace.");
            return;
        }

        var path = await dialogs.PickFileToOpenAsync();
        if (path is null)
        {
            return;
        }

        var opened = tabs.Open(path);
        if (!opened.IsSuccess)
        {
            await dialogs.ShowErrorAsync(opened.Error.Message);
        }
    }

    /// <summary>Writes the active document to its file; a conflict with the disk is asked about first.</summary>
    public async Task SaveAsync()
    {
        if (tabs.Active is { } tab)
        {
            await SaveTabAsync(tab);
        }
    }

    /// <summary>Asks for a new path and moves the active document there; an existing file is only replaced on a yes.</summary>
    public async Task SaveAsAsync()
    {
        if (tabs.Active is not { } tab || engine.Workspaces.Current is not { } workspace)
        {
            return;
        }

        var target = await dialogs.PickFileToSaveAsync(tab.Title);
        if (target is null)
        {
            return;
        }

        var moved = workspace.Documents.SaveAs(tab.Open.Id, target);
        if (!moved.IsSuccess && moved.Error.Code == ErrorCodes.AlreadyExists)
        {
            if (!await dialogs.ConfirmOverwriteAsync($"'{Path.GetFileName(target)}' already exists. Replace it?"))
            {
                return;
            }

            moved = workspace.Documents.SaveAs(tab.Open.Id, target, overwrite: true);
        }

        if (!moved.IsSuccess)
        {
            await dialogs.ShowErrorAsync(moved.Error.Message);
            return;
        }

        tab.Refresh();
        if (ReferenceEquals(tab, tabs.Active))
        {
            editor.Session!.Language = engine.Languages.Detect(tab.Open.Location.Relative.Value);
        }
    }

    /// <summary>
    /// The tab close prompt. Save is carried out here, before the close, so a conflict is asked about and an
    /// error is shown; anything but a completed save answers Cancel and the tab stays open.
    /// </summary>
    public async Task<CloseDecision> ConfirmCloseAsync(Document document)
    {
        if (tabs.Tabs.FirstOrDefault(tab => ReferenceEquals(tab.Document, document)) is not { } tab)
        {
            return CloseDecision.Cancel;
        }

        var decision = await dialogs.AskCloseAsync(tab.Title);
        if (decision != CloseDecision.Save)
        {
            return decision;
        }

        return await SaveTabAsync(tab) ? CloseDecision.Save : CloseDecision.Cancel;
    }

    /// <summary>
    /// Closes each dirty tab in strip order through the normal close flow. Returns false as soon as one stays open
    /// (the user cancelled, or a close failed), so the caller keeps the window open.
    /// </summary>
    public async Task<bool> ResolveUnsavedAsync()
    {
        foreach (var tab in tabs.Tabs.Where(tab => tab.Document.IsDirty).ToList())
        {
            var closed = await tabs.CloseAsync(tab);
            if (closed.IsSuccess)
            {
                continue;
            }

            if (closed.Error.Code != ErrorCodes.Cancelled)
            {
                await dialogs.ShowErrorAsync(closed.Error.Message);
            }

            return false;
        }

        return true;
    }

    private async Task<bool> SaveTabAsync(EditorTab tab)
    {
        if (engine.Workspaces.Current is not { } workspace)
        {
            return false;
        }

        var saved = workspace.Documents.Save(tab.Open.Id);
        if (!saved.IsSuccess && saved.Error.Code == ErrorCodes.Conflict)
        {
            if (!await dialogs.ConfirmOverwriteAsync($"'{tab.Title}' changed on disk after it was opened. Replace the file on disk with the editor's version?"))
            {
                return false;
            }

            saved = workspace.Documents.Save(tab.Open.Id, force: true);
        }

        if (!saved.IsSuccess)
        {
            await dialogs.ShowErrorAsync(saved.Error.Message);
            return false;
        }

        return true;
    }
}
