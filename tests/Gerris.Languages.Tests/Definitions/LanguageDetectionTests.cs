using Gerris.Languages.Definitions;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>G-096: files are matched by exact name, then by longest extension; everything else is plain text.</summary>
[TestClass]
public sealed class LanguageDetectionTests
{
    private static readonly LanguageRegistry BuiltIn = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);

    [TestMethod]
    public void Load_BuiltInDirectory_RegistersTheShippedDefinitionsWithoutDiagnostics()
    {
        Assert.IsEmpty(BuiltIn.Diagnostics, string.Join(Environment.NewLine, BuiltIn.Diagnostics));
        Assert.AreSame(LanguageRegistry.PlainText, BuiltIn.Languages[0]);
        foreach (var id in new[] { "csharp", "razor", "html", "css", "javascript", "typescript", "typescriptreact", "json", "python", "shellscript" })
        {
            var language = BuiltIn.Find(id);
            Assert.IsNotNull(language, id);
            Assert.AreEqual(DefinitionOrigin.BuiltIn, language.Origin);
            Assert.IsNotNull(language.Grammar, id);
        }
    }

    [TestMethod]
    [DataRow("Program.cs", "csharp")]
    [DataRow("src/App/Program.cs", "csharp")]
    [DataRow("/abs/Pages/Index.razor", "razor")]
    [DataRow("Views/Home/Index.cshtml", "razor")]
    [DataRow("scripts/tool.PY", "python")]
    [DataRow(@"C:\repo\web\Site.CSS", "css")]
    [DataRow("types/index.d.ts", "typescript")]
    [DataRow("app.tsx", "typescriptreact")]
    [DataRow("my.file.with.dots.json", "json")]
    [DataRow(".json", "json")]
    public void Detect_KnownExtension_ReturnsThatLanguage(string path, string expected)
    {
        Assert.AreEqual(expected, BuiltIn.Detect(path).Id);
    }

    [TestMethod]
    [DataRow("Dockerfile", "dockerfile")]
    [DataRow("services/api/Dockerfile", "dockerfile")]
    [DataRow("dockerfile", "dockerfile")]
    [DataRow("api.dockerfile", "dockerfile")]
    [DataRow("home/.bashrc", "shellscript")]
    [DataRow("Dockerfile.json", "json")]
    public void Detect_ExplicitFileName_MatchesTheWholeNameOnly(string path, string expected)
    {
        Assert.AreEqual(expected, BuiltIn.Detect(path).Id);
    }

    [TestMethod]
    [DataRow("README")]
    [DataRow("notes.txt")]
    [DataRow("archive.tar.gz")]
    [DataRow("Program.cs.bak")]
    [DataRow("trailing.")]
    [DataRow("cs")]
    [DataRow("src.cs/")]
    [DataRow("")]
    public void Detect_UnknownFile_FallsBackToPlainText(string path)
    {
        var language = BuiltIn.Detect(path);

        Assert.AreSame(LanguageRegistry.PlainText, language);
        Assert.IsNull(language.Grammar);
        Assert.IsNull(language.LanguageServer);
    }

    [TestMethod]
    public void Detect_OverlappingRules_FileNameBeatsExtensionAndLongestExtensionWins()
    {
        var registry = LanguageRegistry.Create(
        [
            new LanguageDefinition("script") { Extensions = [".ts"] },
            new LanguageDefinition("declarations") { Extensions = [".d.ts"] },
            new LanguageDefinition("text") { Extensions = [".txt"] },
            new LanguageDefinition("cmake") { FileNames = ["CMakeLists.txt"] },
        ]);

        Assert.IsEmpty(registry.Diagnostics);
        Assert.AreEqual("declarations", registry.Detect("lib/index.d.ts").Id);
        Assert.AreEqual("script", registry.Detect("lib/index.ts").Id);
        Assert.AreEqual("script", registry.Detect("lib/d.ts").Id);
        Assert.AreEqual("cmake", registry.Detect("native/cmakelists.TXT").Id);
        Assert.AreEqual("text", registry.Detect("native/CMakeLists.backup.txt").Id);
    }

    [TestMethod]
    public void Detect_AnyPath_AllocatesNothing()
    {
        string[] paths = ["src/App/Program.cs", "services/api/Dockerfile", "types/index.d.ts", "archive.tar.gz", "README"];
        foreach (var path in paths)
        {
            BuiltIn.Detect(path);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var path in paths)
        {
            BuiltIn.Detect(path);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [TestMethod]
    public void Detect_RejectedDuplicate_ClaimsNoneOfItsExtensions()
    {
        var registry = LanguageRegistry.Create(
        [
            new LanguageDefinition("alpha") { Extensions = [".a"] },
            new LanguageDefinition("beta") { Extensions = [".b", ".a"] },
            new LanguageDefinition("plaintext") { Extensions = [".log"] },
        ]);

        Assert.AreEqual("alpha", registry.Detect("x.a").Id);
        Assert.AreSame(LanguageRegistry.PlainText, registry.Detect("x.b"));
        Assert.AreSame(LanguageRegistry.PlainText, registry.Detect("x.log"));
        Assert.AreSame(LanguageRegistry.PlainText, registry.Find("plaintext"));
        CollectionAssert.AreEqual(new[] { "beta", "plaintext" }, registry.Diagnostics.Select(d => d.Source).ToList());
    }
}
