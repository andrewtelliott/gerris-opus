using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests.Races;

/// <summary>
/// G-292: races between edits, transactions, search, close and dispose through the engine. Each race runs a bounded
/// number of rounds from a fixed seed; a failing assertion names the seed and round so it can be replayed.
/// </summary>
[TestClass]
public sealed class EditAndCloseRaceTests
{
    private const int Seed = 292;
    private const int Rounds = 50;

    [TestMethod]
    public void ApplyEdits_SameVersionFromUiAndMcpRacing_ExactlyOneSucceeds()
    {
        using var temp = TempWorkspace.Create();
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
        var random = new Random(Seed);

        for (var round = 0; round < Rounds; round++)
        {
            var path = $"same{round}.txt";
            temp.WriteText(path, "base");
            var document = workspace.Documents.Open(path).Value.Document;
            var expected = document.Version;
            var uiOffset = random.Next(0, 5);
            var mcpOffset = random.Next(0, 5);
            var results = new OperationResult<DocumentChange>[2];
            using var gate = new Barrier(2);

            var ui = Task.Run(() =>
            {
                gate.SignalAndWait();
                results[0] = document.ApplyEdits(expected, [TextEdit.Insert(uiOffset, "ui")]);
            });
            var mcp = Task.Run(() =>
            {
                gate.SignalAndWait();
                results[1] = document.ApplyEdits(expected, [TextEdit.Insert(mcpOffset, "mcp")]);
            });
            Task.WaitAll(ui, mcp);

            var succeeded = results.Count(r => r.IsSuccess);
            Assert.AreEqual(1, succeeded, $"seed={Seed} round={round}: both callers with the same version were accepted or both refused");
            var loser = results.Single(r => !r.IsSuccess);
            Assert.AreEqual(ErrorCodes.StaleVersion, loser.Error!.Code, $"seed={Seed} round={round}");
        }
    }

    [TestMethod]
    public void Close_WhileTransactionCommits_NeverLeavesAPartialCommit()
    {
        using var temp = TempWorkspace.Create();
        using var engine = HeadlessHost.CreateEngine();

        for (var round = 0; round < Rounds; round++)
        {
            var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
            temp.WriteText($"tx{round}a.txt", "alpha");
            temp.WriteText($"tx{round}b.txt", "beta");
            var a = workspace.Documents.Open($"tx{round}a.txt").Value.Document;
            var b = workspace.Documents.Open($"tx{round}b.txt").Value.Document;
            using var transaction = new EditTransaction(workspace.Documents);
            Assert.IsTrue(transaction.Stage($"tx{round}a.txt", a.Version, [TextEdit.Insert(0, "1")]).IsSuccess, $"seed={Seed} round={round}");
            Assert.IsTrue(transaction.Stage($"tx{round}b.txt", b.Version, [TextEdit.Insert(0, "2")]).IsSuccess, $"seed={Seed} round={round}");
            using var gate = new Barrier(2);
            OperationResult<IReadOnlyList<DocumentChange>>? commit = null;
            OperationResult<Gerris.Core.Results.Unit>? close = null;

            var committer = Task.Run(() =>
            {
                gate.SignalAndWait();
                commit = transaction.Commit();
            });
            var closer = Task.Run(() =>
            {
                gate.SignalAndWait();
                close = engine.Workspaces.Close(DirtyClosePolicy.Discard);
            });
            Task.WaitAll(committer, closer);

            Assert.IsNotNull(commit, $"seed={Seed} round={round}");
            Assert.IsNotNull(close, $"seed={Seed} round={round}");
            Assert.IsTrue(close!.Value.IsSuccess, $"seed={Seed} round={round}: close failed: {close.Value}");
            Assert.IsNull(engine.Workspaces.Current, $"seed={Seed} round={round}");
            Assert.IsTrue(workspace.IsClosed, $"seed={Seed} round={round}");
            Assert.AreEqual("alpha", File.ReadAllText(temp.PathOf($"tx{round}a.txt")), $"seed={Seed} round={round}: a write reached disk");
            Assert.AreEqual("beta", File.ReadAllText(temp.PathOf($"tx{round}b.txt")), $"seed={Seed} round={round}: a write reached disk");
        }
    }

    [TestMethod]
    public void Dispose_WhileSearchIsRunning_SearchCallsEndWithoutThrowing()
    {
        using var temp = TempWorkspace.Create();
        for (var i = 0; i < 20; i++)
        {
            temp.WriteText($"search{i}.txt", "needle in a haystack");
        }

        var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
        var search = workspace.Search;
        using var firstPage = new ManualResetEventSlim(false);
        var searching = Task.Run(() =>
        {
            for (var round = 0; round < Rounds; round++)
            {
                var result = search.SearchPage(new SearchQuery("needle"), maxFiles: 50, cursor: null);
                firstPage.Set();
                if (!result.IsSuccess && result.Error!.Code == ErrorCodes.InvalidState)
                {
                    return round;
                }
            }

            return Rounds;
        });
        Assert.IsTrue(firstPage.Wait(TimeSpan.FromSeconds(30)), $"seed={Seed}: search never produced a result");

        engine.Dispose();

        Assert.IsTrue(searching.Wait(TimeSpan.FromSeconds(30)), $"seed={Seed}: search did not finish after dispose");
        Assert.IsNull(engine.Workspaces.Current, $"seed={Seed}");
    }

    [TestMethod]
    public void Close_CalledConcurrently_ExactlyOneCloseTakesEffectAndNoneThrow()
    {
        using var temp = TempWorkspace.Create();
        for (var round = 0; round < Rounds; round++)
        {
            using var engine = HeadlessHost.CreateEngine();
            engine.Workspaces.Open(temp.Root, watch: false);
            using var gate = new Barrier(3);
            var results = new OperationResult<Gerris.Core.Results.Unit>[2];
            var first = Task.Run(() =>
            {
                gate.SignalAndWait();
                results[0] = engine.Workspaces.Close(DirtyClosePolicy.Discard);
            });
            var second = Task.Run(() =>
            {
                gate.SignalAndWait();
                results[1] = engine.Workspaces.Close(DirtyClosePolicy.Discard);
            });
            gate.SignalAndWait();
            Task.WaitAll(first, second);

            Assert.IsNull(engine.Workspaces.Current, $"seed={Seed} round={round}");
            Assert.IsTrue(results.All(r => r.IsSuccess || r.Error!.Code == ErrorCodes.InvalidState), $"seed={Seed} round={round}: {results[0]} / {results[1]}");
        }
    }

    [TestMethod]
    public void Dispose_CalledConcurrently_RunsTheShutdownOnce()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("doc.txt", "text");
        for (var round = 0; round < Rounds; round++)
        {
            var engine = HeadlessHost.CreateEngine();
            var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
            using var gate = new Barrier(3);
            var disposers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                gate.SignalAndWait();
                engine.Dispose();
            })).ToArray();
            gate.SignalAndWait();
            Task.WaitAll(disposers);

            Assert.IsTrue(workspace.IsClosed, $"seed={Seed} round={round}");
            Assert.IsNull(engine.Workspaces.Current, $"seed={Seed} round={round}");
        }
    }
}
