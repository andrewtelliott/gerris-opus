using System.Buffers;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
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
    internal const string UpdateVariable = "GERRIS_UPDATE_MCP_MANIFEST";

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

    [TestMethod]
    public void Registry_EveryImplementedTool_DeclaresResultContract()
    {
        var undeclared = McpToolTable.CreateRegistry().ResultContracts().Where(entry => entry.ResultContract is null).Select(entry => entry.Name).ToList();

        CollectionAssert.AreEqual(Array.Empty<string>(), undeclared, "These tools have no result contract, so their result shape is not pinned.");
    }

    /// <summary>Builds the manifest text: catalog order by name, LF line endings, one trailing newline.</summary>
    internal static string Generate()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Full);
        var registry = McpToolTable.CreateRegistry();
        var implemented = registry.ListTools(session).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var contracts = registry.ResultContracts().ToDictionary(entry => entry.Name, entry => entry.ResultContract, StringComparer.Ordinal);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("tools");
            foreach (var info in McpToolCatalog.All.OrderBy(tool => tool.Name, StringComparer.Ordinal))
            {
                var tool = implemented.GetValueOrDefault(info.Name);
                WriteEntry(writer, info, tool, tool is null ? null : contracts[info.Name]);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    private static void WriteEntry(Utf8JsonWriter writer, McpToolInfo info, Tool? tool, JsonTypeInfo? contract)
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
            WriteResult(writer, contract);
        }

        writer.WriteEndObject();
    }

    /// <summary>Writes the result shape: each top-level property's JSON name, JSON type and nullability; null when no contract is declared.</summary>
    private static void WriteResult(Utf8JsonWriter writer, JsonTypeInfo? contract)
    {
        if (contract is null)
        {
            writer.WriteNull("result");
            return;
        }

        writer.WriteStartObject("result");
        writer.WriteStartArray("properties");
        var members = contract.Type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var property in contract.Properties)
        {
            var member = members.Single(candidate => candidate.Name == property.Name || JsonNamingPolicy.CamelCase.ConvertName(candidate.Name) == property.Name);
            writer.WriteStartObject();
            writer.WriteString("name", property.Name);
            writer.WriteString("type", JsonTypeName(property.PropertyType));
            writer.WriteBoolean("nullable", IsNullable(member));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static string JsonTypeName(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(string))
        {
            return "string";
        }

        if (underlying == typeof(bool))
        {
            return "boolean";
        }

        if (underlying.IsPrimitive || underlying == typeof(decimal))
        {
            return "number";
        }

        return typeof(IEnumerable).IsAssignableFrom(underlying) ? "array" : "object";
    }

    private static bool IsNullable(PropertyInfo property)
    {
        if (property.PropertyType.IsValueType)
        {
            return Nullable.GetUnderlyingType(property.PropertyType) is not null;
        }

        return new NullabilityInfoContext().Create(property).WriteState == NullabilityState.Nullable;
    }

    private static string CommittedPath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "Manifests", "mcp-tools.json");
}
