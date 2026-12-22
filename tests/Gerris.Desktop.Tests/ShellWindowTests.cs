using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AvaloniaEdit.Editing;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Shell;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using Gerris.Tools.Testing;

namespace Gerris.Desktop.Tests;

/// <summary>G-067: the shell launches with its three regions in front of the shared engine and activates nothing.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class ShellWindowTests
{
    [TestMethod]
    public void Launch_MainWindow_ShowsExplorerEditorAndBottomPanelSideBySide()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = Launch(app);

            var explorer = RegionBounds(shell, shell.ExplorerPane);
            var editor = RegionBounds(shell, shell.EditorArea);
            var bottom = RegionBounds(shell, shell.BottomPanel);
            foreach (var region in new[] { explorer, editor, bottom })
            {
                Assert.IsGreaterThan(50, region.Width);
                Assert.IsGreaterThan(50, region.Height);
            }

            Assert.AreEqual(explorer.Right, editor.Left, "the editor area starts where the explorer pane ends");
            Assert.AreEqual(editor.Bottom, bottom.Top, "the bottom panel sits under the editor area");
            Assert.AreEqual(editor.Left, bottom.Left);
            Assert.AreEqual(shell.ClientSize.Height, explorer.Height, "the explorer pane spans the full height");
            Assert.AreEqual(shell.ClientSize.Width, editor.Right);

            // The editor area holds a templated AvaloniaEdit control, which proves the editor theme was loaded.
            Assert.IsNotNull(shell.EditorArea.GetVisualDescendants().OfType<TextArea>().SingleOrDefault());
            Assert.AreEqual("Gerris", shell.Title);
            shell.Close();
        });
    }

    [TestMethod]
    public void Launch_EmptyWorkspace_ActivatesNoProvidersAndOpensNothing()
    {
        using var temp = TempWorkspace.Create();
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var services = engine.DescribeServices().ToList();
            var commandsBeforeLaunch = engine.Commands.List().Select(command => command.Id).ToList();

            var shell = Launch(app);
            var commandsAfterLaunch = engine.Commands.List().Select(command => command.Id).ToList();
            Assert.IsNull(engine.Workspaces.Current, "launching the shell must not open a workspace on its own");

            var workspace = engine.Workspaces.Open(temp.Root).Value;
            UiSession.Pump();

            // Everything a workspace activates (watchers, provider processes, indexes) is handed to Workspace.Own:
            // an empty workspace holds its file watcher, the monitor listening to it and the idle command runner.
            CollectionAssert.AreEquivalent(
                new[] { typeof(WorkspaceWatcher), typeof(ExternalChangeMonitor), typeof(ExecutionService), typeof(TestRunService) },
                workspace.OwnedResourceTypes.ToList());
            Assert.IsEmpty(engine.Execution!.List(), "no command was run");
            Assert.IsNull(engine.Debugging.Active, "no debug session was started");
            Assert.IsEmpty(engine.Terminals.List(), "no shell was started");
            Assert.IsEmpty(workspace.Documents.OpenDocuments);
            Assert.IsTrue(
                commandsAfterLaunch.Except(commandsBeforeLaunch).All(id => engine.Commands.Find(id)!.UiOnly || id.StartsWith("gerris.build.", StringComparison.Ordinal) || id.StartsWith("gerris.test.", StringComparison.Ordinal)),
                "the shell registers its view commands plus the build and test commands only");
            Assert.AreEqual(0, engine.Events.Latest, "nothing was published: no provider started, stopped or failed");
            var perWorkspace = new[] { nameof(engine.Execution), nameof(engine.TestRuns), nameof(engine.Breakpoints) };
            CollectionAssert.AreEqual(
                services,
                engine.DescribeServices().Where(service => !perWorkspace.Contains(service.Name)).ToList(),
                "the shell runs on the engine's services and adds none");
            shell.Close();
        });
    }

    [TestMethod]
    public void OpenFolderBlock_NoFolder_ShowsOnlyWhileNoFolderIsOpen()
    {
        using var temp = TempWorkspace.Create();
        var root = temp.CreateDirectory("webshop");
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = Launch(app);
            var openFolder = shell.ExplorerPane.GetVisualDescendants().OfType<Button>().Single(button => (string?)button.Content == "Open Folder");
            Assert.IsTrue(openFolder.IsEffectivelyVisible);

            Task.Run(() => engine.Workspaces.Open(root, watch: false)).Wait();
            UiSession.Pump();

            Assert.IsFalse(openFolder.IsEffectivelyVisible);
        });
    }

    [TestMethod]
    public void WorkspaceOpenedAndClosedOnAnotherThread_ShellFollowsTheSharedEngine()
    {
        using var temp = TempWorkspace.Create();
        var root = temp.CreateDirectory("webshop");
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = Launch(app);
            var label = shell.ExplorerPane.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "WorkspaceLabel");
            Assert.AreEqual("No folder open", label.Text);

            Task.Run(() => engine.Workspaces.Open(root, watch: false)).Wait();
            UiSession.Pump();

            Assert.AreEqual("webshop", label.Text);
            Assert.AreEqual("webshop — Gerris", shell.Title);

            Task.Run(() => engine.Workspaces.Close()).Wait();
            UiSession.Pump();

            Assert.AreEqual("No folder open", label.Text);
            Assert.AreEqual("Gerris", shell.Title);
            shell.Close();
        });
    }

    /// <summary>Shows the main window the desktop entry point creates (Avalonia fixes the lifetime at start-up, so the headless app has none).</summary>
    private static ShellWindow Launch(App app)
    {
        var shell = app.CreateMainWindow();
        shell.Show();
        UiSession.Pump();
        return shell;
    }

    private static Rect RegionBounds(ShellWindow shell, Control region)
    {
        Assert.IsTrue(region.IsEffectivelyVisible, $"{region.Name} is not visible");
        Assert.AreSame(shell, TopLevel.GetTopLevel(region));
        var origin = region.TranslatePoint(default, shell)!.Value;
        return new Rect(origin, region.Bounds.Size);
    }
}
