using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// Regression guard for the MCP tool surface. <c>Manifests/mcp-tools.json</c> records, for every catalog entry, its
/// kind, status (implemented, pending or resource), backlog task, scopes, hints and, when implemented, its input schema
/// and required fields. The test fails when the committed file differs from what the catalog and registry produce.
/// Set <c>GERRIS_UPDATE_MCP_MANIFEST=1</c> to rewrite the committed file from the code.
/// </summary>
[TestClass]
public sealed class McpToolManifestTests
{
    private const string UpdateVariable = "GERRIS_UPDATE_MCP_MANIFEST";

    private static readonly McpScopes[] ScopeFlags = [McpScopes.Read, McpScopes.Edit, McpScopes.Debug, McpScopes.Execute, McpScopes.Configure];
    private static readonly McpToolHints[] HintFlags = [McpToolHints.ReadOnly, McpToolHints.Destructive, McpToolHints.Idempotent, McpToolHints.OpenWorld];

    [TestMethod]
    public void Manifest_CommittedFile_MatchesCatalogAndRegistry()
    {
        var path = CommittedPath();
        var generated = Generate();
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            File.WriteAllText(path, generated);
        }

        var committed = File.ReadAllText(path).ReplaceLineEndings("\n");

        Assert.AreEqual(generated, committed, $"The committed manifest is stale. Run with {UpdateVariable}=1 to regenerate it.");
    }

    [TestMethod]
    public void Manifest_Entries_ListEveryCatalogToolExactlyOnce()
    {
        using var document = JsonDocument.Parse(Generate());
        var names = document.RootElement.GetProperty("tools").EnumerateArray().Select(entry => entry.GetProperty("name").GetString()!).ToList();

        Assert.AreEqual(names.Count, names.Distinct(StringComparer.Ordinal).Count(), "A tool is listed more than once.");
        CollectionAssert.AreEquivalent(McpToolCatalog.All.Select(tool => tool.Name).ToList(), names, "The manifest and the catalog name different tools.");
    }

    /// <summary>Builds the manifest text: catalog order by name, LF line endings, one trailing newline.</summary>
    private static string Generate()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Full);
        var implemented = McpToolTable.CreateRegistry().ListTools(session).ToDictionary(tool => tool.Name, StringComparer.Ordinal);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("tools");
            foreach (var info in McpToolCatalog.All.OrderBy(tool => tool.Name, StringComparer.Ordinal))
            {
                WriteEntry(writer, info, implemented.TryGetValue(info.Name, out var tool) ? tool : null);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    private static void WriteEntry(Utf8JsonWriter writer, McpToolInfo info, Tool? tool)
    {
        writer.WriteStartObject();
        writer.WriteString("name", info.Name);
        writer.WriteString("kind", info.Kind == McpEntryKind.Tool ? "tool" : "resource");
        writer.WriteString("status", info.Kind == McpEntryKind.Resource ? "resource" : tool is null ? "pending" : "implemented");
        writer.WriteString("backlogTask", info.BacklogTask);
        writer.WriteString("description", info.Description);

        writer.WriteStartArray("scopes");
        foreach (var flag in ScopeFlags.Where(flag => (info.RequiredScopes & flag) == flag))
        {
            writer.WriteStringValue(flag.ToString());
        }

        writer.WriteEndArray();

        writer.WriteStartArray("hints");
        foreach (var flag in HintFlags.Where(flag => info.Hints.HasFlag(flag)))
        {
            writer.WriteStringValue(flag.ToString());
        }

        writer.WriteEndArray();

        if (tool is not null)
        {
            writer.WritePropertyName("inputSchema");
            tool.InputSchema.WriteTo(writer);
            writer.WriteStartArray("required");
            if (tool.InputSchema.TryGetProperty("required", out var required))
            {
                foreach (var field in required.EnumerateArray())
                {
                    writer.WriteStringValue(field.GetString());
                }
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static string CommittedPath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "Manifests", "mcp-tools.json");
}
