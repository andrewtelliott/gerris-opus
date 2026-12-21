using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.Languages.Definitions;
using Gerris.Languages.Providers;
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
        StringAssert.Contains(result.Error.Message, "'unconfigured'");
        StringAssert.Contains(result.Error.Message, "\"debugAdapter\"");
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

    [TestMethod]
    public void Workspace_Closed_EndsLanguageServerProcess()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        var server = engine.LanguageServers.AcquireAsync(
            new ProviderCommand(FakeProcess.ExecutablePath, ["sleep-forever"]),
            DefinitionOrigin.BuiltIn,
            new ProviderWorkspace(workspace.Root, IsTrusted: true)).GetAwaiter().GetResult().Value;

        engine.Workspaces.Close(DirtyClosePolicy.Discard);

        Assert.IsTrue(server.Process.Exited.Wait(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public void Debugging_LaunchInUntrustedWorkspace_PermissionDeniedBeforeAdapterStarts()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        Directory.CreateDirectory(temp.PathOf("data"));
        using var engine = GerrisEngine.Create(new EngineOptions(
            EngineHost.Headless,
            DataDirectory: temp.PathOf("data"),
            DebugAdapters: Adapters(temp.PathOf("missing-adapter"))));
        engine.Workspaces.Open(temp.PathOf("proj"));

        var result = StartLaunch(engine);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
    }

    [TestMethod]
    public void Debugging_LaunchInTrustedWorkspace_StartsAdapterProcessAndTerminateAllCancelsStart()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        Directory.CreateDirectory(temp.PathOf("data"));
        // The fake adapter starts and then never speaks DAP, so the launch stays in its handshake until ended.
        using var engine = GerrisEngine.Create(new EngineOptions(
            EngineHost.Headless,
            DataDirectory: temp.PathOf("data"),
            DebugAdapters: new Dictionary<string, ProviderCommand> { ["fake"] = new ProviderCommand(FakeProcess.ExecutablePath, ["sleep-forever"]) }));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        engine.Trust!.Grant(workspace.Root);
        var catalog = new DebugAdapterCatalog([new DebugAdapterDefinition("fake", "Fake", [], [])]);
        var configuration = DebugConfiguration.Parse("{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}", catalog).Value;

        var starting = engine.Debugging.StartAsync(configuration);
        // Bounded window: a missing executable or a refused launch would have completed the start by now.
        var stillStarting = !starting.Wait(TimeSpan.FromMilliseconds(500));
        engine.Debugging.TerminateAllAsync().GetAwaiter().GetResult();
        var result = starting.GetAwaiter().GetResult();

        Assert.IsTrue(stillStarting);
        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        Assert.AreEqual("terminated", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public void Syntax_CsDocumentEditedThenClosed_LeaseFollowsEditThenNotFound()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.cs", "class A { }");
        using var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        var opened = workspace.Documents.Open("a.cs").Value;
        var document = opened.Document;

        using var first = engine.Syntax.LeaseAsync(document).GetAwaiter().GetResult().Value;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "// note\n")]);
        using var second = engine.Syntax.LeaseAsync(document).GetAwaiter().GetResult().Value;

        Assert.AreEqual(document.Version, second.Version);
        Assert.AreNotSame(first.Tree, second.Tree);

        Assert.IsTrue(workspace.Documents.Close(opened.Id, DirtyClosePolicy.Discard).IsSuccess);

        var afterClose = engine.Syntax.LeaseAsync(document).GetAwaiter().GetResult();
        Assert.IsFalse(afterClose.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, afterClose.Error!.Code);
    }

    [TestMethod]
    public void DebugConfigurations_EntryAndCompound_ListedWithoutTrust()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"},{\"name\":\"both\",\"configurations\":[\"run\"]}]}");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DebugAdapters: Adapters("unused")));
        engine.Workspaces.Open(temp.PathOf("proj"));

        var result = engine.DebugConfigurations.Current;

        Assert.AreEqual(0, result.Diagnostics.Count);
        Assert.AreEqual(2, result.Entries.Count);
        Assert.AreEqual("run", result.Entries[0].Name);
        Assert.IsNotNull(result.Entries[0].Configuration);
        Assert.AreEqual("both", result.Entries[1].Name);
        Assert.IsNotNull(result.Entries[1].Compound);
    }

    [TestMethod]
    public void DebugConfigurations_InvalidEntry_DiagnosticAndValidEntryKept()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"},{\"name\":\"bad\",\"type\":\"fake\",\"request\":\"explode\"},{\"name\":\"elsewhere\",\"type\":\"unregistered\",\"request\":\"launch\"}]}");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DebugAdapters: Adapters("unused")));
        engine.Workspaces.Open(temp.PathOf("proj"));

        var result = engine.DebugConfigurations.Current;

        // An entry whose adapter is not registered stays listed; starting it reports the missing adapter.
        CollectionAssert.AreEqual(new[] { "run", "elsewhere" }, result.Entries.Select(entry => entry.Name).ToArray());
        Assert.AreEqual("$.configurations[1]", result.Diagnostics.Single().Path);
    }

    [TestMethod]
    public void DebugConfigurations_NoWorkspace_Empty()
    {
        using var engine = HeadlessHost.CreateEngine();

        var result = engine.DebugConfigurations.Current;

        Assert.AreEqual(0, result.Entries.Count);
        Assert.AreEqual(0, result.Diagnostics.Count);
    }

    [TestMethod]
    public void DebugConfigurations_FileChangedAfterRead_ReloadsEntries()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[]}");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DebugAdapters: Adapters("unused")));
        engine.Workspaces.Open(temp.PathOf("proj"));
        Assert.AreEqual(0, engine.DebugConfigurations.Current.Entries.Count);

        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}]}");

        Assert.AreEqual("run", engine.DebugConfigurations.Current.Entries.Single().Name);
    }

    private static Dictionary<string, ProviderCommand> Adapters(string executable) =>
        new() { ["fake"] = new ProviderCommand(executable) };

    private static OperationResult<ManagedDebugSession> StartLaunch(GerrisEngine engine)
    {
        var catalog = new DebugAdapterCatalog([new DebugAdapterDefinition("fake", "Fake", [], [])]);
        var configuration = DebugConfiguration.Parse("{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}", catalog).Value;
        return engine.Debugging.StartAsync(configuration).GetAwaiter().GetResult();
    }

    private static ExecutionCommand Command(string executable) => new()
    {
        Id = "probe",
        Kind = ExecutionCommandKind.Custom,
        Executable = executable,
    };
}
