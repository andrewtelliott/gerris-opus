using System.Runtime.Versioning;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-246: bounded, depth-limited, exclusion-aware tree listing with a continuation cursor.</summary>
[TestClass]
public sealed class TreePageTests
{
    [TestMethod]
    public void TreePage_WalkingPages_YieldsEveryVisibleEntryOnceInPathOrder()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/x.txt", "x");
        temp.WriteText("a/b/deep.txt", "d");
        temp.WriteText("skip/z.txt", "z");
        temp.WriteText("top.txt", "t");
        var files = Files(temp, "skip/");

        var pages = new List<FilePage>();
        string? cursor = null;
        do
        {
            var page = files.TreePage(".", 2, 2, cursor).Value;
            pages.Add(page);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        CollectionAssert.AreEqual(new[] { "a", "a/b", "a/x.txt", "top.txt" },
            pages.SelectMany(p => p.Entries).Select(e => e.Path.Value).ToArray());
    }

    [TestMethod]
    public void TreePage_DepthOne_ListsOnlyDirectChildren()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a/b/deep.txt", "d");
        temp.WriteText("top.txt", "t");

        var page = Files(temp).TreePage(".", 1, 100, null).Value;

        CollectionAssert.AreEqual(new[] { "a", "top.txt" }, page.Entries.Select(e => e.Path.Value).ToArray());
        Assert.IsNull(page.NextCursor);
    }

    [TestMethod]
    public void TreePage_ZeroLimitOrDepth_InvalidArgument()
    {
        using var temp = TempWorkspace.Create();
        var files = Files(temp);

        Assert.AreEqual(ErrorCodes.InvalidArgument, files.TreePage(".", 1, 0, null).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, files.TreePage(".", 0, 10, null).Error!.Code);
    }

    [TestMethod]
    public void TreePage_PathEscapingRoot_OutsideWorkspace()
    {
        using var temp = TempWorkspace.Create();

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, Files(temp).TreePage("../", 1, 10, null).Error!.Code);
    }

    [TestMethod]
    public void TreePage_MissingDirectory_NotFound()
    {
        using var temp = TempWorkspace.Create();

        Assert.AreEqual(ErrorCodes.NotFound, Files(temp).TreePage("nope", 1, 10, null).Error!.Code);
    }

    [TestMethod]
    public void TreePage_EntriesAddedOrRemovedBetweenPages_NoLossOrDuplicates()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a1.txt", "1");
        temp.WriteText("a2.txt", "2");
        temp.WriteText("a3.txt", "3");
        temp.WriteText("a4.txt", "4");
        var files = Files(temp);

        var first = files.TreePage(".", 1, 2, null).Value;
        File.Delete(temp.PathOf("a1.txt"));
        temp.WriteText("a0.txt", "0");
        var second = files.TreePage(".", 1, 10, first.NextCursor).Value;

        CollectionAssert.AreEqual(new[] { "a1.txt", "a2.txt" }, first.Entries.Select(e => e.Path.Value).ToArray());
        CollectionAssert.AreEqual(new[] { "a3.txt", "a4.txt" }, second.Entries.Select(e => e.Path.Value).ToArray());
        Assert.IsNull(second.NextCursor);
    }

    [TestMethod]
    public void TreePage_SmallPage_ListsOnlyTheDirectoriesItNeeds()
    {
        using var temp = TempWorkspace.Create();
        for (var i = 0; i < 50; i++)
        {
            temp.WriteText($"d{i:00}/inner.txt", "x");
        }

        var listed = 0;
        var page = Files(temp).TreePage(".", 3, 2, null, () => listed++).Value;

        Assert.AreEqual(2, page.Entries.Count);
        Assert.IsTrue(listed <= 4, $"Listed {listed} directories for a page of 2 entries; the walk must not scan the whole tree.");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void TreePage_UnreadableSubdirectory_EntryIsFlaggedAndChildrenOmitted()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix file modes are not available on Windows.");
        }

        using var temp = TempWorkspace.Create();
        temp.WriteText("locked/secret.txt", "s");
        temp.WriteText("open.txt", "o");
        var locked = temp.PathOf("locked");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var page = Files(temp).TreePage(".", 2, 10, null).Value;

            CollectionAssert.AreEqual(new[] { "locked", "open.txt" }, page.Entries.Select(e => e.Path.Value).ToArray());
            Assert.IsTrue(page.Entries[0].IsUnreadable);
            Assert.IsFalse(page.Entries[1].IsUnreadable);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestMethod]
    public void TreePage_CursorOutsideStart_InvalidArgument()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("src/a.txt", "a");
        temp.WriteText("other/b.txt", "b");

        Assert.AreEqual(ErrorCodes.InvalidArgument, Files(temp).TreePage("src", 2, 10, "other/b.txt").Error!.Code);
    }

    private static WorkspaceFiles Files(TempWorkspace temp, params string[] exclude)
    {
        var root = WorkspaceRoot.Open(temp.Root).Value;
        return new WorkspaceFiles(root, IgnoreRules.Create(exclude, root.Rules));
    }
}
