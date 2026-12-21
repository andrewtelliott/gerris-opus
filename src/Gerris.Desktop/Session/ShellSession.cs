using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Session;

/// <summary>
/// Captures the window into a <see cref="SessionState"/> and restores one. Restore only opens workspace documents and
/// places cursors: it runs nothing and grants no trust. Missing files are skipped, and a workspace that is already
/// open, or can no longer be opened (moved or deleted), leaves the window as it is.
/// </summary>
internal static class ShellSession
{
    public static SessionState Capture(GerrisEngine engine, EditorTabs tabs, CodeEditor editor)
    {
        var active = tabs.Active;
        return new SessionState
        {
            Workspace = engine.Workspaces.Current?.Root.Path.Value,
            ActiveFile = active?.Open.Location.Relative.Value,
            Tabs = tabs.Tabs.Select(tab =>
            {
                // The active tab's live selection is in the editor; the others carry theirs in the tab.
                var selection = ReferenceEquals(tab, active) && editor.Session is { } session ? session.Selection : tab.Selection;
                return new SessionTab
                {
                    RelativePath = tab.Open.Location.Relative.Value,
                    Anchor = selection.Anchor,
                    Caret = selection.Caret,
                };
            }).ToList(),
        };
    }

    public static void Restore(GerrisEngine engine, EditorTabs tabs, CodeEditor editor, SessionState? state)
    {
        if (state?.Workspace is not { } root || engine.Workspaces.Current is not null || !engine.Workspaces.Open(root).IsSuccess)
        {
            return;
        }

        var entries = new List<(string Path, EditorTab Tab, TextSelection Selection)>();
        foreach (var saved in state.Tabs)
        {
            var opened = tabs.Open(saved.RelativePath);
            if (opened.IsSuccess)
            {
                entries.Add((saved.RelativePath, opened.Value, new TextSelection(saved.Anchor, saved.Caret)));
            }
        }

        if (entries.Count == 0)
        {
            return;
        }

        // Activating first: switching tabs saves the outgoing selection, so the saved ones are applied after it.
        var activeTab = entries.FirstOrDefault(entry => entry.Path == state.ActiveFile).Tab ?? entries[^1].Tab;
        tabs.Activate(activeTab);
        foreach (var (_, tab, selection) in entries)
        {
            var clamped = Clamp(selection, tab.Document.Snapshot.Length);
            if (ReferenceEquals(tab, activeTab))
            {
                editor.Session!.Select(clamped);
            }
            else
            {
                tab.Selection = clamped;
            }
        }
    }

    /// <summary>Keeps both offsets inside the document; a saved offset past the end is not an error.</summary>
    private static TextSelection Clamp(TextSelection selection, int length) =>
        new(Math.Clamp(selection.Anchor, 0, length), Math.Clamp(selection.Caret, 0, length));
}
