using System.Collections.Specialized;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.Desktop.Explorer;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-079: the explorer lists folders lazily, pages large folders, opens files through the editor tabs,
/// refreshes only the loaded folders a watcher batch touches, and shows listing errors on the folder node.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class ExplorerTreeTests
{
    [TestMethod]
    public void Open_WorkspaceWithNestedFolders_ListsOnlyTheRoot()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/b/c.txt", "deep");
        temp.WriteText("top.txt", "top");
        WithTree(temp, false, (engine, shell, tree) =>
        {
            Assert.AreEqual(1, tree.ListingCount, "opening lists only the root folder");
            CollectionAssert.AreEqual(new[] { "a", "top.txt" }, EntryNames(tree).ToArray());
            Assert.IsFalse(tree.Rows.Any(row => row.Depth > 0), "nothing below the root is listed");
            Assert.IsNull(Row(tree, "a").Node.Children, "an unexpanded folder holds no child nodes");
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Expand_Folder_ListsOnlyThatFolder()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/b/c.txt", "deep");
        temp.WriteText("a/x.txt", "x");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "a"));
            await tree.Settle();
            Assert.AreEqual(2, tree.ListingCount);
            CollectionAssert.AreEqual(new[] { "a", "b", "x.txt" }, EntryNames(tree).ToArray());
            Assert.IsFalse(tree.Rows.Any(row => row.Node.Name == "c.txt"), "the sub-subfolder stays unlisted");
        });
    }

    [TestMethod]
    public void Collapse_Folder_DropsItsRowsAndChildNodes()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/b/c.txt", "deep");
        temp.WriteText("top.txt", "top");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "a"));
            await tree.Settle();
            tree.Activate(Row(tree, "b"));
            await tree.Settle();
            CollectionAssert.AreEqual(new[] { "a", "b", "c.txt", "top.txt" }, EntryNames(tree).ToArray());

            tree.Activate(Row(tree, "a"));
            await tree.Settle();
            CollectionAssert.AreEqual(new[] { "a", "top.txt" }, EntryNames(tree).ToArray());
            Assert.IsNull(Row(tree, "a").Node.Children);
        });
    }

    [TestMethod]
    public void Collapse_WhileListing_DropsTheLateResult()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/x.txt", "x");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "a"));
            tree.Activate(Row(tree, "a"));
            await tree.Settle();
            Assert.IsFalse(tree.Rows.Any(row => row.Node.Name == "x.txt"), "a collapsed folder shows no late result");

            tree.Activate(Row(tree, "a"));
            await tree.Settle();
            Assert.IsTrue(tree.Rows.Any(row => row.Node.Name == "x.txt"), "re-expanding lists the folder again");
        });
    }

    [TestMethod]
    public void Close_WorkspaceWhileListing_DropsTheLateResult()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/x.txt", "x");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "a"));
            engine.Workspaces.Close();
            await tree.Settle();
            Assert.IsEmpty(tree.Rows);
        });
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public void Expand_UnreadableFolder_ErrorShowsOnItsNodeOnly()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("locked");
        var locked = temp.PathOf("locked");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            WithTree(temp, false, async (engine, shell, tree) =>
            {
                Assert.IsFalse(tree.Rows.Any(row => row.IsError), "nothing is listed until the folder is expanded");
                tree.Activate(Row(tree, "locked"));
                await tree.Settle();
                var error = tree.Rows.Single(row => row.Kind == RowKind.Status);
                Assert.IsTrue(error.IsError);
                Assert.AreSame(Row(tree, "locked").Node, error.Node, "the error belongs to the folder node");
                Assert.IsTrue(error.Text.StartsWith("Cannot list:", StringComparison.Ordinal));
            });
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestMethod]
    public void Expand_LargeFolder_PagesAndLoadsMoreOnActivation()
    {
        const int pageSize = 500;
        using var temp = TempWorkspace.Create();
        for (var i = 0; i < pageSize + 1; i++)
        {
            temp.WriteText($"big/f{i:D4}.txt", "");
        }

        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "big"));
            await tree.Settle();
            Assert.HasCount(pageSize, tree.Rows.Where(row => row.Kind == RowKind.Entry && row.Depth == 1));
            var more = tree.Rows.Single(row => row.Kind == RowKind.LoadMore);
            Assert.IsTrue(tree.List.ItemsPanelRoot!.Children.Count < tree.Rows.Count, "rows are virtualised, not all realised");

            tree.Activate(more);
            await tree.Settle();
            Assert.HasCount(pageSize + 1, tree.Rows.Where(row => row.Kind == RowKind.Entry && row.Depth == 1));
            Assert.IsFalse(tree.Rows.Any(row => row.Kind == RowKind.LoadMore), "the last page has no load-more row");
        });
    }

    [TestMethod]
    public void ApplyBatch_SiblingCreatedAndDeleted_KeepsSelectionAndChangesOnlyTheDifference()
    {
        using var temp = TempWorkspace.Create();
        for (var i = 0; i < 40; i++)
        {
            temp.WriteText($"a/f{i:D2}.txt", "");
        }

        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "a"));
            await tree.Settle();
            var selected = Row(tree, "f20.txt");
            tree.List.SelectedItem = selected;
            var rules = engine.Workspaces.Current!.Root.Rules;
            var changes = new List<NotifyCollectionChangedEventArgs>();
            ((INotifyCollectionChanged)tree.Rows).CollectionChanged += (_, e) => changes.Add(e);

            temp.WriteText("a/sibling.txt", "new");
            tree.ApplyBatch([new FileChange(FileChangeKind.Created, WorkspacePath.Parse("a/sibling.txt", rules))]);
            await tree.Settle();
            Assert.AreSame(selected, tree.List.SelectedItem, "a created sibling keeps the selection");
            Assert.HasCount(1, changes, "one inserted row is one collection change, not a rebuild of the folder");
            Assert.AreEqual(NotifyCollectionChangedAction.Add, changes[0].Action);

            changes.Clear();
            File.Delete(temp.PathOf("a/sibling.txt"));
            tree.ApplyBatch([new FileChange(FileChangeKind.Deleted, WorkspacePath.Parse("a/sibling.txt", rules))]);
            await tree.Settle();
            Assert.AreSame(selected, tree.List.SelectedItem, "a deleted sibling keeps the selection");
            Assert.HasCount(1, changes, "one removed row is one collection change");
            Assert.AreEqual(NotifyCollectionChangedAction.Remove, changes[0].Action);
            Assert.HasCount(40, EntryNames(tree).Where(name => name != "a"));
        });
    }

    [TestMethod]
    public void ApplyBatch_FolderWithLoadedPages_RelistsEveryLoadedEntry()
    {
        using var temp = TempWorkspace.Create();
        for (var i = 0; i < 5; i++)
        {
            temp.WriteText($"big/f{i}.txt", "");
        }

        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "big"));
            await tree.Settle();
            tree.Activate(tree.Rows.Single(row => row.Kind == RowKind.LoadMore));
            await tree.Settle();
            Assert.HasCount(4, tree.Rows.Where(row => row.Kind == RowKind.Entry && row.Depth == 1));

            var rules = engine.Workspaces.Current!.Root.Rules;
            temp.WriteText("big/zz.txt", "new");
            tree.ApplyBatch([new FileChange(FileChangeKind.Created, WorkspacePath.Parse("big/zz.txt", rules))]);
            await tree.Settle();
            Assert.HasCount(4, tree.Rows.Where(row => row.Kind == RowKind.Entry && row.Depth == 1), "a refresh re-lists the four loaded entries, not only the first page");
            Assert.IsTrue(tree.Rows.Any(row => row.Kind == RowKind.LoadMore), "the folder still has a next page");
        }, pageSize: 2);
    }

    [TestMethod]
    public void Activate_File_OpensThroughEditorTabs()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("notes.txt", "notes");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "notes.txt"));
            await tree.Settle();
            Assert.HasCount(1, shell.Tabs.Tabs);
            Assert.AreEqual("notes.txt", shell.Tabs.Active!.Title);
        });
    }

    [TestMethod]
    public void Keyboard_RightLeftTogglesFolderAndEnterOpensFile()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/x.txt", "x");
        temp.WriteText("notes.txt", "notes");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.List.SelectedItem = Row(tree, "a");
            ShellTesting.Settle(shell);
            // The list itself is not focusable; its selected item container takes the keyboard.
            tree.List.ContainerFromIndex(tree.List.SelectedIndex)!.Focus();
            Assert.IsTrue(tree.List.IsKeyboardFocusWithin, "keyboard focus lies within the list");
            Press(shell, Key.Right);
            await tree.Settle();
            Assert.IsTrue(Row(tree, "a").Node.Expanded);

            Press(shell, Key.Left);
            await tree.Settle();
            Assert.IsFalse(Row(tree, "a").Node.Expanded);

            tree.List.SelectedItem = Row(tree, "notes.txt");
            ShellTesting.Settle(shell);
            tree.List.ContainerFromIndex(tree.List.SelectedIndex)!.Focus();
            Press(shell, Key.Enter);
            await tree.Settle();
            Assert.HasCount(1, shell.Tabs.Tabs);
        });
    }

    [TestMethod]
    public void ApplyBatch_ChangeInLoadedFolder_RefreshesOnlyThatFolder()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/x.txt", "x");
        temp.WriteText("b/y.txt", "y");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "a"));
            await tree.Settle();
            var rules = engine.Workspaces.Current!.Root.Rules;
            temp.WriteText("a/new.txt", "new");
            temp.WriteText("b/added.txt", "added");
            tree.ApplyBatch(
            [
                new FileChange(FileChangeKind.Created, WorkspacePath.Parse("a/new.txt", rules)),
                new FileChange(FileChangeKind.Created, WorkspacePath.Parse("b/added.txt", rules)),
            ]);
            await tree.Settle();

            Assert.IsTrue(tree.Rows.Any(row => row.Node.Name == "new.txt"), "the loaded folder shows the new file");
            Assert.IsFalse(tree.Rows.Any(row => row.Node.Name == "added.txt"), "the unloaded folder is not listed");
            Assert.AreEqual(3, tree.ListingCount, "root, a and a's refresh; b is never listed");
        });
    }

    [TestMethod]
    public void Activate_FileDeletedOnDisk_ErrorShowsOnItsNode()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("gone.txt", "gone");
        WithTree(temp, false, async (engine, shell, tree) =>
        {
            File.Delete(temp.PathOf("gone.txt"));
            tree.Activate(Row(tree, "gone.txt"));
            await tree.Settle();
            Assert.IsTrue(Row(tree, "gone.txt").IsError);
            Assert.HasCount(0, shell.Tabs.Tabs);
        });
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Watcher_FileCreatedInLoadedFolder_AppearsWithoutReopening()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/x.txt", "x");
        WithTree(temp, true, async (engine, shell, tree) =>
        {
            tree.Activate(Row(tree, "a"));
            await tree.Settle();

            // The stream may start after the first write, so each attempt rewrites the file and waits a bounded time for a batch.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            for (var attempt = 0; !tree.Rows.Any(row => row.Node.Name == "live.txt") && DateTime.UtcNow < deadline; attempt++)
            {
                temp.WriteText("a/live.txt", attempt.ToString());
                var applied = new TaskCompletionSource();
                void OnBatch() => applied.TrySetResult();
                tree.BatchApplied += OnBatch;
                try
                {
                    await applied.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (TimeoutException)
                {
                    // No batch yet; the next attempt rewrites the file.
                }
                finally
                {
                    tree.BatchApplied -= OnBatch;
                }
            }

            Assert.IsTrue(tree.Rows.Any(row => row.Node.Name == "live.txt"), "the watcher refreshed the loaded folder");
        });
    }

    private static IEnumerable<string> EntryNames(ExplorerTree tree) =>
        tree.Rows.Where(row => row.Kind == RowKind.Entry).Select(row => row.Node.Name);

    private static ExplorerRow Row(ExplorerTree tree, string name) =>
        tree.Rows.Single(row => row.Kind == RowKind.Entry && row.Node.Name == name);

    private static void Press(ShellWindow shell, Key key)
    {
        shell.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        shell.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
        ShellTesting.Settle(shell);
    }

    private static void WithTree(TempWorkspace temp, bool watch, Func<GerrisEngine, ShellWindow, ExplorerTree, Task> body, int pageSize = 500) =>
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            shell.Explorer.PageSize = pageSize;
            engine.Workspaces.Open(temp.Root, watch: watch);
            await shell.Explorer.Settle();
            await body(engine, shell, shell.Explorer);
            shell.Close();
        });
}
