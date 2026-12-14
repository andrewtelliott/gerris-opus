using Gerris.Languages.Definitions;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>G-097: indentation and comment settings come from the registered definition, with defaults for the rest.</summary>
[TestClass]
public sealed class LanguageSettingsTests
{
    [TestMethod]
    public void BuiltIn_PythonAndCSharp_HaveDifferentCommentAndIndentationRules()
    {
        var registry = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);
        var python = registry.Detect("tools/build.py");
        var csharp = registry.Detect("src/Program.cs");

        Assert.AreEqual("#", python.Comments.Line);
        Assert.IsNull(python.Comments.Block);
        Assert.AreEqual("//", csharp.Comments.Line);
        Assert.AreEqual(new BlockComment("/*", "*/"), csharp.Comments.Block);

        Assert.Contains(":", python.Indentation.IncreaseAfter);
        Assert.DoesNotContain(":", csharp.Indentation.IncreaseAfter);
        Assert.Contains("{", csharp.Indentation.IncreaseAfter);
        Assert.Contains("}", csharp.Indentation.DecreaseBefore);
        Assert.AreEqual("    ", python.Indentation.Unit);
        Assert.AreEqual("    ", csharp.Indentation.Unit);
        Assert.AreEqual("  ", registry.Detect("ci/pipeline.yml").Indentation.Unit);
    }

    [TestMethod]
    public void Read_OmittedSettings_GetDefaults()
    {
        var diagnostics = new List<DefinitionDiagnostic>();

        var bare = LanguageDefinitionReader.Read("""{ "id": "bare" }""", "bare.json", DefinitionOrigin.User, diagnostics)!;
        var tabs = LanguageDefinitionReader.Read("""{ "id": "tabs", "indentation": { "useTabs": true } }""", "tabs.json", DefinitionOrigin.User, diagnostics)!;
        var narrow = LanguageDefinitionReader.Read("""{ "id": "narrow", "indentation": { "size": 2 }, "comments": { "line": ";" } }""", "narrow.json", DefinitionOrigin.User, diagnostics)!;

        Assert.IsEmpty(diagnostics);
        Assert.IsFalse(bare.Indentation.UseTabs);
        Assert.AreEqual(4, bare.Indentation.Size);
        Assert.IsEmpty(bare.Indentation.IncreaseAfter);
        Assert.IsEmpty(bare.Indentation.DecreaseBefore);
        Assert.IsNull(bare.Comments.Line);
        Assert.IsNull(bare.Comments.Block);
        Assert.AreEqual(4, tabs.Indentation.Size, "An omitted size keeps its default when other indentation settings are given.");
        Assert.AreEqual("\t", tabs.Indentation.Unit);
        Assert.AreEqual("  ", narrow.Indentation.Unit);
        Assert.IsFalse(narrow.Indentation.UseTabs);
        Assert.IsNull(narrow.Comments.Block);
    }

    [TestMethod]
    public void Detect_FileOfARegisteredDefinition_UsesThatDefinitionsSettings()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("lisp.json", """
            {
              "id": "demo-lisp",
              "extensions": [".dl"],
              "comments": { "line": ";;", "block": { "start": "#|", "end": "|#" } },
              "indentation": { "useTabs": true, "size": 8, "increaseAfter": ["("], "decreaseBefore": [")"] }
            }
            """);

        var registry = LanguageRegistry.Load(
            LanguageRegistry.BuiltInDirectory,
            new DefinitionDirectory(workspace.Root, DefinitionOrigin.User));
        var registered = registry.Detect("src/main.dl");
        var unknown = registry.Detect("src/main.unknown");

        Assert.IsEmpty(registry.Diagnostics);
        Assert.AreEqual("demo-lisp", registered.Id);
        Assert.AreEqual(";;", registered.Comments.Line);
        Assert.AreEqual(new BlockComment("#|", "|#"), registered.Comments.Block);
        Assert.AreEqual("\t", registered.Indentation.Unit);
        Assert.AreEqual(8, registered.Indentation.Size);
        CollectionAssert.AreEqual(new[] { "(" }, registered.Indentation.IncreaseAfter.ToList());
        Assert.AreEqual("#", registry.Detect("x.py").Comments.Line, "Adding a language leaves the built-in ones in place.");
        Assert.AreSame(IndentationSettings.Default, unknown.Indentation);
        Assert.AreSame(CommentSettings.None, unknown.Comments);
    }
}
