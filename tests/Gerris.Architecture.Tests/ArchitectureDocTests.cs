using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>Checks docs/architecture.md against the project files and the engine's public properties.</summary>
[TestClass]
public sealed class ArchitectureDocTests
{
    private static readonly Regex NodePattern = new(@"^\s*(\w+)\[""([^""]+)""\]\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex EdgePattern = new(@"^\s*(\w+) --> (\w+)\s*$", RegexOptions.CultureInvariant);

    [TestMethod]
    public void ArchitectureDoc_DependencyDiagram_MatchesProjectReferences()
    {
        var (nodes, edges) = ParseDiagram(File.ReadAllText(DocPath));

        var projects = Directory.GetFiles(Path.Combine(RepoPaths.Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetFileNameWithoutExtension(p), p => p, StringComparer.Ordinal);
        CollectionAssert.AreEquivalent(projects.Keys.ToList(), nodes.Values.ToList(), "diagram nodes must be exactly the src/ projects");

        var referenced = new HashSet<(string From, string To)>();
        foreach (var (name, path) in projects)
        {
            foreach (var include in XDocument.Load(path).Descendants("ProjectReference").Select(e => e.Attribute("Include")!.Value))
            {
                referenced.Add((name, Path.GetFileNameWithoutExtension(include.Replace('\\', '/'))));
            }
        }

        var diagram = edges.Select(e => (From: nodes[e.From], To: nodes[e.To])).ToHashSet();
        CollectionAssert.AreEquivalent(referenced.ToList(), diagram.ToList(), "diagram edges must match ProjectReference items");
    }

    [TestMethod]
    public void ArchitectureDoc_EngineServices_EveryPublicPropertyIsListed()
    {
        var doc = File.ReadAllText(DocPath);
        var properties = typeof(GerrisEngine).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name);

        var missing = properties.Where(name => !doc.Contains($"| `{name}` |", StringComparison.Ordinal)).ToList();
        Assert.IsEmpty(missing, $"GerrisEngine properties missing from the ownership table: {string.Join(", ", missing)}");
    }

    private static string DocPath => Path.Combine(RepoPaths.Root, "docs", "architecture.md");

    private static (Dictionary<string, string> Nodes, List<(string From, string To)> Edges) ParseDiagram(string markdown)
    {
        var start = markdown.IndexOf("```mermaid", StringComparison.Ordinal);
        Assert.AreNotEqual(-1, start, "docs/architecture.md must contain a mermaid diagram");
        var body = markdown[(start + "```mermaid".Length)..];
        body = body[..body.IndexOf("```", StringComparison.Ordinal)];

        var nodes = new Dictionary<string, string>(StringComparer.Ordinal);
        var edges = new List<(string From, string To)>();
        foreach (var line in body.Split('\n'))
        {
            if (NodePattern.Match(line) is { Success: true } node)
            {
                nodes[node.Groups[1].Value] = node.Groups[2].Value;
            }
            else if (EdgePattern.Match(line) is { Success: true } edge)
            {
                edges.Add((edge.Groups[1].Value, edge.Groups[2].Value));
            }
        }

        return (nodes, edges);
    }
}
