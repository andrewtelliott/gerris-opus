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
    /// <summary>True when any open document of the workspace has unsaved changes, tab or not (an MCP edit has no tab).</summary>
    public bool HasUnsaved => engine.Workspaces.Current?.Documents.OpenDocuments.Any(open => open.Document.IsDirty) == true;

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
            await SaveDocumentAsync(tab.Open.Id, tab.Title);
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
            editor.Session!.Language = tab.Open.Mode.AllowsExpensiveFeatures() ? engine.Languages.Detect(tab.Open.Location.Relative.Value) : null;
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

        return await SaveDocumentAsync(tab.Open.Id, tab.Title) ? CloseDecision.Save : CloseDecision.Cancel;
    }

    /// <summary>
    /// Resolves every dirty document of the workspace. Dirty tabs go first, in strip order, through the normal close
    /// flow. Then each dirty document no tab shows (edited through the engine) is asked about: Save writes it, Discard
    /// closes it. Returns false as soon as one stays unsaved or open (the user cancelled, or a save or close failed),
    /// so the caller keeps the window open.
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

        if (engine.Workspaces.Current is not { } workspace)
        {
            return true;
        }

        foreach (var open in workspace.Documents.OpenDocuments.Where(open => open.Document.IsDirty).ToList())
        {
            var name = open.Location.Relative.Value;
            var decision = await dialogs.AskCloseAsync(name);
            if (decision == CloseDecision.Save)
            {
                if (!await SaveDocumentAsync(open.Id, name))
                {
                    return false;
                }
            }
            else if (decision == CloseDecision.Discard)
            {
                var closed = workspace.Documents.Close(open.Id, DirtyClosePolicy.Discard);
                if (!closed.IsSuccess)
                {
                    await dialogs.ShowErrorAsync(closed.Error.Message);
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private async Task<bool> SaveDocumentAsync(DocumentId id, string name)
    {
        if (engine.Workspaces.Current is not { } workspace)
        {
            return false;
        }

        var saved = workspace.Documents.Save(id);
        if (!saved.IsSuccess && saved.Error.Code == ErrorCodes.Conflict)
        {
            if (!await dialogs.ConfirmOverwriteAsync($"'{name}' changed on disk after it was opened. Replace the file on disk with the editor's version?"))
            {
                return false;
            }

            saved = workspace.Documents.Save(id, force: true);
        }

        if (!saved.IsSuccess)
        {
            await dialogs.ShowErrorAsync(saved.Error.Message);
            return false;
        }

        return true;
    }
}
