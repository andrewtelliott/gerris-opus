using Gerris.Bench;
using Gerris.TestKit;

namespace Gerris.Bench.Tests;

[TestClass]
public sealed class CompareTests
{
    [TestMethod]
    public void Run_IdenticalLaunchRuns_ExitsOk()
    {
        var (code, text) = RunCompare(Launch(), Launch());

        Assert.AreEqual(Compare.Ok, code, text);
        Assert.IsFalse(text.Contains("REGRESSION", StringComparison.Ordinal), text);
    }

    [TestMethod]
    public void Run_InjectedFirstFrameRegression_ExitsRegression()
    {
        var (code, text) = RunCompare(Launch(median: 500, p95: 520), Launch(median: 700, p95: 720));

        Assert.AreEqual(Compare.Regression, code, text);
        StringAssert.Contains(text, "samples.firstFrameMs.median");
        StringAssert.Contains(text, "REGRESSION");
    }

    [TestMethod]
    public void Run_InjectedFootprintRegression_ExitsRegression()
    {
        var (code, text) = RunCompare(Launch(footprint: 90), Launch(footprint: 110));

        Assert.AreEqual(Compare.Regression, code, text);
        StringAssert.Contains(text, "samples.footprintMiB.median");
    }

    [TestMethod]
    public void Run_FirstFrameImprovement_ExitsOkAndReportsImprovement()
    {
        var (code, text) = RunCompare(Launch(median: 500, p95: 520), Launch(median: 300, p95: 320));

        Assert.AreEqual(Compare.Ok, code, text);
        StringAssert.Contains(text, "improvement");
    }

    [TestMethod]
    public void Run_KeystrokeNoiseBelowAbsoluteFloor_ExitsOk()
    {
        // 0.01 ms to 0.4 ms is forty times slower relatively, but the 0.5 ms floor absorbs it.
        var (code, text) = RunCompare(Typing(median: 0.01, p95: 0.01), Typing(median: 0.4, p95: 0.4));

        Assert.AreEqual(Compare.Ok, code, text);
        Assert.IsFalse(text.Contains("REGRESSION", StringComparison.Ordinal), text);
    }

    [TestMethod]
    public void Run_KeystrokeRegressionAboveFloor_ExitsRegression()
    {
        var (code, text) = RunCompare(Typing(median: 2.0, p95: 3.0), Typing(median: 2.0, p95: 6.0));

        Assert.AreEqual(Compare.Regression, code, text);
        StringAssert.Contains(text, "samples.keystrokeMs.p95");
    }

    [TestMethod]
    public void Run_CandidateMissingMetric_ExitsRegression()
    {
        var candidate = Launch().Replace("\"p95\": 520", "\"p95x\": 520", StringComparison.Ordinal);

        var (code, text) = RunCompare(Launch(), candidate);

        Assert.AreEqual(Compare.Regression, code, text);
        StringAssert.Contains(text, "MISSING");
    }

    [TestMethod]
    public void Run_BudgetMissWithoutRegression_PrintsBudgetMissAndExitsOk()
    {
        // Both runs sit above the 1000 ms target, but the candidate is within tolerance of the baseline.
        var (code, text) = RunCompare(Launch(median: 1050, p95: 1080), Launch(median: 1060, p95: 1090));

        Assert.AreEqual(Compare.Ok, code, text);
        StringAssert.Contains(text, "BUDGET MISS samples.firstFrameMs.median");
    }

    [TestMethod]
    public void Run_DifferentCpu_ExitsNotComparable()
    {
        var (code, text) = RunCompare(Launch(), Launch(cpu: "Intel Core i9"));

        Assert.AreEqual(Compare.NotComparable, code, text);
        StringAssert.Contains(text, "not comparable");
        StringAssert.Contains(text, "machine.cpu");
    }

    [TestMethod]
    public void Run_DifferentRuntime_ExitsNotComparable()
    {
        var (code, text) = RunCompare(Launch(), Launch(runtime: ".NET 9"));

        Assert.AreEqual(Compare.NotComparable, code, text);
        StringAssert.Contains(text, "machine.runtime");
    }

