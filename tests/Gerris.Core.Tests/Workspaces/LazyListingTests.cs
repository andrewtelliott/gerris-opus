using System.Runtime.Versioning;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-050: expanding a directory reads that directory only, never descendants or file contents.</summary>
[TestClass]
public sealed class LazyListingTests
{
    [TestMethod]
    public void ListDirectory_ReturnsOnlyImmediateChildrenDirectoriesFirst()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/src/deep/nested/file.cs", "x");
        temp.WriteText("proj/src/a.cs", "x");
        temp.WriteText("proj/README.md", "readme");
        temp.WriteText("proj/b.txt", "bb");
        temp.CreateDirectory("proj/docs");
        var files = new WorkspaceFiles(WorkspaceRoot.Open(temp.PathOf("proj")).Value, IgnoreRules.None);

        var root = files.ListDirectory(string.Empty).Value;
        var src = files.ListDirectory("src").Value;

        CollectionAssert.AreEqual(new[] { "docs", "src", "b.txt", "README.md" }, root.Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { FileEntryKind.Directory, FileEntryKind.Directory, FileEntryKind.File, FileEntryKind.File }, root.Select(e => e.Kind).ToArray());
        Assert.AreEqual(6, root.Single(e => e.Name == "README.md").Length);
        CollectionAssert.AreEqual(new[] { "src/deep", "src/a.cs" }, src.Select(e => e.Path.Value).ToArray());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void ListDirectory_UnreadableSubdirectoryAndFile_ListedFromParentWithoutTouchingTheirContents()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/locked-dir/inner/secret.txt", "s");
        var secretFile = temp.WriteText("proj/locked.bin", new string('z', 4321));
        var lockedDir = temp.PathOf("proj/locked-dir");
        var files = new WorkspaceFiles(WorkspaceRoot.Open(temp.PathOf("proj")).Value, IgnoreRules.None);
        File.SetUnixFileMode(secretFile, UnixFileMode.None);
        File.SetUnixFileMode(lockedDir, UnixFileMode.None);
        try
        {
            // Listing a mode-000 directory's contents or reading a mode-000 file would fail (no IgnoreInaccessible),
            // so a successful parent listing proves neither happened.
            var root = files.ListDirectory(".");

            Assert.IsTrue(root.IsSuccess, root.Error?.ToString());
            Assert.AreEqual(FileEntryKind.Directory, root.Value.Single(e => e.Name == "locked-dir").Kind);
            Assert.AreEqual(4321, root.Value.Single(e => e.Name == "locked.bin").Length, "Size comes from metadata, not from reading.");
            Assert.AreEqual(ErrorCodes.PermissionDenied, files.ListDirectory("locked-dir").Error!.Code, "Expanding it is what reads it.");
        }
        finally
        {
            File.SetUnixFileMode(lockedDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(secretFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [TestMethod]
    public void ListDirectory_WideTree_ReturnsTopLevelCountRegardlessOfDescendantCount()
    {
        using var temp = TempWorkspace.Create();
        for (var d = 0; d < 40; d++)
        {
            for (var f = 0; f < 50; f++)
            {
                temp.WriteText($"proj/dir{d:00}/sub/file{f:00}.txt", "x");
            }
        }

        var files = new WorkspaceFiles(WorkspaceRoot.Open(temp.PathOf("proj")).Value, IgnoreRules.None);

        var root = files.ListDirectory(string.Empty).Value;

        Assert.HasCount(40, root, "2,000 descendant files must not appear or be visited.");
        Assert.IsTrue(root.All(e => e.Kind == FileEntryKind.Directory && e.Length == 0));
    }

    [TestMethod]
    public void ListDirectory_FileMissingOrOutsideRoot_ReturnsTypedErrors()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "a");
        var files = new WorkspaceFiles(WorkspaceRoot.Open(temp.PathOf("proj")).Value, IgnoreRules.None);

        Assert.AreEqual(ErrorCodes.InvalidArgument, files.ListDirectory("a.txt").Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, files.ListDirectory("missing").Error!.Code);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, files.ListDirectory("..").Error!.Code);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void ListDirectory_SymlinkEntries_AreFlaggedAndNotFollowedDuringListing()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/real/x.txt", "x");
        File.CreateSymbolicLink(temp.PathOf("proj/link-to-real"), "real");
        File.CreateSymbolicLink(temp.PathOf("proj/dangling"), "nowhere");
        var files = new WorkspaceFiles(WorkspaceRoot.Open(temp.PathOf("proj")).Value, IgnoreRules.None);

        var root = files.ListDirectory(string.Empty).Value;

        Assert.IsTrue(root.Single(e => e.Name == "link-to-real").IsLink);
        Assert.IsFalse(root.Single(e => e.Name == "real").IsLink);
        Assert.IsFalse(root.Any(e => e.Name == "x.txt"));
    }
}
