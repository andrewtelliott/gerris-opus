using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;
using Gerris.TestKit;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Tests.Terminals;

[TestClass]
public sealed class RunInTerminalLauncherTests
{
    [TestMethod]
    public void Launch_ArgvAndEnvironment_StartsProgramAsVectorWithNullUnset()
    {
        using var workspace = TempWorkspace.Create();
        ProcessSpec? launched = null;
        using var terminals = new TerminalService((spec, _) =>
        {
            launched = spec;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal(4242));
        });
        using var launcher = new RunInTerminalLauncher(WorkspaceRoot.Open(workspace.Root).Value, _ => true, terminals);

        var result = launcher.Launch(".", ["/usr/bin/python3", "app one.py; rm -rf x"], new Dictionary<string, string?> { ["KEEP"] = "1", ["DROP"] = null }, "App");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(4242, result.Value);
        Assert.IsNotNull(launched);
        Assert.AreEqual("/usr/bin/python3", launched.Executable);
        CollectionAssert.AreEqual(new[] { "app one.py; rm -rf x" }, launched.Arguments.ToArray());
        Assert.AreEqual("1", launched.Environment!["KEEP"]);
        Assert.IsTrue(launched.Environment.ContainsKey("DROP"));
        Assert.IsNull(launched.Environment["DROP"]);
    }

    [TestMethod]
    public void Launch_Untrusted_FailsWithPermissionDeniedAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        var launches = 0;
        using var terminals = new TerminalService((_, _) =>
        {
            launches++;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal());
        });
        using var launcher = new RunInTerminalLauncher(WorkspaceRoot.Open(workspace.Root).Value, _ => false, terminals);

        var result = launcher.Launch(".", ["app"], new Dictionary<string, string?>(), null);

        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error?.Code);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public void Launch_WorkingDirectoryOutsideWorkspace_FailsWithOutsideWorkspaceAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var outside = TempWorkspace.Create();
        var launches = 0;
        using var terminals = new TerminalService((_, _) =>
        {
            launches++;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal());
        });
        using var launcher = new RunInTerminalLauncher(WorkspaceRoot.Open(workspace.Root).Value, _ => true, terminals);

        var result = launcher.Launch(outside.Root, ["app"], new Dictionary<string, string?>(), null);

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, result.Error?.Code);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public void Launch_WithoutProgram_FailsWithInvalidArgumentAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        var launches = 0;
        using var terminals = new TerminalService((_, _) =>
        {
            launches++;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal());
        });
        using var launcher = new RunInTerminalLauncher(WorkspaceRoot.Open(workspace.Root).Value, _ => true, terminals);

        var result = launcher.Launch(".", [], new Dictionary<string, string?>(), null);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error?.Code);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public void Dispose_LaunchedTerminals_EndsTheirPrograms()
    {
        using var workspace = TempWorkspace.Create();
        var fake = new FakePseudoTerminal();
        using var terminals = new TerminalService((_, _) => OperationResult.Success<IPseudoTerminal>(fake));
        var launcher = new RunInTerminalLauncher(WorkspaceRoot.Open(workspace.Root).Value, _ => true, terminals);
        Assert.IsTrue(launcher.Launch(".", ["app"], new Dictionary<string, string?>(), null).IsSuccess);
        Assert.IsFalse(fake.Disposed);

        launcher.Dispose();

        Assert.IsTrue(fake.Disposed);
    }

    [TestMethod]
    public void Launch_AfterDispose_FailsAndClosesTheNewTerminal()
    {
        using var workspace = TempWorkspace.Create();
        var fake = new FakePseudoTerminal();
        using var terminals = new TerminalService((_, _) => OperationResult.Success<IPseudoTerminal>(fake));
        var launcher = new RunInTerminalLauncher(WorkspaceRoot.Open(workspace.Root).Value, _ => true, terminals);
        launcher.Dispose();

        var result = launcher.Launch(".", ["app"], new Dictionary<string, string?>(), null);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error?.Code);
        Assert.IsTrue(fake.Disposed);
    }
}
