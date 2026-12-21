using System.Diagnostics;
using Gerris.Core.Paths;
using Gerris.Tools.Tests.Execution;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using Gerris.Tools.Testing;

namespace Gerris.Tools.Tests.Testing;

/// <summary>
/// Live results of a real MSTest run. While the run is going, the per-test lines of its console output are reported as
/// partial cases. The fixture runs its methods in parallel, so the passing test completes while the other one blocks.
/// Cancelling the run keeps the test that passed, does not report the blocked test, and ends the blocked test's process.
/// </summary>
[TestClass]
public sealed class TestRunPartialResultsTests
{
    private const string Manifest = "Fixture.Tests.csproj";
    private const string Signal = "blocked.txt";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="MSTest" Version="4.5.3" />
            <Using Include="Microsoft.VisualStudio.TestTools.UnitTesting" />
          </ItemGroup>
        </Project>
        """;

    /// <summary>
    /// The fixture source. The signal path is absolute because the test host runs from the build output directory,
    /// not from the workspace root.
    /// </summary>
    private static string Source(string signalPath) => $$"""
        [assembly: Parallelize(Workers = 2, Scope = ExecutionScope.MethodLevel)]

        [TestClass]
        public sealed class BlockingTests
        {
            [TestMethod]
            public void A_Passes() => Assert.AreEqual(2, 1 + 1);

            [TestMethod]
            public void B_Blocks()
            {
                // Publish the PID with a rename so the test never reads a half-written file.
                var temp = "{{signalPath}}.tmp";
                File.WriteAllText(temp, Environment.ProcessId.ToString());
                File.Move(temp, "{{signalPath}}");
                Thread.Sleep(Timeout.Infinite);
            }

            [TestMethod]
            [Ignore("Fixture: a skipped case.")]
            public void C_Skipped()
            {
            }
        }
        """;

    private static TempWorkspace? _workspace;
    private static TestRunnerProfile? _profile;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext context)
    {
        _workspace = TempWorkspace.Create();
        _workspace.WriteText(Manifest, Project);
        _workspace.WriteText("BlockingTests.cs", Source(Path.Combine(_workspace.Root, Signal)));
        _profile = new TestRunnerProfile("mstest:" + Manifest, TestRunnerKind.MSTest, Manifest, "dotnet", ["test", Manifest], _workspace.Root);

        using var service = NewService(_workspace);
        var build = service.Start(new ExecutionCommand
        {
            Id = "build",
            Kind = ExecutionCommandKind.Build,
            Executable = "dotnet",
            Arguments = ["build", Manifest, "-nologo", "-v", "quiet"],
        }).Value;
        await build.Completion.WaitAsync(Limit);
        var snapshot = build.Snapshot();
        Assert.AreEqual(ExecutionState.Succeeded, snapshot.State, $"Fixture build failed: {snapshot.Output.Text}");
    }

    [ClassCleanup]
    public static void ClassCleanup() => _workspace?.Dispose();

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_CancelledWhileTestBlocks_KeepsPassedResultAndEndsBlockedProcess()
    {
        using var results = TempWorkspace.Create();
        using var service = NewService(_workspace!);
        var run = TestRunner.StartRun(service, _profile!, results.Root, filter: null, noBuild: true).Value;
        var signal = Path.Combine(_workspace!.Root, Signal);

        await FileSignal.WaitForAsync(signal, Limit);
        await ExecutionWait.UntilAsync(run.Execution, _ => run.Snapshot().Cases.Any(c => c.Name == "A_Passes"));
        var pid = int.Parse(File.ReadAllText(signal));

        var stop = service.Stop(run.Execution.Id);
        Assert.IsTrue(stop.IsSuccess, stop.Error?.Message);
        await run.Execution.Completion.WaitAsync(Limit);

        var snapshot = run.Snapshot();
        Assert.AreEqual(TestRunStatus.Cancelled, snapshot.Status);
        Assert.IsTrue(snapshot.Partial, "A cancelled run reports console lines, not a TRX.");
        Assert.AreEqual(1, snapshot.Passed);
        Assert.AreEqual("A_Passes", snapshot.Cases.Single(c => c.Outcome == TestOutcome.Passed).Name);
        Assert.IsFalse(snapshot.Cases.Any(c => c.Name == "B_Blocks"), "A test that never finished must not be reported.");
        await AssertProcessEndedAsync(pid);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_RunAll_ReportsSkippedCaseFromConsoleAsSkipped()
    {
        using var results = TempWorkspace.Create();
        using var service = NewService(_workspace!);
        var run = TestRunner.StartRun(service, _profile!, results.Root, filter: "C_Skipped", noBuild: true).Value;
        await run.Execution.Completion.WaitAsync(Limit);

        var snapshot = run.Snapshot();
        Assert.IsFalse(snapshot.Partial);
        Assert.AreEqual(1, snapshot.Skipped);
    }

    /// <summary>Passes when the process has exited or was never there; fails when it is still running after <see cref="Limit"/>.</summary>
    private static async Task AssertProcessEndedAsync(int pid)
    {
        using var bounded = new CancellationTokenSource(Limit);
        try
        {
            using var process = Process.GetProcessById(pid);
            await process.WaitForExitAsync(bounded.Token);
            return;
        }
        catch (ArgumentException)
        {
            return;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.Fail($"Process {pid} was still running after the run was cancelled.");
    }

    private static ExecutionService NewService(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.Root).Value, _ => true, dotnetExecutable: RepoPaths.DotnetHost);
}
