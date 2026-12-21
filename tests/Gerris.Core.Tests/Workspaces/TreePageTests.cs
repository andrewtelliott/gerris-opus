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

    private static WorkspaceFiles Files(TempWorkspace temp, params string[] exclude)
    {
        var root = WorkspaceRoot.Open(temp.Root).Value;
        return new WorkspaceFiles(root, IgnoreRules.Create(exclude, root.Rules));
    }
}
