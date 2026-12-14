using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-048: all-or-nothing in-memory commit across documents; rollback discards the stage; no disk writes.</summary>
[TestClass]
public sealed class TransactionCommitTests
{
    [TestMethod]
    public void Commit_AllCurrent_AppliesEveryDocumentAsOneVersionEachWithoutWritingFiles()
    {
        using var fixture = Fixture.Create(("a.txt", "alpha"), ("b.txt", "beta"));
        var a = fixture.Registry.Open("a.txt").Value;
        var b = fixture.Registry.Open("b.txt").Value;
        var transaction = new EditTransaction(fixture.Registry);
        transaction.Stage("a.txt", a.Document.Version, [TextEdit.Insert(5, "!")]);
        transaction.Stage("b.txt", b.Document.Version, [TextEdit.Replace(0, 1, "B"), TextEdit.Insert(4, "?")]);
        var proposed = transaction.Preview().Select(p => p.Proposed.GetText()).ToArray();

        var result = transaction.Commit();

        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        CollectionAssert.AreEqual(proposed, new[] { a.Document.Snapshot.GetText(), b.Document.Snapshot.GetText() });
        Assert.AreEqual((2L, 2L), (a.Document.Version.Value, b.Document.Version.Value));
        Assert.IsTrue(a.Document.IsDirty && b.Document.IsDirty);
        Assert.AreEqual("alpha", File.ReadAllText(fixture.Workspace.PathOf("proj/a.txt")), "Commit is in memory only; saving is separate.");
        Assert.AreEqual(0, a.Document.RetainedSnapshots + b.Document.RetainedSnapshots);
        Assert.AreEqual(ErrorCodes.InvalidState, transaction.Commit().Error!.Code);

        b.Document.Undo();
        Assert.AreEqual("beta", b.Document.Snapshot.GetText(), "Each document gets its own undo step.");
        Assert.AreEqual("alpha!", a.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Commit_StaleVersionInOneDocument_RejectsAllAndNamesTheDocument()
    {
        using var fixture = Fixture.Create(("a.txt", "alpha"), ("b.txt", "beta"), ("c.txt", "gamma"));
        var docs = new[] { "a.txt", "b.txt", "c.txt" }.Select(p => fixture.Registry.Open(p).Value).ToArray();
        using var transaction = new EditTransaction(fixture.Registry);
        foreach (var open in docs)
        {
            transaction.Stage(open.Id.Path.Value, open.Document.Version, [TextEdit.Insert(0, "[tx]")]);
        }

        docs[2].Document.ApplyEdits(docs[2].Document.Version, [TextEdit.Insert(5, " (live)")]);

        var result = transaction.Commit();

        Assert.AreEqual(ErrorCodes.StaleVersion, result.Error!.Code);
        Assert.AreEqual("c.txt", result.Error.Details!["document"]);
        Assert.AreEqual("alpha", docs[0].Document.Snapshot.GetText());
        Assert.AreEqual("beta", docs[1].Document.Snapshot.GetText());
        Assert.AreEqual("gamma (live)", docs[2].Document.Snapshot.GetText());
        Assert.AreEqual((1L, 1L, 2L), (docs[0].Document.Version.Value, docs[1].Document.Version.Value, docs[2].Document.Version.Value));
        Assert.HasCount(3, transaction.Preview(), "The stage is kept for inspection after a failed commit.");
    }

    [TestMethod]
    public void Commit_DocumentClosedAfterStaging_FailsWithInvalidStateAndChangesNoOtherDocument()
    {
        using var fixture = Fixture.Create(("a.txt", "alpha"), ("b.txt", "beta"), ("c.txt", "gamma"));
        var docs = new[] { "a.txt", "b.txt", "c.txt" }.Select(p => fixture.Registry.Open(p).Value).ToArray();
        using var transaction = new EditTransaction(fixture.Registry);
        foreach (var open in docs)
        {
            transaction.Stage(open.Id.Path.Value, open.Document.Version, [TextEdit.Insert(0, "[tx]")]);
        }

        Assert.IsTrue(fixture.Registry.Close(docs[1].Id).IsSuccess);

        var result = transaction.Commit();

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual(("closed", "b.txt"), (result.Error.Details!["reason"], result.Error.Details["document"]));
        CollectionAssert.AreEqual(new[] { "alpha", "beta", "gamma" }, docs.Select(d => d.Document.Snapshot.GetText()).ToArray());
        Assert.IsTrue(docs.All(d => d.Document.Version.Value == 1 && !d.Document.IsDirty));
    }

    [TestMethod]
    public void Rollback_DiscardsStageReleasesLeasesAndBlocksCommit()
    {
        using var fixture = Fixture.Create(("a.txt", "alpha"));
        var a = fixture.Registry.Open("a.txt").Value;
        var transaction = new EditTransaction(fixture.Registry);
        transaction.Stage("a.txt", a.Document.Version, [TextEdit.Insert(0, "x")]);
        Assert.AreEqual(1, a.Document.RetainedSnapshots);

        transaction.Rollback();
        transaction.Rollback();

        Assert.IsEmpty(transaction.Preview());
        Assert.AreEqual(ErrorCodes.InvalidState, transaction.Commit().Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidState, transaction.Stage("a.txt", a.Document.Version, []).Error!.Code);
        Assert.AreEqual("alpha", a.Document.Snapshot.GetText());
        Assert.AreEqual(0, a.Document.RetainedSnapshots);
    }

    [TestMethod]
    public void Commit_RacingLiveEdits_IsAlwaysAllOrNothing()
    {
        using var fixture = Fixture.Create(("a.txt", string.Empty), ("b.txt", string.Empty));
        var a = fixture.Registry.Open("a.txt").Value;
        var b = fixture.Registry.Open("b.txt").Value;
        var committed = 0;
        for (var round = 0; round < 300; round++)
        {
            using var transaction = new EditTransaction(fixture.Registry);
            transaction.Stage("a.txt", a.Document.Version, [TextEdit.Insert(0, "T")]);
            transaction.Stage("b.txt", b.Document.Version, [TextEdit.Insert(0, "T")]);
            var aBefore = a.Document.Snapshot.GetText();
            var bBefore = b.Document.Snapshot.GetText();
            OperationResult<IReadOnlyList<DocumentChange>> outcome = default;

            Parallel.Invoke(
                () => outcome = transaction.Commit(),
                () => b.Document.ApplyEdits(b.Document.Version, [TextEdit.Insert(b.Document.Snapshot.Length, "L")]));

            var aApplied = a.Document.Snapshot.GetText() == "T" + aBefore;
            var bApplied = b.Document.Snapshot.GetText().StartsWith("T" + bBefore, StringComparison.Ordinal);
            Assert.AreEqual(outcome.IsSuccess, aApplied, $"round {round}: a");
            Assert.AreEqual(outcome.IsSuccess, bApplied, $"round {round}: b");
            committed += outcome.IsSuccess ? 1 : 0;
        }

        Assert.IsGreaterThan(0, committed, "Some commits must win the race.");
    }

    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public void Commit_TwoTransactionsStagedInOppositeOrder_NeitherDeadlocksAndExactlyOneWins()
    {
        using var fixture = Fixture.Create(("a.txt", "a"), ("b.txt", "b"));
        var a = fixture.Registry.Open("a.txt").Value;
        var b = fixture.Registry.Open("b.txt").Value;
        for (var round = 0; round < 200; round++)
        {
            using var first = new EditTransaction(fixture.Registry);
            using var second = new EditTransaction(fixture.Registry);
            first.Stage("a.txt", a.Document.Version, [TextEdit.Insert(0, "1")]);
            first.Stage("b.txt", b.Document.Version, [TextEdit.Insert(0, "1")]);
            second.Stage("b.txt", b.Document.Version, [TextEdit.Insert(0, "2")]);
            second.Stage("a.txt", a.Document.Version, [TextEdit.Insert(0, "2")]);
            var results = new OperationResult<IReadOnlyList<DocumentChange>>[2];

            Parallel.Invoke(() => results[0] = first.Commit(), () => results[1] = second.Commit());

            Assert.AreEqual(1, results.Count(r => r.IsSuccess), $"round {round}");
            Assert.AreEqual(a.Document.Snapshot.GetText()[0], b.Document.Snapshot.GetText()[0], "Both documents carry the same winner.");
        }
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
