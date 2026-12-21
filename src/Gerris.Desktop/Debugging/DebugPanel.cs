using Avalonia.Controls;
using Avalonia.Threading;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// The DEBUG bottom tab: the call stack, variables, and watches with the console. It owns one <see cref="DebugSelection"/>
/// that follows <see cref="Gerris.Debugging.DebugSessionManager.Active"/>, so every section shows the same session,
/// thread and frame. The panels hold no state of their own beyond what they display.
/// </summary>
internal sealed class DebugPanel : ScrollViewer
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;

    /// <summary>Creates the tab over the engine's debugger, opening frame sources in <paramref name="tabs"/> and <paramref name="editor"/>.</summary>
    public DebugPanel(GerrisEngine engine, EditorTabs tabs, CodeEditor editor)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var selection = new DebugSelection();
        var manager = engine.Debugging;

        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new CallStackPanel(selection, tabs, editor));
        body.Children.Add(new VariablesPanel(selection));
        body.Children.Add(new WatchConsolePanel(engine, selection));
        Content = body;

        manager.Changed += () => _dispatcher.Post(() => selection.SetSession(manager.Active?.Session));
        selection.SetSession(manager.Active?.Session);
    }
}