    [TestMethod]
    public void Run_DebugBuildCandidate_ExitsNotComparable()
    {
        var (code, text) = RunCompare(Launch(), Launch(configuration: "Debug"));

        Assert.AreEqual(Compare.NotComparable, code, text);
        StringAssert.Contains(text, "machine.configuration");
    }

    [TestMethod]
    public void Run_DifferentScenario_ExitsNotComparable()
    {
        var (code, text) = RunCompare(Launch(), Launch(scenario: "other"));

        Assert.AreEqual(Compare.NotComparable, code, text);
        StringAssert.Contains(text, "scenario");
    }

    [TestMethod]
    public void Run_InvalidBaselineRun_ExitsNotComparable()
    {
        var (code, text) = RunCompare(Launch(verdict: "invalid"), Launch());

        Assert.AreEqual(Compare.NotComparable, code, text);
        StringAssert.Contains(text, "invalid");
    }

    [TestMethod]
    public void Run_InvalidCandidateRun_ExitsNotComparable()
    {
        var (code, text) = RunCompare(Launch(), Launch(verdict: "invalid"));

        Assert.AreEqual(Compare.NotComparable, code, text);
        StringAssert.Contains(text, "invalid");
    }

    [TestMethod]
    public void Run_UnparseableDocument_ExitsNotComparable()
    {
        using var workspace = TempWorkspace.Create();
        var baseline = workspace.WriteText("baseline.json", Launch());
        var candidate = workspace.WriteText("candidate.json", "{ not json");
        var writer = new StringWriter();

        var code = Compare.Run(baseline, candidate, writer);

        Assert.AreEqual(Compare.NotComparable, code, writer.ToString());
        StringAssert.Contains(writer.ToString(), "cannot read");
    }

    private static (int Code, string Text) RunCompare(string baseline, string candidate)
    {
        using var workspace = TempWorkspace.Create();
        var baselinePath = workspace.WriteText("baseline.json", baseline);
        var candidatePath = workspace.WriteText("candidate.json", candidate);
        var writer = new StringWriter();
        var code = Compare.Run(baselinePath, candidatePath, writer);
        return (code, writer.ToString());
    }

    private static string Launch(
        double median = 500, double p95 = 520, double footprint = 90,
        string verdict = "pass", string cpu = "Apple M3 Max", string runtime = ".NET 10", string configuration = "Release", string scenario = "cold-start") =>
        $$"""
        {
          "scenario": "{{scenario}}", "command": "launch", "verdict": "{{verdict}}",
          "target": { "firstFrameMs": 1000, "footprintMiB": 100 },
          "samples": {
            "firstFrameMs": { "count": 20, "median": {{median}}, "p95": {{p95}} },
            "footprintMiB": { "count": 20, "median": {{footprint}}, "p95": {{footprint}} },
            "rssMiB": { "count": 20, "median": 80, "p95": 85 },
            "treeFootprintMiB": { "count": 20, "median": 95, "p95": 100 }
          },
          "machine": { "os": "macOS", "arch": "Arm64", "cores": 14, "cpu": "{{cpu}}", "memoryBytes": 38654705664, "runtime": "{{runtime}}", "rid": "osx-arm64", "configuration": "{{configuration}}" }
        }
        """;

    private static string Typing(double median, double p95) =>
        $$"""
        {
          "scenario": "typing", "command": "typing", "verdict": "pass",
          "target": { "keystrokeP95Ms": 8 },
          "samples": { "keystrokeMs": { "count": 600, "median": {{median}}, "p95": {{p95}} } },
          "machine": { "os": "macOS", "arch": "Arm64", "cores": 14, "cpu": "Apple M3 Max", "memoryBytes": 38654705664, "runtime": ".NET 10", "rid": "osx-arm64", "configuration": "Release" }
        }
        """;
}
