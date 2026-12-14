using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Search;

/// <summary>G-066: workspace replacement as a staged transaction with an explicit save policy.</summary>
[TestClass]
public sealed class WorkspaceReplaceTests
{
    [TestMethod]
    public void Stage_PreviewListsEveryMatchingFile_AndChangesNothing()
    {
        using var fixture = Fixture.Create(("src/a.cs", "var x = 1;\n"), ("src/b.cs", "var y = 2; var z = 3;\n"), ("README.md", "no match"), ("node_modules/pkg/x.js", "var excluded;"));
        var a = fixture.Workspace.Documents.Open("src/a.cs").Value;

        using var replacement = Stage(fixture, new SearchQuery("var", MatchCase: true), "let");

        CollectionAssert.AreEqual(new[] { "src/a.cs", "src/b.cs" }, replacement.Files.Select(f => f.Id.Path.Value).ToArray());
        Assert.AreEqual(3, replacement.TotalReplacements);
        Assert.AreEqual("var x = 1;\n", replacement.Files[0].Original.GetText());
        Assert.AreEqual("let y = 2; let z = 3;\n", replacement.Files[1].Proposed.GetText());
        CollectionAssert.AreEqual(new[] { 0, 11 }, replacement.Files[1].Items.Select(i => i.Range.Start).ToArray());
        Assert.AreEqual(("var x = 1;\n", 1L, false), (a.Document.Snapshot.GetText(), a.Document.Version.Value, a.Document.IsDirty));
        Assert.AreEqual("var y = 2; var z = 3;\n", File.ReadAllText(fixture.Path("src/b.cs")));
    }

    [TestMethod]
    public void Commit_FileEditedAfterStaging_RejectsEveryFile_RollbackClosesStagingOnlyDocuments()
    {
        using var fixture = Fixture.Create(("a.txt", "old a"), ("b.txt", "old b"));
        var a = fixture.Workspace.Documents.Open("a.txt").Value;
        var replacement = Stage(fixture, new SearchQuery("old"), "new");
        Assert.IsNotNull(fixture.Workspace.Documents.Find("b.txt"), "Staging opens the files it needs.");
        a.Document.ApplyEdits(a.Document.Version, [TextEdit.Insert(0, "user: ")]);

        var result = replacement.Commit(WorkspaceSavePolicy.SaveChanged);

        Assert.AreEqual(ErrorCodes.StaleVersion, result.Error!.Code);
        Assert.AreEqual("a.txt", result.Error.Details!["document"]);
        Assert.AreEqual("user: old a", a.Document.Snapshot.GetText());
        Assert.AreEqual("old b", fixture.Workspace.Documents.Find("b.txt")!.Document.Snapshot.GetText());
        Assert.AreEqual(("old a", "old b"), (File.ReadAllText(fixture.Path("a.txt")), File.ReadAllText(fixture.Path("b.txt"))));

        replacement.Rollback();

        Assert.IsNull(fixture.Workspace.Documents.Find("b.txt"), "Opened only for staging, so closed on rollback.");
        Assert.AreSame(a, fixture.Workspace.Documents.Find("a.txt"));
    }

    [TestMethod]
    public void Commit_LeaveUnsaved_AppliesInMemoryAsOneUndoStepPerFile_AndWritesNothing()
    {
        using var fixture = Fixture.Create(("a.txt", "foo foo"), ("b.txt", "foo"));
        using var replacement = Stage(fixture, new SearchQuery("foo"), "bar");

        var result = replacement.Commit(WorkspaceSavePolicy.LeaveUnsaved);

        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        Assert.HasCount(2, result.Value.Changes);
        Assert.IsEmpty(result.Value.Saves);
        var a = fixture.Workspace.Documents.Find("a.txt")!.Document;
        var b = fixture.Workspace.Documents.Find("b.txt")!.Document;
        Assert.AreEqual(("bar bar", "bar"), (a.Snapshot.GetText(), b.Snapshot.GetText()));
        Assert.IsTrue(a.IsDirty && b.IsDirty, "Unsaved replacements stay open and dirty.");
        Assert.AreEqual(("foo foo", "foo"), (File.ReadAllText(fixture.Path("a.txt")), File.ReadAllText(fixture.Path("b.txt"))));
        a.Undo();
        Assert.AreEqual("foo foo", a.Snapshot.GetText());
        Assert.IsFalse(a.CanUndo);
        Assert.AreEqual("bar", b.Snapshot.GetText(), "Undo is per document.");
    }

