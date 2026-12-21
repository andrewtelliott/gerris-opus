using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.TestKit;
using Gerris.Tools.Execution;

namespace Gerris.Architecture.Tests.Races;

/// <summary>G-292: trust revoked while a start is in flight. The decision a start makes is final for that start; later starts see the revoke.</summary>
[TestClass]
public sealed class TrustRaceTests
{
    [TestMethod]
    public void Revoke_WhileStartIsInFlight_InFlightStartKeepsItsDecisionAndLaterStartsAreDenied()
    {
        using var temp = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.Root, watch: false).Value;
        var store = new WorkspaceTrustStore(stores.PathOf("trust.json"));
        Assert.IsTrue(store.Grant(workspace.Root).IsSuccess);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var execution = new ExecutionService(workspace.Root, root =>
        {
            var trusted = store.IsTrusted(root);
            entered.Set();
            Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(30)), "the test did not release the in-flight start");
            return trusted;
        });

        var inFlight = Task.Run(() => execution.StartDeclared("not-declared"));
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(30)), "the start never evaluated trust");

        var revoke = store.Revoke(workspace.Root);
        Assert.IsTrue(revoke.IsSuccess, $"revoke failed: {revoke}");
        release.Set();

        var decided = inFlight.Result;
        Assert.AreEqual(ErrorCodes.NotFound, decided.Error?.Code, "the start that saw trust should reach command lookup, not be denied mid-way");
        var later = execution.StartDeclared("not-declared");
        Assert.AreEqual(ErrorCodes.PermissionDenied, later.Error?.Code, "a start after the revoke must be denied");
    }
}
