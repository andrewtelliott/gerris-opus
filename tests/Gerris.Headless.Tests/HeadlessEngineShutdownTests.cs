using System.Globalization;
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
            + executable + ", \"args\": [\"pid\", \"sleep-forever\"] } ] }");

        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Trust!.Grant(engine.Workspaces.Open(project).Value.Root);
        var started = engine.Execution!.StartDeclared("app");
        Assert.IsTrue(started.IsSuccess);

        var child = AwaitPidOutput(started.Value);
        engine.Dispose();

        Assert.IsFalse(HeadlessStdioTests.IsAlive(child));
    }

    /// <summary>The run prints its own pid first; reads it from the retained output (bounded wait).</summary>
    private static int AwaitPidOutput(Gerris.Tools.Execution.ExecutionOperation operation)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            foreach (var entry in operation.Snapshot().Output.Entries)
            {
                if (int.TryParse(entry.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                {
                    return pid;
                }
            }

            Thread.Sleep(TimeSpan.FromMilliseconds(20));
        }

        throw new TimeoutException("The started process never printed its pid.");
    }
}
