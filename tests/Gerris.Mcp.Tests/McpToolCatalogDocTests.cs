using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-324: <c>docs/mcp-tools.md</c> is rendered from the same generated manifest that <see cref="McpToolManifestTests"/>
/// guards, so the tool table a client reads is the registry and catalog as they are. Set
/// <see cref="McpToolManifestTests.UpdateVariable"/> to <c>1</c> to rewrite the committed file.
/// </summary>
[TestClass]
public sealed class McpToolCatalogDocTests
{
    [TestMethod]
    public void CatalogDoc_CommittedFile_MatchesRegistryAndCatalog()
    {
        var path = DocPath();
        var generated = Render(McpToolManifestTests.Generate());
        if (Environment.GetEnvironmentVariable(McpToolManifestTests.UpdateVariable) == "1")
        {
            File.WriteAllText(path, generated);
        }

        var committed = File.ReadAllText(path).ReplaceLineEndings("\n");

        Assert.AreEqual(generated, committed, $"docs/mcp-tools.md is stale. Run with {McpToolManifestTests.UpdateVariable}=1 to regenerate it.");
    }

    /// <summary>Renders the manifest as one table, in the manifest's order (by name). Pending entries are not available.</summary>
    internal static string Render(string manifestJson)
    {
        using var document = JsonDocument.Parse(manifestJson);
        var text = new StringBuilder();
        text.Append("# MCP tool catalog\n\n");
        text.Append("Generated from the tool registry and the catalog. Do not edit by hand; see `docs/mcp.md` for setup and profiles.\n\n");
        text.Append("| Tool | Kind | Status | Scopes | Required arguments | Result fields | Hints | Backlog | Description |\n");
        text.Append("| --- | --- | --- | --- | --- | --- | --- | --- | --- |\n");
        foreach (var entry in document.RootElement.GetProperty("tools").EnumerateArray())
        {
            var status = entry.GetProperty("status").GetString() switch
            {
                "implemented" => "available",
                "pending" => "not available",
                _ => "resource",
            };
            text.Append("| `").Append(entry.GetProperty("name").GetString()).Append("` | ")
                .Append(entry.GetProperty("kind").GetString()).Append(" | ")
                .Append(status).Append(" | ")
                .Append(Join(entry.GetProperty("scopes"))).Append(" | ")
                .Append(entry.TryGetProperty("required", out var required) ? Join(required) : "-").Append(" | ")
                .Append(ResultFields(entry)).Append(" | ")
                .Append(Join(entry.GetProperty("hints"))).Append(" | ")
                .Append(entry.GetProperty("backlogTask").GetString()).Append(" | ")
                .Append(entry.GetProperty("description").GetString()!.Replace("|", "\\|", StringComparison.Ordinal)).Append(" |\n");
        }

        return text.ToString();
    }

    private static string Join(JsonElement values)
    {
        var items = values.EnumerateArray().Select(value => value.GetString()!).ToList();
        return items.Count == 0 ? "-" : string.Join(", ", items);
    }

    private static string ResultFields(JsonElement entry)
    {
        if (!entry.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            return "-";
        }

        var names = result.GetProperty("properties").EnumerateArray().Select(property => property.GetProperty("name").GetString()!).ToList();
        return names.Count == 0 ? "-" : string.Join(", ", names);
    }

    private static string DocPath([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "docs", "mcp-tools.md"));
}
