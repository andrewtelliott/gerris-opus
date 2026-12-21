using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Mcp.Tests;

/// <summary>G-271/G-272: operation ids are owned by the session that started them and the registry is bounded.</summary>
[TestClass]
public sealed class McpOwnedRunsTests
{
    private sealed class FakeRun
    {
        public bool Finished { get; set; }
    }

    [TestMethod]
    public void Find_IdFromAnotherSession_ReturnsNotFound()
    {
        var runs = new McpOwnedRuns<FakeRun>(run => run.Finished);
        var owner = SessionOf(out var engine, out var temp);
        using (engine)
        using (temp)
        {
            var other = SessionOf(out var otherEngine, out var otherTemp);
            using (otherEngine)
            using (otherTemp)
            {
                var id = runs.Add(owner, new FakeRun()).Value;

                var found = runs.Find(other, id);

                Assert.IsFalse(found.IsSuccess);
                Assert.AreEqual(ErrorCodes.NotFound, found.Error!.Code);
            }
        }
    }

    [TestMethod]
    public void Remove_OwnedId_ThenFindReturnsNotFound()
    {
        var runs = new McpOwnedRuns<FakeRun>(run => run.Finished);
        var owner = SessionOf(out var engine, out var temp);
        using (engine)
        using (temp)
        {
            var run = new FakeRun();
            var id = runs.Add(owner, run).Value;

            Assert.IsTrue(runs.Remove(owner, id).IsSuccess);

            Assert.AreEqual(ErrorCodes.NotFound, runs.Find(owner, id).Error!.Code);
        }
    }

    [TestMethod]
    public void Add_RegistryFullOfRunningOperations_ReturnsLimitExceeded()
    {
        var runs = new McpOwnedRuns<FakeRun>(run => run.Finished);
        var owner = SessionOf(out var engine, out var temp);
        using (engine)
        using (temp)
        {
            for (var i = 0; i < McpOwnedRuns<FakeRun>.MaxRuns; i++)
            {
                Assert.IsTrue(runs.Add(owner, new FakeRun()).IsSuccess);
            }

            var rejected = runs.Add(owner, new FakeRun());

            Assert.AreEqual(ErrorCodes.LimitExceeded, rejected.Error!.Code);
        }
    }

    [TestMethod]
    public void Add_RegistryFullWithAFinishedRun_EvictsTheOldestFinishedRun()
    {
        var runs = new McpOwnedRuns<FakeRun>(run => run.Finished);
        var owner = SessionOf(out var engine, out var temp);
        using (engine)
        using (temp)
        {
            var oldest = new FakeRun { Finished = true };
            var oldestId = runs.Add(owner, oldest).Value;
            for (var i = 1; i < McpOwnedRuns<FakeRun>.MaxRuns; i++)
            {
                runs.Add(owner, new FakeRun());
            }

            Assert.IsTrue(runs.Add(owner, new FakeRun()).IsSuccess);

            Assert.AreEqual(ErrorCodes.NotFound, runs.Find(owner, oldestId).Error!.Code);
        }
    }

    private static McpSession SessionOf(out GerrisEngine engine, out TempWorkspace temp)
    {
        temp = TempWorkspace.Create();
        engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        return new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
    }
}
