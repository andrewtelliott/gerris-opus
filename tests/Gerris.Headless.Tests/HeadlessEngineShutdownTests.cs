using System.Diagnostics;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Headless.Tests;

/// <summary>G-284: disposing the engine stops every process the engine started for the open workspace.</summary>
[TestClass]
public sealed class HeadlessEngineShutdownTests
{
    [TestMethod]
    public void Dispose_RunningDeclaredProcess_StopsItsProcessTree()
    {
        using var temp = TempWorkspace.Create();
        var project = temp.CreateDirectory("proj");
        var executable = System.Text.Json.JsonSerializer.Serialize(FakeProcess.ExecutablePath);
        temp.WriteText(
            "proj/.gerris/execution.json",
            "{ \"version\": 1, \"commands\": [ { \"id\": \"app\", \"kind\": \"run\", \"description\": \"app\", \"executable\": "
            + executable + ", \"args\": [\"sleep-forever\"] } ] }");

        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var before = HeadlessStdioTests.ChildProcessIds(Environment.ProcessId);
        engine.Trust!.Grant(engine.Workspaces.Open(project).Value.Root);
        var started = engine.Execution!.StartDeclared("app");
        Assert.IsTrue(started.IsSuccess);

        var child = AwaitNewChild(before);
        engine.Dispose();

        Assert.IsFalse(HeadlessStdioTests.IsAlive(child));
    }

    private static int AwaitNewChild(IReadOnlyList<int> before)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var added = HeadlessStdioTests.ChildProcessIds(Environment.ProcessId).Except(before).ToArray();
            if (added.Length > 0)
            {
                return added[0];
            }

            Thread.Sleep(TimeSpan.FromMilliseconds(20));
        }

        throw new TimeoutException("The started process never appeared as a child.");
    }
}
