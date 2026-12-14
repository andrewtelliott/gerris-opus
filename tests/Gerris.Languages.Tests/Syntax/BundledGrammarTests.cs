using System.Text.Json;
using System.Xml.Linq;
using Gerris.Languages.Definitions;
using Gerris.Languages.Syntax;
using Gerris.Platform.Native;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>
/// G-099: the grammar allowlist in the root Directory.Build.targets, the native libraries in the build output, the
/// generated deps.json and the shipped language definitions agree with each other.
/// </summary>
[TestClass]
public sealed class BundledGrammarTests
{
    private static readonly string[] TargetRuntimes = ["osx-arm64", "win-arm64", "win-x64"];

    private static readonly string[] Allowlist = XDocument.Load(Path.Combine(RepoPaths.Root, "Directory.Build.targets"))
        .Descendants("GerrisTreeSitterGrammar")
        .SelectMany(e => e.Attribute("Include")!.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Order(StringComparer.Ordinal)
        .ToArray();

    public static IEnumerable<object[]> AllowedGrammars => Allowlist.Select(g => new object[] { g });

    [TestMethod]
    [DynamicData(nameof(AllowedGrammars))]
    public void Acquire_EveryAllowlistedGrammar_LoadsFromTheBuildOutput(string grammar)
    {
        var store = new GrammarStore();

        using var lease = store.Acquire(grammar).Value;

        Assert.IsGreaterThan(0, lease.Language.Symbols.Count);
        Assert.IsGreaterThan(0u, lease.Language.AbiVersion);
    }

    [TestMethod]
    public void ShippedDefinitions_NameOnlyAllowlistedGrammars()
    {
        var registry = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);
        var store = new GrammarStore();

        foreach (var language in registry.Languages.Where(l => l.Grammar is not null))
        {
            Assert.Contains(language.Grammar!, Allowlist, $"'{language.Id}' names grammar '{language.Grammar}', which Directory.Build.targets does not bundle.");
            var lease = store.Acquire(language.Grammar!);
            Assert.IsTrue(lease.IsSuccess, $"{language.Id}: {lease}");
            lease.Value.Dispose();
        }
    }

    [TestMethod]
    public void BuildOutput_ContainsExactlyTheAllowlistedNativesForTheTargetRuntimes()
    {
        var runtimes = Path.Combine(AppContext.BaseDirectory, "runtimes");
        var expected = Allowlist.Select(g => "tree-sitter-" + g).Append("tree-sitter").Order(StringComparer.Ordinal).ToList();
        var withTreeSitter = Directory.GetDirectories(runtimes)
            .Where(d => Directory.Exists(Path.Combine(d, "native")) && Directory.EnumerateFiles(Path.Combine(d, "native"), "*tree-sitter*").Any())
            .Select(d => Path.GetFileName(d)!)
            .Order(StringComparer.Ordinal)
            .ToList();

        CollectionAssert.AreEqual(TargetRuntimes, withTreeSitter);
        foreach (var rid in TargetRuntimes)
        {
            var target = RuntimeTarget.Parse(rid);
            var present = Directory.EnumerateFiles(Path.Combine(runtimes, rid, "native"), "*tree-sitter*")
                .Select(f => Path.GetFileName(f))
                .Order(StringComparer.Ordinal)
                .ToList();
            CollectionAssert.AreEqual(expected.Select(target.FileName).Order(StringComparer.Ordinal).ToList(), present, rid);
        }
    }

    [TestMethod]
    public void DepsFile_ListsOnlyNativeLibrariesThatAreInTheOutput()
    {
        using var deps = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Gerris.Languages.Tests.deps.json")));
        var listed = new List<string>();
        foreach (var target in deps.RootElement.GetProperty("targets").EnumerateObject())
        {
            foreach (var library in target.Value.EnumerateObject())
            {
                if (library.Value.TryGetProperty("runtimeTargets", out var runtimeTargets))
                {
                    listed.AddRange(runtimeTargets.EnumerateObject().Select(asset => asset.Name).Where(name => name.Contains("tree-sitter", StringComparison.Ordinal)));
                }
            }
        }

        Assert.HasCount(TargetRuntimes.Length * (Allowlist.Length + 1), listed);
        foreach (var asset in listed)
        {
            Assert.IsTrue(File.Exists(Path.Combine(AppContext.BaseDirectory, asset)), $"deps.json lists '{asset}', which is not in the output.");
        }
    }
}
