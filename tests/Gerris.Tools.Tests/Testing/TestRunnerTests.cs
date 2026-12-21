using System.Runtime.Versioning;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using Gerris.Tools.Testing;

namespace Gerris.Tools.Tests.Testing;

/// <summary>
/// G-218 and G-219: MSTest tests are listed by name and run through <see cref="ExecutionService"/>; filters select
/// exactly the named test; results are read back from a TRX in a temporary directory. The fixture project is built
/// once for the class and every run uses <c>--no-build</c>.
/// </summary>
[TestClass]
public sealed class TestRunnerTests
{
    private const string Manifest = "Fixture.Tests.csproj";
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

    private const string Source = """
        [TestClass]
        public sealed class SampleTests
        {
            [TestMethod]
            public void Passes_Simple()
            {
                var sum = 1 + 1;
                Assert.AreEqual(2, sum);
            }

            [TestMethod]
            public void Fails_Simple()
            {
                var actual = 2;
                Assert.AreEqual(1, actual);
            }

            [TestMethod]
            [DataRow(1, 2, 3)]
            [DataRow(2, 2, 5)]
            public void Adds_DataDriven(int a, int b, int sum) => Assert.AreEqual(sum, a + b);
        }
        """;

    private static TempWorkspace? _workspace;
    private static TestRunnerProfile? _profile;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext context)
    {
        _workspace = TempWorkspace.Create();
        _workspace.WriteText(Manifest, Project);
        _workspace.WriteText("SampleTests.cs", Source);
        _profile = new TestRunnerProfile("mstest:" + Manifest, TestRunnerKind.MSTest, Manifest, "dotnet", ["test", Manifest], null);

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
    public async Task DiscoverAsync_MSTestFixture_ListsEveryNamedTest()
    {
        using var service = NewService(_workspace!);

        var names = (await TestRunner.DiscoverAsync(service, _profile!, noBuild: true, Limit)).Value;

        CollectionAssert.AreEquivalent(
            new[] { "Passes_Simple", "Fails_Simple", "Adds_DataDriven (1,2,3)", "Adds_DataDriven (2,2,5)" },
            names.ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task DiscoverAsync_NpmProfile_ReturnsUnsupportedAndStartsNothing()
    {
        using var service = NewService(_workspace!);
        var npm = new TestRunnerProfile("npm:package.json", TestRunnerKind.Npm, "package.json", "npm", ["test"], null);

        var result = await TestRunner.DiscoverAsync(service, npm, noBuild: true, Limit);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error?.Code);
        Assert.AreEqual(0, service.List().Count);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_RunAll_ReportsPassingAndFailingTestsFromTrx()
    {
        var snapshot = await RunAsync(filter: null);

        Assert.AreEqual(TestRunStatus.Failed, snapshot.Status);
        Assert.IsFalse(snapshot.Partial, "A finished run reports its TRX, not console lines.");
        Assert.AreEqual((2, 2, 0), (snapshot.Passed, snapshot.Failed, snapshot.Skipped));
        var cases = snapshot.Cases;
        Assert.AreEqual(4, cases.Count);
        CollectionAssert.AreEquivalent(
            new[] { "Passes_Simple", "Adds_DataDriven (1,2,3)" },
            cases.Where(c => c.Outcome == TestOutcome.Passed).Select(c => c.Name).ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "Fails_Simple", "Adds_DataDriven (2,2,5)" },
            cases.Where(c => c.Outcome == TestOutcome.Failed).Select(c => c.Name).ToArray());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_FilterOnOneTest_ExecutesOnlyThatTest()
    {
        var snapshot = await RunAsync(filter: "Fails_Simple");

        Assert.AreEqual(TestRunStatus.Failed, snapshot.Status);
        var only = snapshot.Cases.Single();
        Assert.AreEqual("Fails_Simple", only.Name);
        Assert.AreEqual(TestOutcome.Failed, only.Outcome);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_FilterOnDataRowWithParenthesesAndComma_ExecutesOnlyThatRow()
    {
        var snapshot = await RunAsync(filter: "Adds_DataDriven (2,2,5)");

        Assert.AreEqual(TestRunStatus.Failed, snapshot.Status);
        var only = snapshot.Cases.Single();
        Assert.AreEqual("Adds_DataDriven (2,2,5)", only.Name);
        Assert.AreEqual(TestOutcome.Failed, only.Outcome);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_FilterOnPassingTest_ReportsCompleted()
    {
        var snapshot = await RunAsync(filter: "Passes_Simple");

        Assert.AreEqual(TestRunStatus.Completed, snapshot.Status);
        Assert.AreEqual((1, 0), (snapshot.Passed, snapshot.Failed));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_FilterMatchingNoTest_ReportsNoMatchNotCompleted()
    {
        var snapshot = await RunAsync(filter: "Missing_Test");

        Assert.AreEqual(TestRunStatus.NoMatch, snapshot.Status);
        Assert.AreEqual(0, snapshot.Cases.Count);
        Assert.IsNull(snapshot.Error);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task DiscoverAsync_FakeRunnerBlocksPastTimeout_ReturnsTimeoutAndStopsProcess()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var profile = FakeDotnet(workspace, "exec sleep 60");

        var result = await TestRunner.DiscoverAsync(service, profile, noBuild: true, TimeSpan.FromMilliseconds(300));

        Assert.AreEqual(ErrorCodes.Timeout, result.Error?.Code);
        var operation = service.List().Single();
        await operation.Completion.WaitAsync(Limit);
        Assert.AreEqual(ExecutionState.Cancelled, operation.Snapshot().State);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task DiscoverAsync_CancelledWhileRunnerBlocks_ReturnsCancelledAndStopsProcess()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var started = Path.Combine(workspace.Root, "started.txt");
        var profile = FakeDotnet(workspace, $"touch '{started}'\nexec sleep 60");
        using var cancellation = new CancellationTokenSource();

        var discovery = TestRunner.DiscoverAsync(service, profile, noBuild: true, Limit, cancellation.Token);
        await FileSignal.WaitForAsync(started, Limit);
        cancellation.Cancel();
        var result = await discovery;

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error?.Code);
        var operation = service.List().Single();
        Assert.AreEqual(ExecutionState.Cancelled, operation.Snapshot().State);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    public async Task DiscoverAsync_RunsWithEnglishCliLanguagePinned()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var seen = Path.Combine(workspace.Root, "env.txt");
        var profile = FakeDotnet(workspace, $"printf '%s %s' \"$DOTNET_CLI_UI_LANGUAGE\" \"$VSLANG\" > '{seen}'");

        await TestRunner.DiscoverAsync(service, profile, noBuild: true, Limit);

        Assert.AreEqual("en 1033", File.ReadAllText(seen));
    }

    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    private static TestRunnerProfile FakeDotnet(TempWorkspace workspace, string body)
    {
        var script = Path.Combine(workspace.Root, "fake-dotnet.sh");
        File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new TestRunnerProfile("mstest:fake", TestRunnerKind.MSTest, "Fake.csproj", script, ["test"], workspace.Root);
    }

    [TestMethod]
    public void StartRun_FilterOnNpmProfile_ReturnsUnsupportedAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var npm = new TestRunnerProfile("npm:package.json", TestRunnerKind.Npm, "package.json", "npm", ["test"], null);

        var result = TestRunner.StartRun(service, npm, workspace.Root, "Some test", noBuild: false);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error?.Code);
        Assert.AreEqual(0, service.List().Count);
    }

    [TestMethod]
    public void ParseListedTests_NoHeader_ReturnsProviderFailure()
    {
        var result = TestRunner.ParseListedTests("Build succeeded.\nA (1)\n");

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error?.Code);
    }

    [TestMethod]
    public void ParseListedTests_MoreNamesThanLimit_ReturnsLimitExceeded()
    {
        var builder = new System.Text.StringBuilder("The following Tests are available:\n");
        for (var i = 0; i <= TestRunner.MaxListedTests; i++)
        {
            builder.Append("    T").Append(i).Append('\n');
        }

        var result = TestRunner.ParseListedTests(builder.ToString());

        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error?.Code);
    }

    [TestMethod]
    public void ParseListedTests_IndentedNamesWithSpaces_AreTrimmedAndKeptWhole()
    {
        var names = TestRunner.ParseListedTests("Header noise\nThe following Tests are available:\n    Adds (1, 2)\n\n    Plain\r\n").Value;

        CollectionAssert.AreEqual(new[] { "Adds (1, 2)", "Plain" }, names.ToArray());
    }

    [TestMethod]
    public void EscapeFilterValue_OperatorsAndBackslash_AreEscaped()
    {
        Assert.AreEqual(@"a\(b\)\&c\|d\=e\!f\~g\\h", TestRunner.EscapeFilterValue(@"a(b)&c|d=e!f~g\h"));
    }

    private static async Task<TestRunSnapshot> RunAsync(string? filter)
    {
        using var results = TempWorkspace.Create();
        using var service = NewService(_workspace!);

        var run = TestRunner.StartRun(service, _profile!, results.Root, filter, noBuild: true).Value;
        await run.Execution.Completion.WaitAsync(Limit);
        return run.Snapshot();
    }

    private static ExecutionService NewService(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.Root).Value, _ => true, dotnetExecutable: RepoPaths.DotnetHost);
}
