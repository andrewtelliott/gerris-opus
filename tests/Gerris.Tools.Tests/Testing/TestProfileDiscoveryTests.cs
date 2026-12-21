using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;
using Gerris.Tools.Testing;

namespace Gerris.Tools.Tests.Testing;

/// <summary>G-217: configured MSTest, npm and Python runner profiles are detected without starting them.</summary>
[TestClass]
public sealed class TestProfileDiscoveryTests
{
    private const string MSTestProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <PackageReference Include="MSTest" Version="3.8.0" />
          </ItemGroup>
        </Project>
        """;

    private const string XunitProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <PackageReference Include="xunit" Version="2.9.0" />
          </ItemGroup>
        </Project>
        """;

    [TestMethod]
    public void Discover_MSTestProject_ReturnsDotnetTestProfileForThatProject()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("src/App.Tests/App.Tests.csproj", MSTestProject);

        var profile = Assert.ContainsSingle(Discover(temp).Profiles);

        Assert.AreEqual(TestRunnerKind.MSTest, profile.Runner);
        Assert.AreEqual("mstest:src/App.Tests/App.Tests.csproj", profile.Id);
        Assert.AreEqual("dotnet", profile.Executable);
        CollectionAssert.AreEqual(new[] { "test", "src/App.Tests/App.Tests.csproj" }, profile.Arguments.ToArray());
        Assert.IsNull(profile.WorkingDirectory);
    }

    [TestMethod]
    public void Discover_ProjectWithoutMSTest_ReturnsNoProfile()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("src/App/App.csproj", XunitProject);

        Assert.IsEmpty(Discover(temp).Profiles);
    }

    [TestMethod]
    public void Discover_PackageWithTestScript_ReturnsNpmProfileRunFromPackageDirectory()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("web/package.json", """{ "scripts": { "build": "tsc", "test": "vitest run" } }""");

        var profile = Assert.ContainsSingle(Discover(temp).Profiles);

        Assert.AreEqual(TestRunnerKind.Npm, profile.Runner);
        Assert.AreEqual("npm:web/package.json", profile.Id);
        Assert.AreEqual("npm", profile.Executable);
        CollectionAssert.AreEqual(new[] { "test" }, profile.Arguments.ToArray());
        Assert.AreEqual("web", profile.WorkingDirectory);
    }

    [TestMethod]
    public void Discover_PackageWithoutTestScript_ReturnsNoProfile()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("web/package.json", """{ "scripts": { "build": "tsc" } }""");
        temp.WriteText("api/package.json", """{ "scripts": { "test": "   " } }""");

        Assert.IsEmpty(Discover(temp).Profiles);
    }

    [TestMethod]
    public void Discover_MalformedPackageJson_ReportsProblemAndKeepsOtherProfiles()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("broken/package.json", "{ not json");
        temp.WriteText("web/package.json", """{ "scripts": { "test": "jest" } }""");

        var result = Discover(temp);

        Assert.AreEqual("npm:web/package.json", Assert.ContainsSingle(result.Profiles).Id);
        var problem = Assert.ContainsSingle(result.Problems);
        Assert.AreEqual("broken/package.json", problem.Path);
    }

    [TestMethod]
    public void Discover_PytestIni_ReturnsPytestProfileAtRoot()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("pytest.ini", "[pytest]\ntestpaths = tests\n");

        var profile = Assert.ContainsSingle(Discover(temp).Profiles);

        Assert.AreEqual(TestRunnerKind.Pytest, profile.Runner);
        Assert.AreEqual("pytest:pytest.ini", profile.Id);
        Assert.AreEqual("python", profile.Executable);
        CollectionAssert.AreEqual(new[] { "-m", "pytest" }, profile.Arguments.ToArray());
        Assert.IsNull(profile.WorkingDirectory);
    }

    [TestMethod]
    public void Discover_PyprojectWithPytestTable_ReturnsProfileInItsDirectory()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("svc/pyproject.toml", "[project]\nname = \"svc\"\n\n[tool.pytest.ini_options]\naddopts = \"-q\"\n");

        var profile = Assert.ContainsSingle(Discover(temp).Profiles);

        Assert.AreEqual("pytest:svc/pyproject.toml", profile.Id);
        Assert.AreEqual("svc", profile.WorkingDirectory);
    }

    [TestMethod]
    public void Discover_PyprojectBesidePytestIni_ReturnsOnlyPytestIniProfile()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("pytest.ini", "[pytest]\n");
        temp.WriteText("pyproject.toml", "[tool.pytest.ini_options]\n");

        var profile = Assert.ContainsSingle(Discover(temp).Profiles);

        Assert.AreEqual("pytest:pytest.ini", profile.Id);
    }

    [TestMethod]
    public void Discover_PyprojectWithoutPytestTable_ReturnsNoProfile()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("pyproject.toml", "[project]\nname = \"svc\"\n");

        Assert.IsEmpty(Discover(temp).Profiles);
    }

    [TestMethod]
    public void Discover_RunnersInExcludedFolders_AreIgnored()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("node_modules/dep/package.json", """{ "scripts": { "test": "x" } }""");
        temp.WriteText("bin/Debug/Tests.csproj", MSTestProject);

        Assert.IsEmpty(Discover(temp).Profiles);
    }

    [TestMethod]
    public void Discover_OversizedManifest_ReportsProblemWithoutReadingIt()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("big/package.json", new string(' ', TestProfileDiscovery.MaxManifestBytes + 1));

        var result = Discover(temp);

        Assert.IsEmpty(result.Profiles);
        Assert.AreEqual("big/package.json", Assert.ContainsSingle(result.Problems).Path);
    }

    [TestMethod]
    public void Discover_CancelledToken_ReturnsCancelled()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("pytest.ini", "[pytest]\n");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = DiscoverResult(temp, cancellation.Token);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error?.Code);
    }

    [TestMethod]
    public void Select_KnownId_ReturnsThatProfile()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("pytest.ini", "[pytest]\n");
        var profiles = Discover(temp).Profiles;

        var selected = TestProfileDiscovery.Select(profiles, "pytest:pytest.ini").Value;

        Assert.AreEqual(profiles[0], selected);
    }

    [TestMethod]
    public void Select_UnknownOrEmptyId_ReturnsTypedError()
    {
        using var temp = TempWorkspace.Create();
        var profiles = Discover(temp).Profiles;

        Assert.AreEqual(ErrorCodes.NotFound, TestProfileDiscovery.Select(profiles, "npm:missing/package.json").Error?.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, TestProfileDiscovery.Select(profiles, " ").Error?.Code);
    }

    private static TestProfileDiscoveryResult Discover(TempWorkspace temp, CancellationToken cancellationToken = default)
    {
        var result = DiscoverResult(temp, cancellationToken);
        return result.Value;
    }

    private static OperationResult<TestProfileDiscoveryResult> DiscoverResult(TempWorkspace temp, CancellationToken cancellationToken)
    {
        var root = WorkspaceRoot.Open(temp.Root).Value;
        return TestProfileDiscovery.Discover(root, IgnoreRules.Default(root.Rules), cancellationToken);
    }
}
