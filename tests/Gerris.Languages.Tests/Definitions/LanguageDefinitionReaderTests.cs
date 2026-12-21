using Gerris.Languages.Definitions;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>G-095: the definition file format round-trips, and every kind of bad input becomes a diagnostic.</summary>
[TestClass]
public sealed class LanguageDefinitionReaderTests
{
    private const string Full = """
        {
          // Comments and trailing commas are allowed in hand-written files.
          "id": "demo-lang",
          "name": "Demo",
          "extensions": [".demo", ".d.demo"],
          "fileNames": ["Demofile"],
          "grammar": "c-sharp",
          "queries": { "highlights": "queries/demo/highlights.scm", "injections": "queries/demo/injections.scm" },
          "comments": { "line": "//", "block": { "start": "/*", "end": "*/" } },
          "indentation": { "useTabs": true, "size": 8, "increaseAfter": ["{"], "decreaseBefore": ["}"] },
          "languageServer": { "command": "demo-ls", "args": ["--stdio", "two words"], "env": { "DEMO_LOG": "1" } },
          "debugAdapter": { "type": "demo", "command": "/opt/demo/bin/demo-dap", },
        }
        """;

    [TestMethod]
    public void Read_FullDefinition_RoundTripsThroughWrite()
    {
        var diagnostics = new List<DefinitionDiagnostic>();

        var first = LanguageDefinitionReader.Read(Full, "demo.json", DefinitionOrigin.User, diagnostics)!;
        var written = LanguageDefinitionReader.Write(first);
        var second = LanguageDefinitionReader.Read(written, "demo.json", DefinitionOrigin.User, diagnostics)!;

        Assert.IsEmpty(diagnostics);
        Assert.AreEqual(written, LanguageDefinitionReader.Write(second));
        Assert.AreEqual("demo-lang", second.Id);
        Assert.AreEqual("Demo", second.DisplayName);
        CollectionAssert.AreEqual(new[] { ".demo", ".d.demo" }, second.Extensions.ToList());
        CollectionAssert.AreEqual(new[] { "Demofile" }, second.FileNames.ToList());
        Assert.AreEqual("c-sharp", second.Grammar);
        Assert.AreEqual("queries/demo/highlights.scm", second.Queries!.Highlights);
        Assert.AreEqual("queries/demo/injections.scm", second.Queries.Injections);
        Assert.AreEqual("//", second.Comments.Line);
        Assert.AreEqual(new BlockComment("/*", "*/"), second.Comments.Block);
        Assert.IsTrue(second.Indentation.UseTabs);
        Assert.AreEqual(8, second.Indentation.Size);
        CollectionAssert.AreEqual(new[] { "{" }, second.Indentation.IncreaseAfter.ToList());
        CollectionAssert.AreEqual(new[] { "}" }, second.Indentation.DecreaseBefore.ToList());
        Assert.AreEqual("demo-ls", second.LanguageServer!.Command);
        CollectionAssert.AreEqual(new[] { "--stdio", "two words" }, second.LanguageServer.Arguments.ToList());
        Assert.AreEqual("1", second.LanguageServer.Environment["DEMO_LOG"]);
        Assert.AreEqual("demo", second.DebugAdapter!.Type);
        Assert.AreEqual("/opt/demo/bin/demo-dap", second.DebugAdapter.Command);
        Assert.IsEmpty(second.DebugAdapter.Arguments);
    }

    [TestMethod]
    public void Read_OriginAndSource_ComeFromTheLoaderNotTheFile()
    {
        var diagnostics = new List<DefinitionDiagnostic>();

        var definition = LanguageDefinitionReader.Read(
            """{ "id": "x", "origin": "builtIn", "source": "/trusted/x.json" }""", "/ws/.gerris/x.json", DefinitionOrigin.Workspace, diagnostics)!;

        Assert.AreEqual(DefinitionOrigin.Workspace, definition.Origin, "A file must not be able to state its own origin.");
        Assert.AreEqual("/ws/.gerris/x.json", definition.Source);
        Assert.DoesNotContain("origin", LanguageDefinitionReader.Write(definition));
    }

