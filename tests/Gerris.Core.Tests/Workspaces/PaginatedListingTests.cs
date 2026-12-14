using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-051: file metadata and deterministic, cursor-paginated listings.</summary>
[TestClass]
public sealed class PaginatedListingTests
{
    [TestMethod]
    public void ListPage_WalkingAllPages_YieldsFullListingInOrderExactlyOnce()
    {
        using var temp = TempWorkspace.Create();
        for (var i = 0; i < 20; i++)
        {
            temp.WriteText($"proj/file{i}.txt", "x");
        }

        for (var i = 0; i < 5; i++)
        {
            temp.CreateDirectory($"proj/Dir{i}");
        }

        var files = Files(temp);

        var pages = WalkAll(files, ".", 10);

        CollectionAssert.AreEqual(new[] { 10, 10, 5 }, pages.Select(p => p.Entries.Count).ToArray());
        Assert.IsNull(pages[^1].NextCursor);
        CollectionAssert.AreEqual(
            files.ListDirectory(".").Value.Select(e => e.Name).ToArray(),
            pages.SelectMany(p => p.Entries).Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "Dir0", "Dir1", "Dir2", "Dir3", "Dir4", "file0.txt", "file1.txt", "file10.txt" },
            pages[0].Entries.Take(8).Select(e => e.Name).ToArray(), "Directories first, then case-insensitive ordinal names.");
    }

    [TestMethod]
    public void ListPage_RepeatedCalls_ReturnIdenticalPagesAndCursors()
    {
        using var temp = TempWorkspace.Create();
        foreach (var name in new[] { "b", "C", "a", "_x", "Z1", "z0", "é", "e" })
        {
            temp.WriteText($"proj/{name}", name);
        }

        var files = Files(temp);

        var first = files.ListPage(".", 3, null).Value;
        var second = files.ListPage(".", 3, null).Value;

        CollectionAssert.AreEqual(first.Entries.Select(e => e.Name).ToArray(), second.Entries.Select(e => e.Name).ToArray());
        Assert.AreEqual(first.NextCursor, second.NextCursor);
    }

    [TestMethod]
    public void ListPage_EntriesAddedAndRemovedBetweenPages_NoDuplicatesNoSkipsAfterCursor()
    {
        using var temp = TempWorkspace.Create();
        foreach (var name in new[] { "a", "b", "c", "d", "e", "f" })
        {
            temp.WriteText($"proj/{name}.txt", name);
        }

        var files = Files(temp);
        var page1 = files.ListPage(".", 3, null).Value;
        File.Delete(temp.PathOf("proj/b.txt"));
        temp.WriteText("proj/aa.txt", "inserted before the cursor");
        temp.WriteText("proj/dd.txt", "inserted after the cursor");

        var page2 = files.ListPage(".", 10, page1.NextCursor).Value;

        CollectionAssert.AreEqual(new[] { "a.txt", "b.txt", "c.txt" }, page1.Entries.Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "d.txt", "dd.txt", "e.txt", "f.txt" }, page2.Entries.Select(e => e.Name).ToArray());
        Assert.IsNull(page2.NextCursor);
    }

    [TestMethod]
    [DataRow("not base64 !!", DisplayName = "garbage")]
    [DataRow("djIAc3ViAGYAeA==", DisplayName = "unknown version (v2)")]
    [DataRow("", DisplayName = "empty")]
    public void ListPage_MalformedCursor_IsRejected(string cursor)
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "a");

        var result = Files(temp).ListPage(".", 10, cursor);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void ListPage_CursorFromAnotherDirectory_IsRejected()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/one/a.txt", "a");
        temp.WriteText("proj/one/b.txt", "b");
        temp.WriteText("proj/two/a.txt", "a");
        temp.WriteText("proj/two/b.txt", "b");
        var root = WorkspaceRoot.Open(temp.PathOf("proj")).Value;
        var files = new WorkspaceFiles(root, IgnoreRules.None);
        var fromOne = files.ListPage("one", 1, null).Value.NextCursor;
        var fromTwo = files.ListPage("two", 1, null).Value.NextCursor;
        Assert.IsNotNull(fromOne);

        Assert.AreEqual(ErrorCodes.InvalidArgument, files.ListPage("two", 1, fromOne).Error!.Code);
        Assert.AreEqual("b.txt", files.ListPage("two", 1, fromTwo).Value.Entries.Single().Name, "A cursor issued for this directory continues it.");
        if (root.Rules.Case == PathCaseSensitivity.Insensitive)
        {
            Assert.AreEqual("b.txt", files.ListPage("TWO/", 1, fromTwo).Value.Entries.Single().Name, "Another spelling of the same directory on this volume is the same listing.");
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(WorkspaceFiles.MaxPageSize + 1)]
    public void ListPage_PageSizeOutOfRange_IsRejected(int limit)
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");

        Assert.AreEqual(ErrorCodes.InvalidArgument, Files(temp).ListPage(".", limit, null).Error!.Code);
    }

    [TestMethod]
    public void GetMetadata_FileDirectoryMissingOutside_ReportsMetadataOrTypedError()
    {
        using var temp = TempWorkspace.Create();
        var file = temp.WriteText("proj/src/app.cs", "class App {}");
        var stamp = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);
        var files = Files(temp);

        var meta = files.GetMetadata("src/app.cs").Value;
        var dir = files.GetMetadata("src").Value;

        Assert.AreEqual(("src/app.cs", FileEntryKind.File, 12L, false), (meta.Path.Value, meta.Kind, meta.Length, meta.IsLink));
        Assert.AreEqual(stamp, meta.LastWriteUtc.UtcDateTime);
        Assert.AreEqual(FileEntryKind.Directory, dir.Kind);
        Assert.AreEqual(ErrorCodes.NotFound, files.GetMetadata("src/missing.cs").Error!.Code);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, files.GetMetadata("../x").Error!.Code);
    }

    private static List<FilePage> WalkAll(WorkspaceFiles files, string path, int limit)
    {
        var pages = new List<FilePage>();
        string? cursor = null;
        do
        {
            var page = files.ListPage(path, limit, cursor).Value;
            pages.Add(page);
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return pages;
    }

    private static WorkspaceFiles Files(TempWorkspace temp) => new(WorkspaceRoot.Open(temp.PathOf("proj")).Value, IgnoreRules.None);
}
