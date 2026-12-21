using System.Runtime.Versioning;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-212: the fixed dependency actions run only when trusted, through the chosen tool, with fixed arguments in the requested directory.</summary>
[TestClass]
public sealed class DependencyActionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>Records its arguments and working directory beside itself as "&lt;script&gt;.args" and "&lt;script&gt;.cwd".</summary>
    private const string RecordingScript = "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$0.args\"\npwd > \"$0.cwd\"\n";

    [TestMethod]
    [TestCategory("Integration")]
    public void StartDependencyAction_Untrusted_ReturnsPermissionDeniedAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => false, "dotnet", "npm");

        var result = service.StartDependencyAction(DependencyAction.NpmCi);

        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error?.Code);
        Assert.AreEqual(0, service.List().Count);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    [DataRow(DependencyAction.DotnetClean, "dotnet", "clean")]
    [DataRow(DependencyAction.DotnetRestore, "dotnet", "restore")]
    [DataRow(DependencyAction.NpmInstall, "npm", "install")]
    [DataRow(DependencyAction.NpmCi, "npm", "ci")]
    public async Task StartDependencyAction_Trusted_RunsItsToolWithFixedArgumentsInRequestedDirectory(DependencyAction action, string tool, string expectedArgument)
    {
        using var workspace = TempWorkspace.Create();
        workspace.CreateDirectory("app");
        var dotnet = WriteRecorder(workspace, "tools/dotnet");
        var npm = WriteRecorder(workspace, "tools/npm");
        using var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => true, dotnet, npm);

        var operation = service.StartDependencyAction(action, "app").Value;
        await operation.Completion.WaitAsync(Limit);

        Assert.AreEqual(ExecutionState.Succeeded, operation.Snapshot().State);
        var script = tool == "dotnet" ? dotnet : npm;
        Assert.AreEqual(expectedArgument + "\n", File.ReadAllText(script + ".args"));
        Assert.AreEqual(Path.Combine(WorkspaceRoot.Open(workspace.Root).Value.Path.Value, "app") + "\n", File.ReadAllText(script + ".cwd"));
        Assert.IsFalse(File.Exists((tool == "dotnet" ? npm : dotnet) + ".args"));
    }

    [SupportedOSPlatform("macos")]
    [SupportedOSPlatform("linux")]
    private static string WriteRecorder(TempWorkspace workspace, string relative)
    {
        var path = workspace.WriteText(relative, RecordingScript, new UTF8Encoding(false));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
