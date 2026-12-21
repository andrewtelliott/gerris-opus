using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.Languages.Providers;
using Gerris.Platform.Native;
using Gerris.Platform.Processes;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// Debug adapter types come from language definitions: a type declared in the data directory resolves to its command,
/// a host override wins, and a missing command is reported by type and command.
/// </summary>
[TestClass]
public sealed class DebugAdapterConfigurationTests
{
    private const string DefinitionFile = "data/languages/demo.json";

    [TestMethod]
    public void Attach_TypeDeclaredByUserDefinition_StartsItsCommandWithItsArguments()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        WriteDefinition(temp, "demo-dap", FakeProcess.ExecutablePath, "[\"sleep-forever\"]");
        var starts = new List<ProcessSpec>();
        using var engine = CreateEngine(temp, starts, hostAdapters: null);

        var result = Attach(engine, "demo-dap");

        Assert.IsFalse(result.IsSuccess);
        var spec = starts.Single();
        Assert.AreEqual(FakeProcess.ExecutablePath, spec.Executable);
        CollectionAssert.AreEqual(new[] { "sleep-forever" }, spec.Arguments.ToList());
    }

    [TestMethod]
    public void Attach_HostOverrideForSameType_HostCommandWins()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        WriteDefinition(temp, "demo-dap", "/definition/demo-dap", "[]");
        var starts = new List<ProcessSpec>();
        using var engine = CreateEngine(temp, starts, new Dictionary<string, ProviderCommand> { ["demo-dap"] = new(FakeProcess.ExecutablePath) });

        Attach(engine, "demo-dap");

        Assert.AreEqual(FakeProcess.ExecutablePath, starts.Single().Executable);
    }

    [TestMethod]
    public void Attach_MissingCommand_ProviderUnavailableNamesTypeCommandAndConfigKey()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        const string command = "gerris-no-such-debug-adapter";
        WriteDefinition(temp, "demo-dap", command, "[]");
        var starts = new List<ProcessSpec>();
        using var engine = CreateEngine(temp, starts, hostAdapters: null);

        var result = Attach(engine, "demo-dap");

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, "'demo-dap'");
        StringAssert.Contains(result.Error.Message, command);
        StringAssert.Contains(result.Error.Message, "\"debugAdapter\"");
        Assert.AreEqual("demo-dap", result.Error.Details!["type"]);
    }

    [TestMethod]
    public void Describe_MissingDebugAdapter_ReportsTypeAndCommandInDebugPrerequisite()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "x");
        const string command = "gerris-no-such-debug-adapter";
        WriteDefinition(temp, "demo-dap", command, "[]");
        var registry = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory, LanguageRegistry.UserDirectoryIn(temp.PathOf("data")));
        var language = registry.Languages.Single(definition => definition.Id == "demo");

        var report = ProviderDiagnostics.Describe(language, new NativeLibraryLocator([temp.Root]), searchPath: temp.Root);

        var prerequisite = report.Prerequisites.Single(entry => entry.Kind == PrerequisiteKind.DebugAdapter);
        Assert.AreEqual(PrerequisiteState.Missing, prerequisite.State);
        StringAssert.Contains(prerequisite.Message, "'demo-dap'");
        StringAssert.Contains(prerequisite.Message, command);
        StringAssert.Contains(prerequisite.Message, "\"debugAdapter\"");
    }

    private static void WriteDefinition(TempWorkspace temp, string type, string command, string argumentsJson) =>
        temp.WriteText(DefinitionFile, $$"""
            {
              "id": "demo",
              "name": "Demo",
              "extensions": [".demo"],
              "debugAdapter": { "type": "{{type}}", "command": "{{command.Replace("\\", "\\\\")}}", "args": {{argumentsJson}} }
            }
            """);

    private static GerrisEngine CreateEngine(TempWorkspace temp, List<ProcessSpec> starts, IReadOnlyDictionary<string, ProviderCommand>? hostAdapters)
    {
        Directory.CreateDirectory(temp.PathOf("data"));
        return GerrisEngine.Create(new EngineOptions(
            EngineHost.Headless,
            DataDirectory: temp.PathOf("data"),
            DebugAdapters: hostAdapters)
        {
            AdapterProcessStarter = spec =>
            {
                starts.Add(spec);
                return OperationResult<DebugAdapterConnection>.Failure(ErrorCodes.ProviderUnavailable, "seam stopped the start");
            },
        });
    }

    private static OperationResult<ManagedDebugSession> Attach(GerrisEngine engine, string type)
    {
        var catalog = new DebugAdapterCatalog([new DebugAdapterDefinition(type, type, null, [])]);
        var configuration = DebugConfiguration.AttachToProcess("attach", type, 1, catalog).Value;
        return engine.Debugging.StartAsync(configuration).GetAwaiter().GetResult();
    }
}
