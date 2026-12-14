using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Paths;

/// <summary>G-017: canonical workspace-relative paths and document identity under platform case rules.</summary>
[TestClass]
public sealed class DocumentIdTests
{
    public static IEnumerable<object[]> AllRules => [[nameof(PathRules.Windows)], [nameof(PathRules.MacOS)], [nameof(PathRules.Linux)]];

    [TestMethod]
    [DynamicData(nameof(AllRules))]
    public void For_SyntacticallyEquivalentSpellings_ResolveToSameIdAndCanonicalPath(string rulesName)
    {
        var rules = Rules(rulesName);
        string[] spellings = ["src/app/Main.cs", "./src/app/Main.cs", "src//app/./Main.cs", "src/lib/../app/Main.cs", "src/app/Main.cs/"];

        var ids = spellings.Select(s => DocumentId.For(s, rules)).ToList();

        Assert.IsTrue(ids.All(id => id == ids[0]), string.Join(" | ", ids.Select(i => i.Key)));
        Assert.IsTrue(ids.All(id => id.Path.Value == "src/app/Main.cs"));
    }

    [TestMethod]
    public void For_BackslashSeparators_EquivalentOnWindowsButALiteralCharacterElsewhere()
    {
        Assert.AreEqual(DocumentId.For("src/app/Main.cs", PathRules.Windows), DocumentId.For(@"src\app\Main.cs", PathRules.Windows));
        Assert.AreNotEqual(DocumentId.For("src/app/Main.cs", PathRules.MacOS), DocumentId.For(@"src\app\Main.cs", PathRules.MacOS));
        Assert.AreEqual(@"src\app\Main.cs", WorkspacePath.Parse(@"src\app\Main.cs", PathRules.Linux).Value);
    }

    [TestMethod]
    public void For_DifferentLetterCase_SameFileOnlyOnCaseInsensitiveRules()
    {
        Assert.AreEqual(DocumentId.For("Src/Main.CS", PathRules.Windows), DocumentId.For("src/main.cs", PathRules.Windows));
        Assert.AreEqual(DocumentId.For("Src/Main.CS", PathRules.MacOS), DocumentId.For("src/main.cs", PathRules.MacOS));
        Assert.AreNotEqual(DocumentId.For("Src/Main.CS", PathRules.Linux), DocumentId.For("src/main.cs", PathRules.Linux));
    }

    [TestMethod]
    public void For_NfcAndNfdSpellings_SameFileOnlyWhereFileSystemNormalizes()
    {
        var nfc = "docs/caf\u00e9.md";
        var nfd = "docs/cafe\u0301.md";
        Assert.AreNotEqual(nfc, nfd);

        Assert.AreEqual(DocumentId.For(nfc, PathRules.MacOS), DocumentId.For(nfd, PathRules.MacOS));
        Assert.AreNotEqual(DocumentId.For(nfc, PathRules.Windows), DocumentId.For(nfd, PathRules.Windows));
        Assert.AreNotEqual(DocumentId.For(nfc, PathRules.Linux), DocumentId.For(nfd, PathRules.Linux));
        Assert.AreEqual(nfd, DocumentId.For(nfd, PathRules.MacOS).Path.Value, "Display form must be preserved.");
    }

    [TestMethod]
    [DynamicData(nameof(AllRules))]
    public void For_DifferentFiles_StayDistinct(string rulesName)
    {
        var rules = Rules(rulesName);
        string[] paths = ["a/b.cs", "a/c.cs", "a.b/cs", "a/b.cs.bak", "ab/c.cs", "a/b/c.cs", "b.cs", "a"];

        var keys = paths.Select(p => DocumentId.For(p, rules).Key).ToList();

        Assert.HasCount(paths.Length, keys.Distinct(StringComparer.Ordinal).ToList());
    }

    [TestMethod]
    [DataRow("../outside.cs")]
    [DataRow("src/../../outside.cs")]
    [DataRow("/etc/passwd")]
    [DataRow("a\0b")]
    public void TryParse_RootedEscapingOrNulPaths_AreRejected(string input)
    {
        Assert.IsFalse(WorkspacePath.TryParse(input, PathRules.MacOS, out _, out var error));
        Assert.IsNotNull(error);
    }

    [TestMethod]
    [DataRow(@"C:\Windows\win.ini")]
    [DataRow(@"\\server\share\file")]
    [DataRow("bad|name.cs")]
    [DataRow("trailing-dot.")]
    public void TryParse_WindowsRootedOrInvalidNames_AreRejectedUnderWindowsRules(string input)
    {
        Assert.IsFalse(WorkspacePath.TryParse(input, PathRules.Windows, out _, out _));
    }

    [TestMethod]
    public void IsWithin_SiblingWithSharedPrefix_IsNotWithinDirectory()
    {
        var dir = WorkspacePath.Parse("src/app", PathRules.Linux);

        Assert.IsTrue(WorkspacePath.Parse("src/app/x.cs", PathRules.Linux).IsWithin(dir, PathRules.Linux));
        Assert.IsTrue(dir.IsWithin(dir, PathRules.Linux));
        Assert.IsFalse(WorkspacePath.Parse("src/app2/x.cs", PathRules.Linux).IsWithin(dir, PathRules.Linux));
        Assert.IsTrue(WorkspacePath.Parse("SRC/App/x.cs", PathRules.MacOS).IsWithin(dir, PathRules.MacOS));
    }

    [TestMethod]
    public void For_OnCurrentFileSystem_DefaultRulesAgreeWithActualFileIdentity()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("Folder/Readme.MD", "x");
        var other = workspace.PathOf("folder/readme.md");
        var sameOnDisk = File.Exists(other);

        var sameId = DocumentId.For("Folder/Readme.MD", PathRules.Default) == DocumentId.For("folder/readme.md", PathRules.Default);

        Assert.AreEqual(sameOnDisk, sameId, $"Default rules ({PathRules.Default.Case}) disagree with the temp volume's behaviour.");
    }

    private static PathRules Rules(string name) => name switch
    {
        nameof(PathRules.Windows) => PathRules.Windows,
        nameof(PathRules.MacOS) => PathRules.MacOS,
        _ => PathRules.Linux,
    };
}
