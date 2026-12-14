using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-055: delete needs explicit recursion for non-empty directories and never loses unsaved edits.</summary>
[TestClass]
public sealed class DeleteTests
{
    [TestMethod]
    public void Delete_DirectoryWithCleanOpenDocument_LaterEditOfThatDocumentIsRefusedNotLost()
    {
        using var fixture = Fixture.Create(("dir/a.txt", "a"));
        var open = fixture.Documents.Open("dir/a.txt").Value;

        Assert.IsTrue(fixture.Operations.Delete("dir", recursive: true).IsSuccess);
        var late = open.Document.ApplyEdits(open.Document.Version, [TextEdit.Insert(0, "late")]);

        Assert.AreEqual(ErrorCodes.InvalidState, late.Error!.Code);
        Assert.AreEqual("closed", late.Error.Details!["reason"]);
        Assert.IsNull(fixture.Documents.Find("dir/a.txt"));
    }

    [TestMethod]
    public void Delete_FileWithCleanOpenDocument_RemovesFileAndClosesDocument()
    {
        using var fixture = Fixture.Create(("a.txt", "a"));
        fixture.Documents.Open("a.txt");

        Assert.IsTrue(fixture.Operations.Delete("a.txt").IsSuccess);

        Assert.IsFalse(File.Exists(fixture.Path("a.txt")));
        Assert.IsNull(fixture.Documents.Find("a.txt"));
    }

    [TestMethod]
    public void Delete_NonEmptyDirectory_RequiresRecursiveOptIn()
    {
        using var fixture = Fixture.Create(("dir/sub/x.txt", "x"));
        Directory.CreateDirectory(fixture.Path("empty"));

        var refused = fixture.Operations.Delete("dir");

        Assert.AreEqual(ErrorCodes.InvalidState, refused.Error!.Code);
        Assert.AreEqual("directory_not_empty", refused.Error.Details!["reason"]);
        Assert.IsTrue(File.Exists(fixture.Path("dir/sub/x.txt")));
        Assert.IsTrue(fixture.Operations.Delete("empty").IsSuccess, "An empty directory needs no opt-in.");
        Assert.IsTrue(fixture.Operations.Delete("dir", recursive: true).IsSuccess);
        Assert.IsFalse(Directory.Exists(fixture.Path("dir")));
    }

    [TestMethod]
    public void Delete_FileWithDirtyOpenDocument_IsRefusedAndKeepsFileAndEdits()
    {
        using var fixture = Fixture.Create(("a.txt", "disk"));
        var open = fixture.Documents.Open("a.txt").Value;
        open.Document.ApplyEdits(open.Document.Version, [TextEdit.Insert(0, "unsaved ")]);

        var result = fixture.Operations.Delete("a.txt");

        Assert.AreEqual("unsaved_changes", result.Error!.Details!["reason"]);
        Assert.IsTrue(File.Exists(fixture.Path("a.txt")));
        Assert.AreSame(open, fixture.Documents.Find("a.txt"));
        Assert.AreEqual("unsaved disk", open.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Delete_RecursiveTreeContainingDirtyDocument_RefusesWholeDeleteAndClosesNothing()
    {
        using var fixture = Fixture.Create(("dir/clean.txt", "c"), ("dir/deep/dirty.txt", "d"));
        var clean = fixture.Documents.Open("dir/clean.txt").Value;
        var dirty = fixture.Documents.Open("dir/deep/dirty.txt").Value;
        dirty.Document.ApplyEdits(dirty.Document.Version, [TextEdit.Insert(1, "!")]);

        var result = fixture.Operations.Delete("dir", recursive: true);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual("dir/deep/dirty.txt", result.Error.Details!["documents"]);
        Assert.IsTrue(File.Exists(fixture.Path("dir/clean.txt")));
        Assert.IsTrue(File.Exists(fixture.Path("dir/deep/dirty.txt")));
        Assert.AreSame(clean, fixture.Documents.Find("dir/clean.txt"));
        Assert.AreSame(dirty, fixture.Documents.Find("dir/deep/dirty.txt"));
    }

    [TestMethod]
    [DataRow("", ErrorCodes.InvalidArgument, DisplayName = "root")]
    [DataRow("../outside.txt", ErrorCodes.OutsideWorkspace, DisplayName = "escape")]
    [DataRow("missing.txt", ErrorCodes.NotFound, DisplayName = "missing")]
    public void Delete_InvalidTargets_FailWithTypedErrors(string path, string code)
    {
        using var fixture = Fixture.Create(("a.txt", "a"));

        Assert.AreEqual(code, fixture.Operations.Delete(path, recursive: true).Error!.Code);
        Assert.IsTrue(File.Exists(fixture.Path("a.txt")));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Delete_Links_RemoveOnlyTheLinkNeverTheTargetContents()
    {
        using var fixture = Fixture.Create(("real/keep.txt", "keep"), ("file.txt", "f"));
        Directory.CreateSymbolicLink(fixture.Path("dir-link"), "real");
        File.CreateSymbolicLink(fixture.Path("file-link"), "file.txt");
        File.CreateSymbolicLink(fixture.Path("dangling"), "nowhere");

        Assert.IsTrue(fixture.Operations.Delete("dir-link", recursive: true).IsSuccess);
        Assert.IsTrue(fixture.Operations.Delete("file-link").IsSuccess);
        Assert.IsTrue(fixture.Operations.Delete("dangling").IsSuccess);

        Assert.AreEqual("keep", File.ReadAllText(fixture.Path("real/keep.txt")));
        Assert.AreEqual("f", File.ReadAllText(fixture.Path("file.txt")));
        CollectionAssert.AreEquivalent(new[] { "file.txt", "real" }, Directory.GetFileSystemEntries(fixture.Path(string.Empty)).Select(Path.GetFileName).ToArray());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;

        private Fixture(TempWorkspace temp, WorkspaceRoot root)
        {
            _temp = temp;
            Documents = new DocumentRegistry(root);
            Operations = new FileOperations(root, Documents);
        }

        public DocumentRegistry Documents { get; }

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
