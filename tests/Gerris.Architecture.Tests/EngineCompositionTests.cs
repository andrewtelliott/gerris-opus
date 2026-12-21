using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.Tools.Execution;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// Engine composition: nothing starts before it is asked for, and the trust decision reaches execution, debugging and
/// syntax through the engine's own services (G-098, G-287).
/// </summary>
[TestClass]
public sealed class EngineCompositionTests
{
    [TestMethod]
    public void Create_NoWorkspaceOpened_StartsNoExecutionBreakpointsOrDebugSession()
    {
        using var engine = HeadlessHost.CreateEngine();

        Assert.IsNull(engine.Execution);
        Assert.IsNull(engine.Breakpoints);
        Assert.IsNull(engine.Debugging.Active);
    }

    [TestMethod]
    public void Create_WithoutDataDirectory_NothingPersistedAndWorkspaceNotTrusted()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;

        Assert.IsNull(engine.Trust);
        Assert.IsNull(engine.StartupProjects);
        Assert.IsFalse(engine.IsTrusted(workspace.Root));
    }

    [TestMethod]
    public void Execution_RevokedTrust_StartIsDeniedThroughEngine()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        Directory.CreateDirectory(temp.PathOf("data"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        engine.Trust!.Grant(workspace.Root);
        var command = Command("missing-tool");

        Assert.AreNotEqual(ErrorCodes.PermissionDenied, engine.Execution!.Start(command).Error?.Code);

        engine.Trust.Revoke(workspace.Root);

        var denied = engine.Execution.Start(command);
        Assert.IsFalse(denied.IsSuccess);
        Assert.AreEqual(ErrorCodes.PermissionDenied, denied.Error!.Code);
    }

    [TestMethod]
    public void Workspace_Closed_ReleasesExecutionAndBreakpoints()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        using var engine = HeadlessHost.CreateEngine();
        engine.Workspaces.Open(temp.PathOf("proj"));

        Assert.IsNotNull(engine.Execution);
        Assert.IsNotNull(engine.Breakpoints);

        engine.Workspaces.Close(DirtyClosePolicy.Discard);

        Assert.IsNull(engine.Execution);
        Assert.IsNull(engine.Breakpoints);
    }

    [TestMethod]
    public void Debugging_AttachToUnconfiguredAdapterType_ProviderUnavailableNamesTheCommand()
    {
        using var engine = HeadlessHost.CreateEngine();
        var catalog = new DebugAdapterCatalog([new DebugAdapterDefinition("unconfigured", "Unconfigured", null, [])]);
        var configuration = DebugConfiguration.AttachToProcess("attach", "unconfigured", 1, catalog).Value;

        var result = engine.Debugging.StartAsync(configuration).GetAwaiter().GetResult();

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, "EngineOptions.DebugAdapters");
    }

    [TestMethod]
    public void Syntax_DocumentWithoutGrammar_LeaseIsUnsupported()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "plain");
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        var document = workspace.Documents.Open("a.txt").Value.Document;

        var lease = engine.Syntax.LeaseAsync(document).GetAwaiter().GetResult();

        Assert.IsFalse(lease.IsSuccess);
        Assert.AreEqual(ErrorCodes.Unsupported, lease.Error!.Code);
    }

    [TestMethod]
    public void Dispose_CalledTwice_SecondCallIsNoOp()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        var engine = HeadlessHost.CreateEngine();
        engine.Workspaces.Open(temp.PathOf("proj"));

        engine.Dispose();
        engine.Dispose();

        Assert.IsNull(engine.Workspaces.Current);
        Assert.IsNull(engine.Execution);
    }

    private static ExecutionCommand Command(string executable) => new()
    {
        Id = "probe",
        Kind = ExecutionCommandKind.Custom,
        Executable = executable,
    };
}