    [TestMethod]
    public void Commit_EmptyReplacementOverBackToBackMatches_IsUndoableInOneStepPerFile()
    {
        using var fixture = Fixture.Create(("a.txt", "x--y--"), ("b.txt", "---"));
        using var replacement = Stage(fixture, new SearchQuery("-"), string.Empty);
        Assert.IsTrue(replacement.Commit(WorkspaceSavePolicy.LeaveUnsaved).IsSuccess);
        var a = fixture.Workspace.Documents.Find("a.txt")!.Document;
        var b = fixture.Workspace.Documents.Find("b.txt")!.Document;
        Assert.AreEqual(("xy", string.Empty), (a.Snapshot.GetText(), b.Snapshot.GetText()));

        Assert.IsTrue(a.Undo().IsSuccess);
        Assert.IsTrue(b.Undo().IsSuccess);

        Assert.AreEqual(("x--y--", "---"), (a.Snapshot.GetText(), b.Snapshot.GetText()));
        Assert.IsFalse(a.IsDirty || b.IsDirty, "Undone back to the text on disk.");
    }

    [TestMethod]
    [DataRow(WorkspaceSavePolicy.LeaveUnsaved)]
    [DataRow(WorkspaceSavePolicy.SaveChanged)]
    public void Commit_DocumentClosedAfterStaging_FailsWithInvalidStateAndChangesNothing(WorkspaceSavePolicy policy)
    {
        using var fixture = Fixture.Create(("a.txt", "foo a"), ("b.txt", "foo b"));
        var a = fixture.Workspace.Documents.Open("a.txt").Value;
        var replacement = Stage(fixture, new SearchQuery("foo"), "bar");
        var b = fixture.Workspace.Documents.Find("b.txt")!;
        Assert.IsTrue(fixture.Workspace.Documents.Close(b.Id).IsSuccess, "Another client closes a staged (clean) document.");

        var result = replacement.Commit(policy);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual(("closed", "b.txt"), (result.Error.Details!["reason"], result.Error.Details["document"]));
        Assert.AreEqual(("foo a", 1L, false), (a.Document.Snapshot.GetText(), a.Document.Version.Value, a.Document.IsDirty));
        Assert.AreEqual("foo b", b.Document.Snapshot.GetText());
        Assert.AreEqual(("foo a", "foo b"), (File.ReadAllText(fixture.Path("a.txt")), File.ReadAllText(fixture.Path("b.txt"))));

        replacement.Rollback();
        Assert.AreSame(a, fixture.Workspace.Documents.Find("a.txt"));
        Assert.IsNull(fixture.Workspace.Documents.Find("b.txt"));
    }

    [TestMethod]
    public void Commit_TrimTrailingWhitespaceRegex_KeepsCrLfAndCrFilesByteExact()
    {
        using var fixture = Fixture.Create(("crlf.txt", "a  \r\nb\t\r\n\r\nc\r\n"), ("cr.txt", "x \ry"), ("clean.txt", "no trailing\r\nspace"));
        using var replacement = Stage(fixture, new SearchQuery(@"\s+$", IsRegex: true), string.Empty);
        CollectionAssert.AreEquivalent(new[] { "crlf.txt", "cr.txt" }, replacement.Files.Select(f => f.Id.Path.Value).ToArray(), "A bare line terminator is not trailing whitespace.");

        var result = replacement.Commit(WorkspaceSavePolicy.SaveChanged);

        Assert.IsTrue(result.IsSuccess && result.Value.Saves.All(s => s.Saved), result.Error?.ToString());
        Assert.AreEqual("a\r\nb\r\n\r\nc\r\n", File.ReadAllText(fixture.Path("crlf.txt")));
        Assert.AreEqual("x\ry", File.ReadAllText(fixture.Path("cr.txt")));
        Assert.AreEqual("no trailing\r\nspace", File.ReadAllText(fixture.Path("clean.txt")));
    }

