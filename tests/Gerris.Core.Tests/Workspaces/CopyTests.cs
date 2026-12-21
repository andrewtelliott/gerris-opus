using System.Runtime.Versioning;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-054: copy files and trees with an explicit overwrite policy.</summary>
[TestClass]
public sealed class CopyTests
{
    [TestMethod]
    public void Copy_File_DuplicatesBytesAndLeavesSourceUntouched()
    {
        using var fixture = Fixture.Create(("a.bin", "payload\r\nline2"));

        var copied = fixture.Operations.Copy("a.bin", "nested/dir/b.bin");

        Assert.IsTrue(copied.IsSuccess, copied.Error?.ToString());
        CollectionAssert.AreEqual(File.ReadAllBytes(fixture.Path("a.bin")), File.ReadAllBytes(fixture.Path("nested/dir/b.bin")));
        Assert.AreEqual(14, copied.Value.Length);
    }

    [TestMethod]
    public void Copy_Tree_ReproducesEveryDirectoryAndFileIncludingEmptyOnes()
    {
        using var fixture = Fixture.Create(("app/a.cs", "a"), ("app/sub/b.cs", "bb"), ("app/sub/deeper/c.cs", "ccc"));
        Directory.CreateDirectory(fixture.Path("app/empty"));

        Assert.IsTrue(fixture.Operations.Copy("app", "app-copy").IsSuccess);

        Assert.AreEqual(Snapshot(fixture.Path("app")), Snapshot(fixture.Path("app-copy")));
        Assert.IsTrue(Directory.Exists(fixture.Path("app-copy/empty")));
        Assert.IsEmpty(Directory.GetFileSystemEntries(fixture.Path(string.Empty), ".gerris-copy-*"));
    }

    [TestMethod]
    [DataRow("app", "app/sub/app", DisplayName = "into own descendant")]
    [DataRow("app", "app", DisplayName = "onto itself")]
    public void Copy_IntoItself_IsRejectedAndCreatesNothing(string source, string destination)
    {
        using var fixture = Fixture.Create(("app/sub/x.txt", "x"));
        var before = Snapshot(fixture.Path(string.Empty));

        var result = fixture.Operations.Copy(source, destination, overwrite: true);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual(before, Snapshot(fixture.Path(string.Empty)));
    }

    [TestMethod]
    public void Copy_OntoExistingFile_RequiresOverwrite()
    {
        using var fixture = Fixture.Create(("a.txt", "new"), ("b.txt", "old"));

        var refused = fixture.Operations.Copy("a.txt", "b.txt");
        Assert.AreEqual(ErrorCodes.AlreadyExists, refused.Error!.Code);
        Assert.AreEqual("old", File.ReadAllText(fixture.Path("b.txt")));

        Assert.IsTrue(fixture.Operations.Copy("a.txt", "b.txt", overwrite: true).IsSuccess);
        Assert.AreEqual("new", File.ReadAllText(fixture.Path("b.txt")));
    }

