using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Providers;
using Gerris.Platform.Native;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Providers;

/// <summary>G-156: each language's prerequisites are reported exactly, from its definition, without launching anything.</summary>
[TestClass]
public sealed class ProviderDiagnosticsTests
{
    [TestMethod]
    public void Describe_MissingServerAndGrammar_NamesTheExactPrerequisites()
    {
        using var empty = TempWorkspace.Create();
        var language = Define("""{ "id": "demo", "name": "Demo", "extensions": [".demo"], "grammar": "demo-lang", "languageServer": { "command": "gerris-no-such-server" } }""", DefinitionOrigin.BuiltIn);

        var report = ProviderDiagnostics.Describe(language, new NativeLibraryLocator([empty.Root]), searchPath: empty.Root);

        var server = report.Prerequisites[0];
        Assert.AreEqual(PrerequisiteKind.LanguageServer, server.Kind);
        Assert.AreEqual(PrerequisiteState.Missing, server.State);
        Assert.AreEqual("gerris-no-such-server", server.Name);
        Assert.AreEqual("not_found", server.Reason);
        Assert.IsNull(server.ResolvedPath);

        Assert.AreEqual(PrerequisiteState.NotConfigured, report.Prerequisites[1].State, "No debug adapter is declared.");

        var grammar = report.Prerequisites[2];
        Assert.AreEqual(PrerequisiteKind.Grammar, grammar.Kind);
        Assert.AreEqual(PrerequisiteState.Missing, grammar.State);
        Assert.AreEqual("tree-sitter-demo-lang", grammar.Name);
        Assert.AreEqual(ErrorCodes.NotFound, grammar.Reason);
    }

    [TestMethod]
    public void Describe_ServerOnTheSearchPath_ReportsItsResolvedPath()
    {
        using var bin = TempWorkspace.Create();
        var program = bin.PathOf("demo-ls");
        File.Copy(FakeProcess.ExecutablePath, program);
        var language = Define("""{ "id": "demo", "name": "Demo", "extensions": [".demo"], "languageServer": { "command": "demo-ls" } }""", DefinitionOrigin.BuiltIn);

        var report = ProviderDiagnostics.Describe(language, new NativeLibraryLocator([bin.Root]), searchPath: bin.Root);

        var server = report.Prerequisites[0];
        Assert.AreEqual(PrerequisiteState.Ready, server.State, server.Message);
        Assert.AreEqual(program, server.ResolvedPath);
        Assert.IsNull(server.Reason);
    }

    [TestMethod]
    public void Describe_WorkspaceDefinitionInUntrustedWorkspace_IsRefusedWithItsReason()
    {
        using var workspace = TempWorkspace.Create();
        using var empty = TempWorkspace.Create();
        var untrusted = new ProviderWorkspace(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: false);
        var language = Define("""{ "id": "demo", "name": "Demo", "extensions": [".demo"], "languageServer": { "command": "demo-ls" } }""", DefinitionOrigin.Workspace);

        var report = ProviderDiagnostics.Describe(language, new NativeLibraryLocator([empty.Root]), untrusted, empty.Root);

        Assert.AreEqual(PrerequisiteState.Refused, report.Prerequisites[0].State);
        Assert.AreEqual(ProviderExecutableResolver.WorkspaceUntrusted, report.Prerequisites[0].Reason);
    }

    [TestMethod]
    public void DescribeAll_ShippedDeclaredServers_EachIsReportedWithItsDefinedCommand()
    {
        using var empty = TempWorkspace.Create();
        var registry = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);

        var reports = ProviderDiagnostics.DescribeAll(registry, new NativeLibraryLocator([empty.Root]), searchPath: empty.Root);

        Assert.AreEqual(registry.Languages.Count, reports.Count, "Every registered language gets a report.");
        var declared = registry.Languages.Where(language => language.LanguageServer is not null).ToList();
        Assert.IsTrue(declared.Count > 0, "The shipped definitions declare language servers.");
        foreach (var language in declared)
        {
            var server = reports.Single(report => report.LanguageId == language.Id).Prerequisites[0];
            Assert.AreEqual(language.LanguageServer!.Command, server.Name, language.Id);
            Assert.AreEqual(PrerequisiteState.Missing, server.State, $"{language.Id}: an empty PATH has no '{server.Name}'.");
            Assert.AreEqual(ErrorCodes.NotFound, server.Reason, language.Id);
        }
    }

    private static LanguageDefinition Define(string json, DefinitionOrigin origin)
    {
        var diagnostics = new List<DefinitionDiagnostic>();
        var language = LanguageDefinitionReader.Read(json, "test", origin, diagnostics);
        Assert.IsNotNull(language, string.Join("; ", diagnostics.Select(d => d.Message)));
        return language;
    }
}
