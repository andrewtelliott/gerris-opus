using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-047: multi-document staging is invisible until commit; previews show exactly the proposed text.</summary>
[TestClass]
public sealed class TransactionStagingTests
{
    [TestMethod]
    public void Stage_TwoDocuments_LeavesDocumentsUntouchedAndPreviewShowsProposedText()
    {
        using var fixture = Fixture.Create(("a.cs", "class A { int x; }"), ("b.cs", "class B { A a; }"));
        var a = fixture.Registry.Open("a.cs").Value;
        var b = fixture.Registry.Open("b.cs").Value;
        var events = 0;
        a.Document.Changed += _ => events++;
        b.Document.Changed += _ => events++;
        using var transaction = new EditTransaction(fixture.Registry);

        Assert.IsTrue(transaction.Stage("a.cs", a.Document.Version, [TextEdit.Replace(6, 1, "Alpha")]).IsSuccess);
        Assert.IsTrue(transaction.Stage("b.cs", b.Document.Version, [TextEdit.Replace(10, 1, "Alpha"), TextEdit.Insert(16, " // renamed")]).IsSuccess);

        Assert.AreEqual("class A { int x; }", a.Document.Snapshot.GetText());
        Assert.AreEqual("class B { A a; }", b.Document.Snapshot.GetText());
        Assert.AreEqual((1L, 1L), (a.Document.Version.Value, b.Document.Version.Value));
        Assert.IsFalse(a.Document.IsDirty || b.Document.IsDirty);
        Assert.AreEqual(0, events);

        var preview = transaction.Preview();
        Assert.HasCount(2, preview);
        Assert.AreEqual(("a.cs", "class A { int x; }", "class Alpha { int x; }"), (preview[0].Id.Path.Value, preview[0].Original.GetText(), preview[0].Proposed.GetText()));
        Assert.AreEqual(("b.cs", "class B { Alpha a; } // renamed"), (preview[1].Id.Path.Value, preview[1].Proposed.GetText()));
        CollectionAssert.AreEqual(new[] { 10, 16 }, preview[1].Edits.Select(e => e.Range.Start).ToArray());
    }

    [TestMethod]
    public void Stage_SameDocumentTwice_MergesIntoOnePreviewAndRejectsOverlapKeepingEarlierStage()
    {
        using var fixture = Fixture.Create(("a.txt", "one two three"));
        var a = fixture.Registry.Open("a.txt").Value;
        using var transaction = new EditTransaction(fixture.Registry);

        transaction.Stage("a.txt", a.Document.Version, [TextEdit.Replace(0, 3, "1")]);
        transaction.Stage("a.txt", a.Document.Version, [TextEdit.Replace(8, 5, "3")]);
        var overlap = transaction.Stage("a.txt", a.Document.Version, [TextEdit.Replace(1, 4, "x")]);

        Assert.AreEqual(ErrorCodes.InvalidArgument, overlap.Error!.Code);
        Assert.AreEqual("1 two 3", transaction.Preview().Single().Proposed.GetText());
    }

    [TestMethod]
    public void Stage_StaleVersionOrInvalidRange_IsRejectedAndNothingIsStaged()
    {
        using var fixture = Fixture.Create(("a.txt", "abc"));
        var a = fixture.Registry.Open("a.txt").Value;
        var staleVersion = a.Document.Version;
        a.Document.ApplyEdits(staleVersion, [TextEdit.Insert(0, "!")]);
        using var transaction = new EditTransaction(fixture.Registry);

        var stale = transaction.Stage("a.txt", staleVersion, [TextEdit.Insert(0, "x")]);
        var outOfRange = transaction.Stage("a.txt", a.Document.Version, [TextEdit.Delete(2, 10)]);

        Assert.AreEqual(ErrorCodes.StaleVersion, stale.Error!.Code);
        Assert.AreEqual("a.txt", stale.Error.Details!["document"]);
        Assert.AreEqual(ErrorCodes.InvalidArgument, outOfRange.Error!.Code);
        Assert.IsEmpty(transaction.Preview());
        Assert.AreEqual(0, a.Document.RetainedSnapshots, "Rejected stages must not leak snapshot leases.");
    }

    [TestMethod]
    public void Preview_AfterDocumentEditedPostStaging_StillShowsStagedBaseNotLiveText()
    {
        using var fixture = Fixture.Create(("a.txt", "base"));
        var a = fixture.Registry.Open("a.txt").Value;
        using var transaction = new EditTransaction(fixture.Registry);
        transaction.Stage("a.txt", a.Document.Version, [TextEdit.Insert(4, "+staged")]);

        a.Document.ApplyEdits(a.Document.Version, [TextEdit.Insert(0, "live ")]);

        var preview = transaction.Preview().Single();
        Assert.AreEqual("base", preview.Original.GetText());
        Assert.AreEqual("base+staged", preview.Proposed.GetText());
        Assert.AreEqual(1, preview.BaseVersion.Value);
    }

    [TestMethod]
    public void Stage_UnopenedFile_OpensItForPreviewAndRollbackClosesItAgain()
    {
        using var fixture = Fixture.Create(("closed.txt", "on disk"), ("open.txt", "x"));
        var alreadyOpen = fixture.Registry.Open("open.txt").Value;
        var transaction = new EditTransaction(fixture.Registry);

        transaction.Stage("closed.txt", DocumentVersion.Initial, [TextEdit.Insert(0, "> ")]);
        transaction.Stage("open.txt", alreadyOpen.Document.Version, [TextEdit.Insert(1, "y")]);
        Assert.AreEqual("> on disk", transaction.Preview()[0].Proposed.GetText());
        Assert.IsNotNull(fixture.Registry.Find("closed.txt"));

        transaction.Rollback();

        Assert.IsNull(fixture.Registry.Find("closed.txt"), "Opened only for staging, so closed on rollback.");
        Assert.AreSame(alreadyOpen, fixture.Registry.Find("open.txt"), "Documents the user had open stay open.");
        Assert.AreEqual("on disk", File.ReadAllText(fixture.Workspace.PathOf("proj/closed.txt")));
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(TempWorkspace workspace, DocumentRegistry registry)
        {
            Workspace = workspace;
            Registry = registry;
        }

        public TempWorkspace Workspace { get; }

        public DocumentRegistry Registry { get; }

        public static Fixture Create(params (string Path, string Text)[] files)
        {
            var workspace = TempWorkspace.Create();
            foreach (var (path, text) in files)
            {
                workspace.WriteText("proj/" + path, text);
            }

            return new Fixture(workspace, new DocumentRegistry(WorkspaceRoot.Open(workspace.PathOf("proj")).Value));
        }

        public void Dispose() => Workspace.Dispose();
    }
}
