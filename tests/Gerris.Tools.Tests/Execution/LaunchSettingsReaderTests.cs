using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.TestKit;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-207: launch profiles are read from Properties/launchSettings.json; unsupported kinds are listed, never dropped.</summary>
[TestClass]
public sealed class LaunchSettingsReaderTests
{
    private const string ProjectFile = "src/App/App.csproj";

    [TestMethod]
    public void Load_ProjectProfileBesideProjectWithBomCommentsAndTrailingCommas_ResolvesArgumentsEnvironmentAndUrls()
    {
        using var workspace = TempWorkspace.Create();
        var text = "\uFEFF" + """
            {
              // comments are allowed
              "profiles": {
                "Web": {
                  "commandName": "Project",
                  "commandLineArgs": "--port 5000 \"two words\"",
                  "applicationUrl": "http://localhost:5000; https://localhost:5001",
                  "environmentVariables": { "ASPNETCORE_ENVIRONMENT": "Development", },
                  "launchBrowser": true,
                },
              },
              "iisSettings": { "windowsAuthentication": false },
            }
            """;
        workspace.WriteText("src/App/Properties/launchSettings.json", text);

        var result = LaunchSettingsReader.Load(OpenRoot(workspace), ProjectPath(workspace, ProjectFile));

        Assert.IsTrue(result.IsValid);
        Assert.AreEqual(0, result.Unsupported.Count);
        var profile = result.Profiles.Single();
        Assert.AreEqual("Web", profile.Name);
        CollectionAssert.AreEqual(new[] { "--port", "5000", "two words" }, profile.Arguments.ToArray());
        Assert.AreEqual("Development", profile.Environment["ASPNETCORE_ENVIRONMENT"]);
        CollectionAssert.AreEqual(new[] { "http://localhost:5000", "https://localhost:5001" }, profile.ApplicationUrls.ToArray());
    }

    [TestMethod]
    public void Load_NonProjectProfiles_ReturnedAsUnsupportedAndNotLaunchable()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText(
            "src/App/Properties/launchSettings.json",
            """
            {"profiles": {
              "IIS": {"commandName": "IISExpress"},
              "Docker": {"commandName": "Docker"},
              "Exe": {"commandName": "Executable", "executablePath": "app"},
              "Run": {"commandName": "Project"}
            }}
            """);

        var result = LaunchSettingsReader.Load(OpenRoot(workspace), ProjectPath(workspace, ProjectFile));

        Assert.IsTrue(result.IsValid);
        CollectionAssert.AreEqual(new[] { "Run" }, result.Profiles.Select(profile => profile.Name).ToArray());
        CollectionAssert.AreEqual(
            new[] { "IIS:IISExpress", "Docker:Docker", "Exe:Executable" },
            result.Unsupported.Select(profile => $"{profile.Name}:{profile.CommandName}").ToArray());
    }

    [TestMethod]
    public void Load_NoLaunchSettingsFile_ReturnsNoProfilesAndNoDiagnostics()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText(ProjectFile, "<Project />");

        var result = LaunchSettingsReader.Load(OpenRoot(workspace), ProjectPath(workspace, ProjectFile));

        Assert.IsTrue(result.IsValid);
        Assert.AreEqual(0, result.Profiles.Count);
        Assert.AreEqual(0, result.Unsupported.Count);
    }

    [TestMethod]
    public void Load_FileOverLimit_ReturnsTooLargeDiagnostic()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteBytes("src/App/Properties/launchSettings.json", new byte[LaunchSettingsReader.MaxFileBytes + 1]);

        var result = LaunchSettingsReader.Load(OpenRoot(workspace), ProjectPath(workspace, ProjectFile));

        Assert.AreEqual(ExecutionDiagnosticCodes.TooLarge, result.Diagnostics.Single().Code);
        Assert.AreEqual(0, result.Profiles.Count);
    }

    [TestMethod]
    public void Read_UnterminatedQuote_OmitsProfileAndReportsDiagnostic()
    {
        var result = LaunchSettingsReader.Read(Encoding.UTF8.GetBytes(
            """{"profiles": {"Bad": {"commandName": "Project", "commandLineArgs": "\"open"}, "Good": {"commandName": "Project"}}}"""));

        Assert.IsFalse(result.IsValid);
        CollectionAssert.AreEqual(new[] { "Good" }, result.Profiles.Select(profile => profile.Name).ToArray());
        Assert.AreEqual(LaunchSettingsDiagnosticCodes.UnterminatedQuote, result.Diagnostics.Single().Code);
    }

    [TestMethod]
    public void Read_ApplicationUrlNotHttp_ReportsInvalidUrl()
    {
        var result = LaunchSettingsReader.Read(Encoding.UTF8.GetBytes(
            """{"profiles": {"Web": {"commandName": "Project", "applicationUrl": "ftp://localhost"}}}"""));

        Assert.AreEqual(LaunchSettingsDiagnosticCodes.InvalidUrl, result.Diagnostics.Single().Code);
        Assert.AreEqual(0, result.Profiles.Count);
    }

    [TestMethod]
    public void Read_ProfileWithoutCommandName_ReportsMissingProperty()
    {
        var result = LaunchSettingsReader.Read(Encoding.UTF8.GetBytes("""{"profiles": {"Web": {"commandLineArgs": "x"}}}"""));

        Assert.AreEqual(ExecutionDiagnosticCodes.MissingProperty, result.Diagnostics.Single().Code);
    }

    [TestMethod]
    public void Read_InvalidJson_ReturnsInvalidJsonDiagnostic()
    {
        var result = LaunchSettingsReader.Read(Encoding.UTF8.GetBytes("{ nope"));

        Assert.AreEqual(ExecutionDiagnosticCodes.InvalidJson, result.Diagnostics.Single().Code);
        Assert.AreEqual(0, result.Profiles.Count);
    }

    private static WorkspaceRoot OpenRoot(TempWorkspace workspace) => WorkspaceRoot.Open(workspace.Root).Value;

    private static WorkspacePath ProjectPath(TempWorkspace workspace, string relative)
    {
        var root = OpenRoot(workspace);
        Assert.IsTrue(WorkspacePath.TryParse(relative, root.Rules, out var path, out _));
        return path;
    }
}
