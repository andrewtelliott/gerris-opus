using Gerris.Core.Recovery;
using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Recovery;

/// <summary>What the user chose for the recoverable entries offered when a workspace opens.</summary>
internal enum RecoveryDecision
{
    /// <summary>Nothing is restored or deleted; the entries stay in the journal.</summary>
    Later,

    /// <summary>Each file is opened with its unsaved text as dirty edits.</summary>
    Restore,

    /// <summary>The unsaved text is deleted from the journal.</summary>
    Discard,
}

/// <summary>
/// Offers the journal's unsaved text of the workspace that just opened. Only entries whose file lies under the workspace
/// root are offered; the others stay in the journal for the workspace they belong to. Nothing is restored or deleted
/// without the user's choice. A restored entry whose file changed on disk is marked: saving it asks before replacing
/// the file, through the usual conflict prompt.
/// </summary>
internal static class RecoveryPrompt
{
    /// <summary>Asks about the open workspace's recoverable entries and carries out the answer; no-op when there are none.</summary>
    public static async Task OfferAsync(GerrisEngine engine, EditorTabs tabs, IShellDialogs dialogs)
    {
        if (engine.Recovery is not { } journal || engine.Workspaces.Current is not { } workspace)
        {
            return;
        }

        var root = workspace.Root.Path.Value;
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        var offered = journal.Recoverable.Where(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (offered.Count == 0)
        {
            return;
        }

        var names = offered.Select(entry => Path.GetRelativePath(root, entry.Path)).ToList();
        switch (await dialogs.AskRecoveryAsync(names))
        {
            case RecoveryDecision.Restore:
                var changed = new List<string>();
                foreach (var entry in offered)
                {
                    var recovered = journal.Recover(entry, workspace.Documents);
                    if (!recovered.IsSuccess)
                    {
                        await dialogs.ShowErrorAsync(recovered.Error.Message);
                        continue;
                    }

                    var relative = Path.GetRelativePath(root, entry.Path);
                    if (recovered.Value.ChangedOnDisk)
                    {
                        changed.Add(relative);
                    }

                    // Recover already holds the document; the tab shows that same document, so nothing opens twice.
                    var tab = tabs.Open(relative);
                    if (!tab.IsSuccess)
                    {
                        await dialogs.ShowErrorAsync(tab.Error.Message);
                    }
                }

                if (changed.Count > 0)
                {
                    await dialogs.ShowErrorAsync(
                        $"Changed on disk since their unsaved text was captured: {string.Join(", ", changed)}. " +
                        "Saving asks before replacing the file on disk.");
                }

                break;
            case RecoveryDecision.Discard:
                foreach (var entry in offered)
                {
                    var discarded = journal.Discard(entry);
                    if (!discarded.IsSuccess)
                    {
                        await dialogs.ShowErrorAsync(discarded.Error.Message);
                    }
                }

                break;
        }
    }
}
