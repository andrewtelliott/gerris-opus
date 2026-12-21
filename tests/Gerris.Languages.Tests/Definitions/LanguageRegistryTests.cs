using Gerris.Languages.Definitions;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>G-095: duplicate definitions are rejected whole, with diagnostics naming the conflict.</summary>
[TestClass]
public sealed class LanguageRegistryTests
{
    [TestMethod]
    public void BuiltInDefinitionsPath_AppBundle_IsTheResourcesFolderInsideContents()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("Gerris.app/Contents/Resources/languages/demo.json", "{}");
        temp.CreateDirectory("Gerris.app/Contents/MacOS");

        var path = LanguageRegistry.BuiltInDefinitionsPath(temp.PathOf("Gerris.app/Contents/MacOS") + Path.DirectorySeparatorChar);

        Assert.AreEqual(temp.PathOf("Gerris.app/Contents/Resources/languages"), path);
    }

    [TestMethod]
    public void BuiltInDefinitionsPath_DefinitionsBesideTheExecutable_UsesThem()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("Gerris.app/Contents/MacOS/languages/demo.json", "{}");

        Assert.AreEqual(
            temp.PathOf("Gerris.app/Contents/MacOS/languages"),
            LanguageRegistry.BuiltInDefinitionsPath(temp.PathOf("Gerris.app/Contents/MacOS")));
    }

    [TestMethod]
    public void Create_DuplicateId_KeepsTheFirstAndReportsTheSecond()
    {
        var registry = LanguageRegistry.Create(
        [
            new LanguageDefinition("alpha") { Name = "First", Extensions = [".a"], Source = "first.json" },
            new LanguageDefinition("alpha") { Name = "Second", Extensions = [".b"], Source = "second.json" },
        ]);

        Assert.AreEqual("First", registry.Find("alpha")!.Name);
        CollectionAssert.AreEqual(new[] { "plaintext", "alpha" }, registry.Languages.Select(l => l.Id).ToList());
        var diagnostic = registry.Diagnostics.Single();
        Assert.AreEqual("second.json", diagnostic.Source);
        Assert.AreEqual("id", diagnostic.Property);
        Assert.Contains("first.json", diagnostic.Message);
    }

    [TestMethod]
    public void Create_ExtensionOrFileNameAlreadyClaimed_RejectsTheWholeLaterDefinition()
    {
        var registry = LanguageRegistry.Create(
        [
            new LanguageDefinition("alpha") { Extensions = [".a"], FileNames = ["Alphafile"] },
            new LanguageDefinition("beta") { Extensions = [".b", ".A"] },
            new LanguageDefinition("gamma") { Extensions = [".g"], FileNames = ["alphafile"] },
            new LanguageDefinition("delta") { Extensions = [".b"] },
        ]);

        CollectionAssert.AreEqual(new[] { "plaintext", "alpha", "delta" }, registry.Languages.Select(l => l.Id).ToList());
        Assert.IsNull(registry.Find("beta"));
        CollectionAssert.AreEqual(
            new[] { "beta: extensions[1]", "gamma: fileNames[0]" },
            registry.Diagnostics.Select(d => $"{d.Source}: {d.Property}").ToList());
        Assert.Contains("'alpha'", registry.Diagnostics[0].Message);
    }

    [TestMethod]
    public void Create_DebugAdapterTypeAlreadyClaimed_RejectsTheWholeLaterDefinition()
    {
        var registry = LanguageRegistry.Create(
        [
            new LanguageDefinition("alpha") { DebugAdapter = new DebugAdapterSetting("dap", "alpha-dap", null, null), Source = "alpha.json" },
            new LanguageDefinition("beta") { Extensions = [".b"], DebugAdapter = new DebugAdapterSetting("dap", "beta-dap", null, null), Source = "beta.json" },
        ]);

        Assert.IsNull(registry.Find("beta"));
        Assert.IsNull(registry.FindDebugAdapter("beta-dap"));
        var diagnostic = registry.Diagnostics.Single();
        Assert.AreEqual("debugAdapter.type", diagnostic.Property);
        Assert.Contains("'dap'", diagnostic.Message);
    }

    [TestMethod]
    public void FindDebugAdapter_DeclaredType_ReturnsCommandAndOriginOfItsDefinition()
    {
        var registry = LanguageRegistry.Create(
        [
            new LanguageDefinition("alpha") { Origin = DefinitionOrigin.User, DebugAdapter = new DebugAdapterSetting("dap", "alpha-dap", ["--stdio"], null) },
        ]);

        var binding = registry.FindDebugAdapter("dap")!;

        Assert.AreEqual("alpha-dap", binding.Command.Command);
        CollectionAssert.AreEqual(new[] { "--stdio" }, binding.Command.Arguments.ToList());
        Assert.AreEqual(DefinitionOrigin.User, binding.Origin);
        Assert.IsNull(registry.FindDebugAdapter("unknown"));
    }

    [TestMethod]
    public void Create_InvalidDefinitionBuiltInCode_IsValidatedLikeAFile()
    {
        var registry = LanguageRegistry.Create([new LanguageDefinition("alpha") { Extensions = ["no-dot"] }]);

        Assert.IsNull(registry.Find("alpha"));
        Assert.AreEqual("extensions[0]", registry.Diagnostics.Single().Property);
    }

    [TestMethod]
    public void Load_SeveralDirectories_UserFileOverridesBuiltInAndOriginFollowsTheDirectory()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("builtin/alpha.json", """{ "id": "alpha", "extensions": [".a"] }""");
        workspace.WriteText("user/alpha.json", """{ "id": "alpha", "extensions": [".other"] }""");
        workspace.WriteText("user/beta.json", """{ "id": "beta", "extensions": [".b"] }""");
        workspace.WriteText("user/broken.json", """{ "id": 7 }""");

        var registry = LanguageRegistry.Load(
            new DefinitionDirectory(workspace.PathOf("builtin"), DefinitionOrigin.BuiltIn),
            new DefinitionDirectory(workspace.PathOf("user"), DefinitionOrigin.User));

        Assert.AreEqual(DefinitionOrigin.BuiltIn, registry.Find("alpha")!.Origin);
        CollectionAssert.AreEqual(new[] { ".other" }, registry.Find("alpha")!.Extensions.ToList());
        Assert.AreEqual(DefinitionOrigin.User, registry.Find("beta")!.Origin);
        CollectionAssert.AreEqual(new[] { workspace.PathOf("user/broken.json") }, registry.Diagnostics.Select(d => d.Source).ToList());
    }
}
