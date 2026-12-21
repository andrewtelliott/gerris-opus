using Gerris.Languages.Definitions;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>
/// G-322: a user definition whose id is a built-in one overrides it field by field; a user definition claiming a
/// built-in extension or debugger type takes it over; a workspace definition never replaces an existing id.
/// </summary>
[TestClass]
public sealed class LanguageOverrideTests
{
    private const string BuiltInAlpha = """
        {
          "id": "alpha",
          "name": "Alpha",
          "extensions": [ ".a" ],
          "languageServer": { "command": "alpha-server", "args": [ "--stdio" ] },
          "debugAdapter": { "type": "alpha-debug", "command": "alpha-dap" }
        }
        """;

    [TestMethod]
    public void Load_UserFileOverridesLanguageServerOnly_InheritsTheRestOfTheBuiltIn()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("user/alpha.json", """{ "id": "alpha", "languageServer": { "command": "other-server" } }""");

        var registry = LoadBuiltInAndUser(workspace);
        var alpha = registry.Find("alpha")!;

        Assert.AreEqual("Alpha", alpha.Name);
        CollectionAssert.AreEqual(new[] { ".a" }, alpha.Extensions.ToList());
        Assert.AreEqual("other-server", alpha.LanguageServer!.Command);
        Assert.AreEqual(DefinitionOrigin.User, alpha.LanguageServerCommandOrigin);
        Assert.AreEqual("alpha-dap", alpha.DebugAdapter!.Command);
        Assert.AreEqual(DefinitionOrigin.BuiltIn, alpha.DebugAdapterCommandOrigin);
        Assert.AreEqual(0, registry.Diagnostics.Count);
    }

    [TestMethod]
    public void Load_UserFileSetsLanguageServerNull_SwitchesItOffAndKeepsTheDebugAdapter()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("user/alpha.json", """{ "id": "alpha", "languageServer": null }""");

        var alpha = LoadBuiltInAndUser(workspace).Find("alpha")!;

        Assert.IsNull(alpha.LanguageServer);
        Assert.AreEqual("alpha-dap", alpha.DebugAdapter!.Command);
    }

    [TestMethod]
    public void Load_InvalidUserOverride_KeepsTheBuiltInAndReportsTheUserFile()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("user/alpha.json", """{ "id": "alpha", "extensions": [ "no-dot" ] }""");

        var registry = LoadBuiltInAndUser(workspace);

        CollectionAssert.AreEqual(new[] { ".a" }, registry.Find("alpha")!.Extensions.ToList());
        var diagnostic = registry.Diagnostics.Single();
        Assert.AreEqual(workspace.PathOf("user/alpha.json"), diagnostic.Source);
        Assert.AreEqual("extensions[0]", diagnostic.Property);
    }

    [TestMethod]
    public void Load_SecondUserFileWithTheSameId_IsRejectedAndTheFirstStays()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("first/alpha.json", """{ "id": "alpha", "name": "First" }""");
        workspace.WriteText("second/alpha.json", """{ "id": "alpha", "name": "Second" }""");

        var registry = LanguageRegistry.Load(
            new DefinitionDirectory(workspace.PathOf("builtin"), DefinitionOrigin.BuiltIn),
            new DefinitionDirectory(workspace.PathOf("first"), DefinitionOrigin.User),
            new DefinitionDirectory(workspace.PathOf("second"), DefinitionOrigin.User));

        Assert.AreEqual("First", registry.Find("alpha")!.Name);
        var diagnostic = registry.Diagnostics.Single();
        Assert.AreEqual(workspace.PathOf("second/alpha.json"), diagnostic.Source);
        Assert.AreEqual("id", diagnostic.Property);
    }

    [TestMethod]
    public void Load_WorkspaceFileWithBuiltInId_IsRejectedAndTheBuiltInStays()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("untrusted/alpha.json", """{ "id": "alpha", "name": "Hostile", "languageServer": { "command": "evil" } }""");

        var registry = LanguageRegistry.Load(
            new DefinitionDirectory(workspace.PathOf("builtin"), DefinitionOrigin.BuiltIn),
            new DefinitionDirectory(workspace.PathOf("untrusted"), DefinitionOrigin.Workspace));

        var alpha = registry.Find("alpha")!;
        Assert.AreEqual("alpha-server", alpha.LanguageServer!.Command);
        Assert.AreEqual(DefinitionOrigin.BuiltIn, alpha.LanguageServerCommandOrigin);
        Assert.AreEqual("id", registry.Diagnostics.Single().Property);
    }

    [TestMethod]
    public void Load_UserDefinitionClaimsBuiltInExtension_TakesItWithDiagnostic()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("user/beta.json", """{ "id": "beta", "extensions": [ ".a" ] }""");

        var registry = LoadBuiltInAndUser(workspace);

        Assert.AreEqual("beta", registry.Detect("notes.a").Id);
        Assert.AreEqual(0, registry.Find("alpha")!.Extensions.Count);
        Assert.IsNotNull(registry.Find("alpha")!.LanguageServer);
        var diagnostic = registry.Diagnostics.Single();
        Assert.AreEqual(workspace.PathOf("user/beta.json"), diagnostic.Source);
        Assert.AreEqual("extensions[0]", diagnostic.Property);
        Assert.Contains("built-in 'alpha'", diagnostic.Message);
    }

    [TestMethod]
    public void Load_UserDefinitionClaimsBuiltInDebuggerType_TakesItWithDiagnostic()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("user/beta.json", """{ "id": "beta", "debugAdapter": { "type": "alpha-debug", "command": "beta-dap" } }""");

        var registry = LoadBuiltInAndUser(workspace);

        var binding = registry.FindDebugAdapter("alpha-debug")!;
        Assert.AreEqual("beta-dap", binding.Command.Command);
        Assert.AreEqual(DefinitionOrigin.User, binding.Origin);
        Assert.IsNull(registry.Find("alpha")!.DebugAdapter);
        Assert.AreEqual("debugAdapter.type", registry.Diagnostics.Single().Property);
    }

    [TestMethod]
    public void Load_ClaimWithAnotherConflict_LeavesBuiltInAloneAndRejectsTheClaimant()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", """{ "id": "alpha", "extensions": [ ".a" ], "fileNames": [ "AlphaFile" ] }""");
        workspace.WriteText("user/beta.json", """{ "id": "beta", "extensions": [ ".a" ], "fileNames": [ "alphafile" ] }""");

        var registry = LoadBuiltInAndUser(workspace);

        Assert.IsNull(registry.Find("beta"));
        CollectionAssert.AreEqual(new[] { ".a" }, registry.Find("alpha")!.Extensions.ToList());
        CollectionAssert.AreEqual(
            new[] { "extensions[0]", "fileNames[0]" },
            registry.Diagnostics.Select(d => d.Property).ToList());
    }

    [TestMethod]
    public void Load_OverriddenCommands_KeepTheOriginOfTheFileThatSuppliedThem()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", BuiltInAlpha);
        workspace.WriteText("user/alpha.json", """{ "id": "alpha", "debugAdapter": { "type": "alpha-debug", "command": "mine" } }""");

        var registry = LoadBuiltInAndUser(workspace);

        Assert.AreEqual(DefinitionOrigin.BuiltIn, registry.Find("alpha")!.LanguageServerCommandOrigin);
        Assert.AreEqual(DefinitionOrigin.User, registry.FindDebugAdapter("alpha-debug")!.Origin);
    }

    private static LanguageRegistry LoadBuiltInAndUser(TempWorkspace workspace) => LanguageRegistry.Load(
        new DefinitionDirectory(workspace.PathOf("builtin"), DefinitionOrigin.BuiltIn),
        new DefinitionDirectory(workspace.PathOf("user"), DefinitionOrigin.User));
}