    [TestMethod]
    public void Commit_SaveChanged_WritesEveryFile_AndClosesDocumentsOpenedOnlyForTheReplacement()
    {
        using var fixture = Fixture.Create(("a.txt", "foo"), ("b.txt", "foo foo"));
        var a = fixture.Workspace.Documents.Open("a.txt").Value;
        using var replacement = Stage(fixture, new SearchQuery("foo"), "bar");

        var result = replacement.Commit(WorkspaceSavePolicy.SaveChanged);

        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        Assert.IsTrue(result.Value.Saves.All(s => s.Saved));
        Assert.AreEqual(("bar", "bar bar"), (File.ReadAllText(fixture.Path("a.txt")), File.ReadAllText(fixture.Path("b.txt"))));
        Assert.AreSame(a, fixture.Workspace.Documents.Find("a.txt"), "Documents the user had open stay open.");
        Assert.IsFalse(a.Document.IsDirty);
        Assert.IsNull(fixture.Workspace.Documents.Find("b.txt"));
    }

    [TestMethod]
    public void Commit_SaveChanged_FileModifiedOnDiskAfterStaging_ReportsConflictAndKeepsReplacedText()
    {
        using var fixture = Fixture.Create(("a.txt", "foo"), ("b.txt", "foo"));
        using var replacement = Stage(fixture, new SearchQuery("foo"), "bar");
        File.WriteAllText(fixture.Path("b.txt"), "foo plus external edit");
        File.SetLastWriteTimeUtc(fixture.Path("b.txt"), DateTime.UtcNow.AddSeconds(5));

        var result = replacement.Commit(WorkspaceSavePolicy.SaveChanged);

        Assert.IsTrue(result.IsSuccess, "The in-memory commit is atomic; saving is per file.");
        Assert.AreEqual("a.txt:saved; b.txt:conflict", string.Join("; ", result.Value.Saves.Select(s => $"{s.Id}:{(s.Saved ? "saved" : s.Error!.Code)}")));
        Assert.AreEqual("bar", File.ReadAllText(fixture.Path("a.txt")));
        Assert.AreEqual("foo plus external edit", File.ReadAllText(fixture.Path("b.txt")));
        var b = fixture.Workspace.Documents.Find("b.txt");
        Assert.IsNotNull(b, "A document whose save failed stays open: it holds the only copy of the replaced text.");
        Assert.AreEqual(("bar", true), (b.Document.Snapshot.GetText(), b.Document.IsDirty));
    }

    [TestMethod]
    public void Stage_InvalidPatternOrNoMatches_LeavesNothingOpen()
    {
        using var fixture = Fixture.Create(("a.txt", "abc"));

        Assert.AreEqual(ErrorCodes.InvalidArgument, WorkspaceReplacement.Stage(fixture.Workspace, new SearchQuery("(", IsRegex: true), "x").Error!.Code);
        using var none = Stage(fixture, new SearchQuery("zzz"), "x");

        Assert.IsEmpty(none.Files);
        Assert.IsTrue(none.Commit(WorkspaceSavePolicy.SaveChanged).IsSuccess);
        Assert.IsEmpty(fixture.Workspace.Documents.OpenDocuments);
    }

    [TestMethod]
    public void Stage_MoreFilesThanLimit_FailsAndClosesWhatItOpened()
    {
        using var fixture = Fixture.Create(("a.txt", "x"), ("b.txt", "x"), ("c.txt", "x"));

        var result = WorkspaceReplacement.Stage(fixture.Workspace, new SearchQuery("x"), "y", maxFiles: 2);

        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
        Assert.IsEmpty(fixture.Workspace.Documents.OpenDocuments);
        Assert.AreEqual("x", File.ReadAllText(fixture.Path("a.txt")));
    }

    private static WorkspaceReplacement Stage(Fixture fixture, SearchQuery query, string replacement)
    {
        var staged = WorkspaceReplacement.Stage(fixture.Workspace, query, replacement);
        Assert.IsTrue(staged.IsSuccess, staged.Error?.ToString());
        return staged.Value;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;

        private Fixture(TempWorkspace temp, Workspace workspace)
        {
            _temp = temp;
            Workspace = workspace;
        }

        public Workspace Workspace { get; }

        public static Fixture Create(params (string Path, string Text)[] files)
        {
            var temp = TempWorkspace.Create();
            temp.CreateDirectory("proj");
            foreach (var (path, text) in files)
            {
                temp.WriteText("proj/" + path, text);
            }

            return new Fixture(temp, new WorkspaceService().Open(temp.PathOf("proj"), watch: false).Value);
        }

        public string Path(string relative) => _temp.PathOf("proj/" + relative);

        public void Dispose() => _temp.Dispose();
    }
}