    [TestMethod]
    public void Copy_OntoExistingDirectory_IsRefusedEvenWithOverwrite()
    {
        using var fixture = Fixture.Create(("src/a.txt", "a"), ("dst/keep.txt", "keep"));

        Assert.AreEqual(ErrorCodes.AlreadyExists, fixture.Operations.Copy("src", "dst", overwrite: true).Error!.Code);
        Assert.AreEqual(ErrorCodes.AlreadyExists, fixture.Operations.Copy("src/a.txt", "dst", overwrite: true).Error!.Code);
        CollectionAssert.AreEqual(new[] { "keep.txt" }, Directory.GetFileSystemEntries(fixture.Path("dst")).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void Copy_EscapeOrMissingSource_FailsWithTypedErrors()
    {
        using var fixture = Fixture.Create(("a.txt", "a"));

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Operations.Copy("a.txt", "../a.txt").Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, fixture.Operations.Copy("missing.txt", "b.txt").Error!.Code);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Copy_TreeWithLinks_RecreatesLinksWithoutFollowingThem()
    {
        using var fixture = Fixture.Create(("app/real.txt", "r"));
        File.CreateSymbolicLink(fixture.Path("app/link.txt"), "real.txt");
        Directory.CreateSymbolicLink(fixture.Path("app/loop"), ".");

        Assert.IsTrue(fixture.Operations.Copy("app", "copy").IsSuccess, "A self-referencing link must not make the copy recurse.");

        Assert.AreEqual("real.txt", new FileInfo(fixture.Path("copy/link.txt")).LinkTarget);
        Assert.AreEqual(".", new DirectoryInfo(fixture.Path("copy/loop")).LinkTarget);
        Assert.AreEqual("r", File.ReadAllText(fixture.Path("copy/link.txt")));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    [DataRow("real.txt", false, DisplayName = "link to a file")]
    [DataRow("missing.txt", false, DisplayName = "dangling link")]
    [DataRow("../outside.txt", false, DisplayName = "link to a file outside the workspace")]
    [DataRow("../outside-dir", true, DisplayName = "link to a directory outside the workspace")]
    public void Copy_Link_SucceedsAndReturnsTheNewLinkEntryNotItsTarget(string linkTarget, bool directory)
    {
        using var fixture = Fixture.Create(("real.txt", "real content"));
        File.WriteAllText(fixture.Path("../outside.txt"), "outside");
        Directory.CreateDirectory(fixture.Path("../outside-dir"));
        if (directory)
        {
            Directory.CreateSymbolicLink(fixture.Path("link"), linkTarget);
        }
        else
        {
            File.CreateSymbolicLink(fixture.Path("link"), linkTarget);
        }

        var copied = fixture.Operations.Copy("link", "copy");

        Assert.IsTrue(copied.IsSuccess, copied.Error?.ToString());
        Assert.AreEqual(("copy", true, directory ? FileEntryKind.Directory : FileEntryKind.File, 0L), (copied.Value.Path.Value, copied.Value.IsLink, copied.Value.Kind, copied.Value.Length));
        Assert.AreEqual(linkTarget, new FileInfo(fixture.Path("copy")).LinkTarget);
        Assert.AreEqual(linkTarget, new FileInfo(fixture.Path("link")).LinkTarget, "The source link stays.");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Copy_TreeFailingPartWay_LeavesNoPartialDestination()
    {
        using var fixture = Fixture.Create(("app/a.txt", "a"), ("app/b/unreadable.txt", "secret"), ("app/c.txt", "c"));
        var unreadable = fixture.Path("app/b/unreadable.txt");
        File.SetUnixFileMode(unreadable, UnixFileMode.None);
        try
        {
            var result = fixture.Operations.Copy("app", "copy");

            Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
            Assert.IsFalse(Directory.Exists(fixture.Path("copy")));
            Assert.IsEmpty(Directory.GetFileSystemEntries(fixture.Path(string.Empty), ".gerris-copy-*"));
        }
        finally
        {
            File.SetUnixFileMode(unreadable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static string Snapshot(string directory) =>
        string.Join('\n', Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
            .Select(p => (Relative: Path.GetRelativePath(directory, p).Replace('\\', '/'), Path: p))
            .OrderBy(e => e.Relative, StringComparer.Ordinal)
            .Select(e => Directory.Exists(e.Path) ? e.Relative + "/" : $"{e.Relative}={File.ReadAllText(e.Path)}"));

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;

        private Fixture(TempWorkspace temp, WorkspaceRoot root)
        {
            _temp = temp;
            Operations = new FileOperations(root, new DocumentRegistry(root));
        }

        public FileOperations Operations { get; }

        public static Fixture Create(params (string Path, string Text)[] files)
        {
            var temp = TempWorkspace.Create();
            temp.CreateDirectory("proj");
            foreach (var (path, text) in files)
            {
                temp.WriteText("proj/" + path, text);
            }

            return new Fixture(temp, WorkspaceRoot.Open(temp.PathOf("proj")).Value);
        }

        public string Path(string relative) => _temp.PathOf("proj/" + relative);

        public void Dispose() => _temp.Dispose();
    }
}
