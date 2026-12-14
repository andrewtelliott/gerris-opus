using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-058: exclusion patterns hide build artifacts and dependency trees from listings, never from explicit opens.</summary>
[TestClass]
public sealed class IgnoreRulesTests
{
    [TestMethod]
    [DataRow("node_modules", true, true)]
    [DataRow("web/app/node_modules/react/index.js", false, true)]
    [DataRow("src/App/bin", true, true)]
    [DataRow("src/App/obj/Debug/App.dll", false, true)]
    [DataRow(".git/HEAD", false, true)]
    [DataRow("binary.txt", false, false)]
    [DataRow("objection.cs", false, false)]
    [DataRow("scripts/bin", false, false)]
    [DataRow("src/Program.cs", false, false)]
    public void Default_ExcludesBuildOutputDependenciesAndVcsOnly(string path, bool isDirectory, bool excluded)
    {
        var rules = IgnoreRules.Default(PathRules.Linux);

        Assert.AreEqual(excluded, rules.IsExcluded(P(path), isDirectory));
    }

    [TestMethod]
    public void Create_AnchoredGlobAndCommentPatterns_FollowGitignoreSubset()
    {
        var rules = IgnoreRules.Create(["# generated code", "", "src/generated/", "*.min.js", "**/temp/**", "/dist", "docs/*.tmp"], PathRules.Linux);

        Assert.IsTrue(rules.IsExcluded(P("src/generated"), isDirectory: true));
        Assert.IsTrue(rules.IsExcluded(P("src/generated/a/b.cs"), isDirectory: false));
        Assert.IsFalse(rules.IsExcluded(P("lib/src/generated/x.cs"), isDirectory: false), "Anchored patterns match from the root only.");
        Assert.IsTrue(rules.IsExcluded(P("wwwroot/js/site.min.js"), isDirectory: false));
        Assert.IsFalse(rules.IsExcluded(P("wwwroot/js/site.js"), isDirectory: false));
        Assert.IsTrue(rules.IsExcluded(P("a/b/temp/c.txt"), isDirectory: false));
        Assert.IsTrue(rules.IsExcluded(P("dist/bundle.js"), isDirectory: false));
        Assert.IsFalse(rules.IsExcluded(P("app/dist/bundle.js"), isDirectory: false));
        Assert.IsTrue(rules.IsExcluded(P("docs/a.tmp"), isDirectory: false));
        Assert.IsFalse(rules.IsExcluded(P("docs/sub/a.tmp"), isDirectory: false), "'*' does not cross '/'.");
        Assert.HasCount(7, rules.Source);
    }

    [TestMethod]
    public void IsExcluded_CaseFollowsVolumeRules()
    {
        Assert.IsTrue(IgnoreRules.Default(PathRules.MacOS).IsExcluded(P("Node_Modules"), isDirectory: true));
        Assert.IsFalse(IgnoreRules.Default(PathRules.Linux).IsExcluded(P("Node_Modules"), isDirectory: true));
    }

    [TestMethod]
    public void IsExcluded_RegexMetacharactersInPatternsAreLiteral()
    {
        var rules = IgnoreRules.Create(["a+b(1).[x]"], PathRules.Linux);

        Assert.IsTrue(rules.IsExcluded(P("a+b(1).[x]"), isDirectory: false));
        Assert.IsFalse(rules.IsExcluded(P("aab1.x"), isDirectory: false));
    }

    [TestMethod]
    public void Listing_HidesExcludedEntries_ExplicitOpenStillWorks()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/node_modules/pkg/index.js", "module.exports = 1;");
        temp.WriteText("proj/src/App/bin/App.dll", "MZ");
        temp.WriteText("proj/src/App/obj/project.assets.json", "{}");
        temp.WriteText("proj/src/App/Program.cs", "class P {}");
        temp.WriteText("proj/README.md", "r");
        var service = new WorkspaceService();
        var workspace = service.Open(temp.PathOf("proj"), watch: false).Value;

        CollectionAssert.AreEqual(new[] { "src", "README.md" }, workspace.Files.ListDirectory(".").Value.Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "Program.cs" }, workspace.Files.ListDirectory("src/App").Value.Select(e => e.Name).ToArray());

        var opened = workspace.Documents.Open("node_modules/pkg/index.js");
        Assert.IsTrue(opened.IsSuccess, "Explicit opening inside an excluded tree must remain possible.");
        Assert.AreEqual("module.exports = 1;", opened.Value.Document.Snapshot.GetText());
        Assert.IsTrue(workspace.Files.GetMetadata("src/App/bin/App.dll").IsSuccess, "Explicit metadata lookups are not filtered.");
    }

    [TestMethod]
    public void Open_CustomPatterns_ReplaceDefaults()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/bin/tool.sh", "#!/bin/sh");
        temp.WriteText("proj/cache/x", "x");
        var workspace = new WorkspaceService().Open(temp.PathOf("proj"), exclude: ["cache/"], watch: false).Value;

        CollectionAssert.AreEqual(new[] { "bin" }, workspace.Files.ListDirectory(".").Value.Select(e => e.Name).ToArray());
    }

    private static WorkspacePath P(string path) => WorkspacePath.Parse(path, PathRules.Linux);
}
