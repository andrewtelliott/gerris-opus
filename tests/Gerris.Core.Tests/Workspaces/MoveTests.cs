using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-053: rename/move keeps open documents' live buffers and versions; collisions change nothing.</summary>
[TestClass]
public sealed class MoveTests
{
    [TestMethod]
    public void Move_OpenDirtyFile_RetainsBufferVersionAndDirtyStateUnderNewPath()
    {
        using var fixture = Fixture.Create(("src/old.cs", "class Old {}"));
        var open = fixture.Documents.Open("src/old.cs").Value;
        open.Document.ApplyEdits(open.Document.Version, [TextEdit.Insert(0, "// edited\n")]);
        var document = open.Document;
        var version = document.Version;

        var moved = fixture.Operations.Move("src/old.cs", "lib/New.cs");

        Assert.IsTrue(moved.IsSuccess, moved.Error?.ToString());
        Assert.AreSame(open, fixture.Documents.Find("lib/New.cs"));
        Assert.AreSame(document, open.Document);
        Assert.AreEqual(version, document.Version, "Moving is not an edit.");
        Assert.IsTrue(document.IsDirty);
        Assert.IsNull(fixture.Documents.Find("src/old.cs"));
        Assert.IsFalse(File.Exists(fixture.Path("src/old.cs")));
        Assert.AreEqual("class Old {}", File.ReadAllText(fixture.Path("lib/New.cs")), "Unsaved edits stay in memory.");

        Assert.IsTrue(fixture.Documents.Save(open.Id).IsSuccess, "The disk stamp survives a rename, so saving is not a conflict.");
        Assert.AreEqual("// edited\nclass Old {}", File.ReadAllText(fixture.Path("lib/New.cs")));
    }

    [TestMethod]
    public void Move_DirectoryWithOpenDocuments_RebasesEveryIdentity()
    {
        using var fixture = Fixture.Create(("app/a.cs", "a"), ("app/sub/b.cs", "b"), ("other.cs", "o"));
        var a = fixture.Documents.Open("app/a.cs").Value;
        var b = fixture.Documents.Open("app/sub/b.cs").Value;
        var other = fixture.Documents.Open("other.cs").Value;

        Assert.IsTrue(fixture.Operations.Move("app", "src/app2").IsSuccess);

        Assert.AreEqual("src/app2/a.cs", a.Id.Path.Value);
        Assert.AreEqual("src/app2/sub/b.cs", b.Id.Path.Value);
        Assert.AreSame(b, fixture.Documents.Find("src/app2/sub/b.cs"));
        Assert.AreEqual("other.cs", other.Id.Path.Value);
        CollectionAssert.AreEquivalent(new[] { "other.cs", "src/app2/a.cs", "src/app2/sub/b.cs" }, fixture.Documents.OpenDocuments.Select(d => d.Id.Path.Value).ToArray());
    }