    public static IEnumerable<object[]> InvalidDefinitions =>
    [
        ["""{ "id": "x", """, "$"],
        ["null", "$"],
        ["""[ { "id": "x" } ]""", "$"],
        ["""{ "name": "No id" }""", "$"],
        ["""{ "id": "x", "extentions": [".x"] }""", "$.extentions"],
        ["""{ "id": "x", "id": "y" }""", "$.id"],
        ["""{ "id": "Has Space" }""", "id"],
        ["""{ "id": "x", "name": "  " }""", "name"],
        ["""{ "id": "x", "extensions": ".x" }""", "$.extensions"],
        ["""{ "id": "x", "extensions": [".ok", "x"] }""", "extensions[1]"],
        ["""{ "id": "x", "extensions": [".a/b"] }""", "extensions[0]"],
        ["""{ "id": "x", "extensions": [".x", ".X"] }""", "extensions[1]"],
        ["""{ "id": "x", "extensions": [null] }""", "extensions[0]"],
        ["""{ "id": "x", "fileNames": ["dir/Makefile"] }""", "fileNames[0]"],
        ["""{ "id": "x", "fileNames": [".."] }""", "fileNames[0]"],
        ["""{ "id": "x", "grammar": "../evil" }""", "grammar"],
        ["""{ "id": "x", "queries": { "highlights": "/etc/passwd" } }""", "queries.highlights"],
        ["""{ "id": "x", "queries": { "injections": "../outside.scm" } }""", "queries.injections"],
        ["""{ "id": "x", "queries": { "highlights": "C:\\q.scm" } }""", "queries.highlights"],
        ["""{ "id": "x", "comments": { "line": "" } }""", "comments.line"],
        ["""{ "id": "x", "comments": { "block": { "start": "/*" } } }""", "$.comments.block"],
        ["""{ "id": "x", "indentation": { "size": 0 } }""", "indentation.size"],
        ["""{ "id": "x", "indentation": { "size": "four" } }""", "$.indentation.size"],
        ["""{ "id": "x", "indentation": { "increaseAfter": ["{", "{"] } }""", "indentation.increaseAfter[1]"],
        ["""{ "id": "x", "languageServer": { "args": ["--stdio"] } }""", "$.languageServer"],
        ["""{ "id": "x", "languageServer": { "command": " " } }""", "languageServer.command"],
        ["""{ "id": "x", "languageServer": { "command": "ls", "args": [null] } }""", "languageServer.args[0]"],
        ["""{ "id": "x", "debugAdapter": { "type": "dap", "command": "dap", "env": { "A=B": "1" } } }""", "debugAdapter.env"],
        ["""{ "id": "x", "debugAdapter": { "type": "dap", "command": "dap", "env": { "A": null } } }""", "debugAdapter.env.A"],
        ["""{ "id": "x", "debugAdapter": { "type": "Not A Type", "command": "dap" } }""", "debugAdapter.type"],
        ["""{ "id": "x", "debugAdapter": { "type": "dap", "command": " " } }""", "debugAdapter.command"],
    ];

    [TestMethod]
    [DynamicData(nameof(InvalidDefinitions))]
    public void Read_InvalidDefinition_IsRejectedWithADiagnosticForTheProperty(string json, string property)
    {
        var diagnostics = new List<DefinitionDiagnostic>();

        var definition = LanguageDefinitionReader.Read(json, "bad.json", DefinitionOrigin.User, diagnostics);

        Assert.IsNull(definition);
        var diagnostic = diagnostics.Single();
        Assert.AreEqual("bad.json", diagnostic.Source);
        Assert.AreEqual(property, diagnostic.Property);
        Assert.IsFalse(string.IsNullOrWhiteSpace(diagnostic.Message));
    }

    [TestMethod]
    public void Read_SeveralInvalidValues_ReportsEachOne()
    {
        var diagnostics = new List<DefinitionDiagnostic>();

        var definition = LanguageDefinitionReader.Read(
            """{ "id": "UPPER", "extensions": ["cs"], "indentation": { "size": 99 }, "comments": { "line": "a b" } }""",
            "bad.json", DefinitionOrigin.User, diagnostics);

        Assert.IsNull(definition);
        CollectionAssert.AreEquivalent(
            new[] { "id", "extensions[0]", "indentation.size", "comments.line" },
            diagnostics.Select(d => d.Property).ToList());
    }

    [TestMethod]
    public void LoadDirectory_MixedFiles_LoadsValidOnesAndReportsTheRest()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("b.json", """{ "id": "b", "extensions": [".b"] }""");
        workspace.WriteText("a.json", """{ "id": "a", "extensions": [".a"] }""");
        workspace.WriteText("broken.json", """{ "id": """);
        workspace.WriteText("huge.json", """{ "id": "huge", "name": " """ + new string('x', LanguageDefinitionReader.MaxFileBytes) + "\" }");
        workspace.WriteText("notes.txt", "not a definition");
        workspace.WriteText("nested/c.json", """{ "id": "c" }""");
        var diagnostics = new List<DefinitionDiagnostic>();

        var definitions = LanguageDefinitionReader.LoadDirectory(workspace.Root, DefinitionOrigin.User, diagnostics);

        CollectionAssert.AreEqual(new[] { "a", "b" }, definitions.Select(d => d.Id).ToList());
        Assert.IsTrue(definitions.All(d => d.Origin == DefinitionOrigin.User));
        Assert.AreEqual(workspace.PathOf("a.json"), definitions[0].Source);
        CollectionAssert.AreEquivalent(
            new[] { workspace.PathOf("broken.json"), workspace.PathOf("huge.json") },
            diagnostics.Select(d => d.Source).ToList());
    }

    [TestMethod]
    public void LoadDirectory_MissingDirectory_ReportsADiagnosticInsteadOfThrowing()
    {
        using var workspace = TempWorkspace.Create();
        var missing = workspace.PathOf("no-such-directory");
        var diagnostics = new List<DefinitionDiagnostic>();

        var definitions = LanguageDefinitionReader.LoadDirectory(missing, DefinitionOrigin.BuiltIn, diagnostics);

        Assert.IsEmpty(definitions);
        Assert.AreEqual(missing, diagnostics.Single().Source);
    }
}
