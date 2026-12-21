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
        var (state, cases) = await RunAsync(filter: null);

        Assert.AreEqual(ExecutionState.Failed, state);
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
        var (state, cases) = await RunAsync(filter: "Fails_Simple");

        Assert.AreEqual(ExecutionState.Failed, state);
        var only = cases.Single();
        Assert.AreEqual("Fails_Simple", only.Name);
        Assert.AreEqual(TestOutcome.Failed, only.Outcome);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartRun_FilterOnDataRowWithParenthesesAndComma_ExecutesOnlyThatRow()
    {
        var (state, cases) = await RunAsync(filter: "Adds_DataDriven (2,2,5)");

        Assert.AreEqual(ExecutionState.Failed, state);
        var only = cases.Single();
        Assert.AreEqual("Adds_DataDriven (2,2,5)", only.Name);
        Assert.AreEqual(TestOutcome.Failed, only.Outcome);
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

    private static async Task<(ExecutionState State, IReadOnlyList<TestCaseResult> Cases)> RunAsync(string? filter)
    {
        using var results = TempWorkspace.Create();
        using var service = NewService(_workspace!);

        var operation = TestRunner.StartRun(service, _profile!, results.Root, filter, noBuild: true).Value;
        await operation.Completion.WaitAsync(Limit);

        var cases = TestResultReader.ReadFile(Path.Combine(results.Root, TestRunner.TrxFileName), TestResultFormat.Trx).Value;
        return (operation.Snapshot().State, cases);
    }

    private static ExecutionService NewService(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.Root).Value, _ => true, dotnetExecutable: RepoPaths.DotnetHost);
}