    [TestMethod]
    public void Move_DestinationExists_RejectedAndNothingChanges()
    {
        using var fixture = Fixture.Create(("a.txt", "A"), ("b.txt", "B"));
        var a = fixture.Documents.Open("a.txt").Value;

        var result = fixture.Operations.Move("a.txt", "b.txt");

        Assert.AreEqual(ErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.AreEqual(("A", "B"), (File.ReadAllText(fixture.Path("a.txt")), File.ReadAllText(fixture.Path("b.txt"))));
        Assert.AreSame(a, fixture.Documents.Find("a.txt"));
        Assert.AreEqual("a.txt", a.Id.Path.Value);
    }

    [TestMethod]
    public void Move_OverwriteOntoOpenDocument_RejectedAndNothingChanges()
    {
        using var fixture = Fixture.Create(("a.txt", "A"), ("b.txt", "B"));
        var a = fixture.Documents.Open("a.txt").Value;
        var b = fixture.Documents.Open("b.txt").Value;

        var result = fixture.Operations.Move("a.txt", "b.txt", overwrite: true);

        Assert.AreEqual(ErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.AreEqual(("A", "B"), (File.ReadAllText(fixture.Path("a.txt")), File.ReadAllText(fixture.Path("b.txt"))));
        Assert.AreSame(a, fixture.Documents.Find("a.txt"));
        Assert.AreSame(b, fixture.Documents.Find("b.txt"));
    }

    [TestMethod]
    public void Move_OverwriteClosedFile_ReplacesItAndMovesOpenSource()
    {
        using var fixture = Fixture.Create(("a.txt", "A"), ("b.txt", "B"));
        var a = fixture.Documents.Open("a.txt").Value;

        Assert.IsTrue(fixture.Operations.Move("a.txt", "b.txt", overwrite: true).IsSuccess);

        Assert.AreEqual("A", File.ReadAllText(fixture.Path("b.txt")));
        Assert.AreSame(a, fixture.Documents.Find("b.txt"));
    }

    [TestMethod]
    [DataRow("dir", "dir/inner/dir", DisplayName = "into own descendant")]
    [DataRow("dir", "../dir", DisplayName = "escape")]
    [DataRow("missing", "x", DisplayName = "missing source")]
    [DataRow("", "x", DisplayName = "root as source")]
    [DataRow("dir/f.txt", "f.txt/x", DisplayName = "under a file")]
    public void Move_InvalidRequests_FailWithoutChanges(string source, string destination)
    {
        using var fixture = Fixture.Create(("dir/f.txt", "f"), ("f.txt", "top"));

        Assert.IsFalse(fixture.Operations.Move(source, destination).IsSuccess);

        Assert.AreEqual("f", File.ReadAllText(fixture.Path("dir/f.txt")));
        Assert.AreEqual("top", File.ReadAllText(fixture.Path("f.txt")));
    }

    [TestMethod]
    public void Move_CaseOnlyRenameOnCaseInsensitiveVolume_RenamesAndUpdatesDisplayIdentity()
    {
        using var fixture = Fixture.Create(("readme.md", "r"));
        if (fixture.Root.Rules.Case != PathCaseSensitivity.Insensitive)
        {
            Assert.Inconclusive("Case-only rename semantics apply to case-insensitive volumes; this volume is case-sensitive.");
        }

        var open = fixture.Documents.Open("readme.md").Value;

        Assert.IsTrue(fixture.Operations.Move("readme.md", "README.md").IsSuccess);

        Assert.AreEqual("README.md", Path.GetFileName(Directory.GetFiles(fixture.Path(string.Empty)).Single()));
        Assert.AreEqual("README.md", open.Id.Path.Value);
        Assert.AreSame(open, fixture.Documents.Find("readme.md"), "Both spellings still denote the same file here.");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Move_Symlink_MovesTheLinkNotItsTarget()
    {
        using var fixture = Fixture.Create(("target.txt", "t"));
        File.CreateSymbolicLink(fixture.Path("link.txt"), "target.txt");
        var targetDoc = fixture.Documents.Open("target.txt").Value;

        var moved = fixture.Operations.Move("link.txt", "renamed-link.txt");

        Assert.IsTrue(moved.IsSuccess, moved.Error?.ToString());
        Assert.AreEqual(("renamed-link.txt", true, FileEntryKind.File, 0L), (moved.Value.Path.Value, moved.Value.IsLink, moved.Value.Kind, moved.Value.Length), "The result describes the link, not its target.");
        Assert.AreEqual("target.txt", new FileInfo(fixture.Path("renamed-link.txt")).LinkTarget);
        Assert.AreEqual("t", File.ReadAllText(fixture.Path("target.txt")));
        Assert.AreEqual("target.txt", targetDoc.Id.Path.Value);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [DataRow("missing.txt", false, DisplayName = "dangling link")]
    [DataRow("../outside.txt", false, DisplayName = "link to a file outside the workspace")]
    [DataRow("../outside-dir", true, DisplayName = "link to a directory outside the workspace")]
    [DataRow("sub", true, DisplayName = "link to a directory")]
    public void Move_LinkWhoseTargetCannotBeDescribed_SucceedsAndReturnsTheLinkEntry(string linkTarget, bool directory)
    {
        using var fixture = Fixture.Create(("sub/keep.txt", "k"));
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

        // Same directory, so a relative target keeps resolving to the same place after the move.
        var moved = fixture.Operations.Move("link", "moved");

        Assert.IsTrue(moved.IsSuccess, moved.Error?.ToString());
        Assert.AreEqual(("moved", true, directory ? FileEntryKind.Directory : FileEntryKind.File, 0L), (moved.Value.Path.Value, moved.Value.IsLink, moved.Value.Kind, moved.Value.Length));
        Assert.AreEqual(linkTarget, new FileInfo(fixture.Path("moved")).LinkTarget);
        Assert.IsNull(new FileInfo(fixture.Path("link")).LinkTarget, "The source link is gone.");
        Assert.AreEqual("outside", File.ReadAllText(fixture.Path("../outside.txt")));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;

        private Fixture(TempWorkspace temp, WorkspaceRoot root)
        {
            _temp = temp;
            Root = root;
            Documents = new DocumentRegistry(root);
            Operations = new FileOperations(root, Documents);
        }

        public WorkspaceRoot Root { get; }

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
