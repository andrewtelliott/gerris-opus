using System.Text.Json;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-323: the provider table in <c>docs/install.md</c> must name the provider each language definition declares.</summary>
[TestClass]
public sealed class InstallDocTests
{
    private const string Start = "<!-- languages:start -->";
    private const string End = "<!-- languages:end -->";

    [TestMethod]
    public void InstallDoc_LanguageTable_HasOneRowPerDefinition()
    {
        var rows = ParseRows(File.ReadAllText(DocPath));
        var definitions = ReadDefinitions();

        CollectionAssert.AreEquivalent(definitions.Keys.ToList(), rows.Keys.ToList(), "docs/install.md rows must match the language definitions one to one.");
    }

    [TestMethod]
    public void InstallDoc_LanguageTable_ProviderMatchesDefinition()
    {
        var rows = ParseRows(File.ReadAllText(DocPath));
        foreach (var (id, expected) in ReadDefinitions())
        {
            Assert.AreEqual(expected, rows[id], $"docs/install.md provider for '{id}' differs from its definition.");
        }
    }

    /// <summary>The first cell of each row is the language id in backticks; the third is the provider cell.</summary>
    private static Dictionary<string, string> ParseRows(string markdown)
    {
        var start = markdown.IndexOf(Start, StringComparison.Ordinal);
        var end = markdown.IndexOf(End, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start, "docs/install.md is missing the languages markers.");

        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in markdown[start..end].Split('\n').Where(line => line.StartsWith("| `", StringComparison.Ordinal)))
        {
            var cells = line.Split('|')[1..^1].Select(cell => cell.Trim()).ToArray();
            var id = cells[0].Trim('`');
            Assert.IsTrue(rows.TryAdd(id, cells[2]), $"docs/install.md has two rows for '{id}'.");
        }

        return rows;
    }

    /// <summary>Maps each definition id to its provider cell: the command and arguments, or <c>none</c>.</summary>
    private static Dictionary<string, string> ReadDefinitions()
    {
        var directory = Path.Combine(RepoPaths.Root, "src", "Gerris.Languages", "Definitions", "Data");
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            var id = root.GetProperty("id").GetString()!;
            definitions[id] = root.TryGetProperty("languageServer", out var server)
                ? "`" + string.Join(' ', new[] { server.GetProperty("command").GetString()! }
                    .Concat(server.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()!))) + "`"
                : "none";
        }

        return definitions;
    }

    private static string DocPath => Path.Combine(RepoPaths.Root, "docs", "install.md");
}
