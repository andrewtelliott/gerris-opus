using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>Required arguments are enforced, and every profile's denials match the tool catalog's scopes.</summary>
[TestClass]
public sealed class McpArgumentAndScopeTests
{
    [TestMethod]
    public async Task CallTool_MissingRequiredArgument_InvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var workspace = new Dictionary<string, object?> { ["workspaceId"] = "ws" };
        var cases = new (string Tool, Dictionary<string, object?> Args)[]
        {
            ("open_workspace", new()),
            ("close_workspace", new()),
            ("get_workspace_tree", new()),
            ("list_files", new()),
            ("get_file_info", workspace),
            ("create_file", workspace),
            ("create_directory", workspace),
            ("rename_path", new(workspace) { ["path"] = "a.txt" }),
            ("move_path", new(workspace) { ["source"] = "a.txt" }),
            ("copy_path", new(workspace) { ["source"] = "a.txt" }),
            ("delete_path", workspace),
        };

        foreach (var (tool, args) in cases)
        {
            var result = await client.CallToolAsync(tool, args, cancellationToken: cts.Token);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result), tool);
        }
    }

    [TestMethod]
    public async Task CallTool_EveryRequiredProperty_MissingNullOrWrongTypeIsInvalidArgumentAndChangesNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var before = Snapshot(temp.Root);
        var failures = new List<string>();

        // Enumerates the registry through the client, so tools added later are covered without edits here.
        foreach (var tool in await client.ListToolsAsync(cancellationToken: cts.Token))
        {
            if (!tool.JsonSchema.TryGetProperty("required", out var requiredNames))
            {
                continue;
            }

            var properties = tool.JsonSchema.GetProperty("properties");
            var required = requiredNames.EnumerateArray().Select(name => name.GetString()!).ToArray();
            foreach (var target in required)
            {
                var wrong = TypeOf(properties.GetProperty(target)) == "string" ? (object)1 : "wrong";
                var variants = new (string Name, bool Present, object? Value)[]
                {
                    ("missing", false, null),
                    ("null", true, null),
                    ("wrongType", true, wrong),
                };

                // A property without a declared type (the value of set_setting) takes any JSON value: it only has to be there.
                var anyValue = !properties.GetProperty(target).EnumerateObject().Any();
                foreach (var (name, present, value) in anyValue ? variants[..1] : variants)
                {
                    var args = new Dictionary<string, object?>();
                    foreach (var other in required.Where(other => other != target))
                    {
                        args[other] = Placeholder(properties.GetProperty(other));
                    }

                    if (present)
                    {
                        args[target] = value;
                    }

                    var label = $"{tool.Name}.{target} {name}";
                    var result = await client.CallToolAsync(tool.Name, args, cancellationToken: cts.Token);
                    var code = McpTestHost.CodeOf(result);
                    if (result.IsError != true || code != ErrorCodes.InvalidArgument)
                    {
                        failures.Add($"{label}: expected invalid_argument, got {code ?? "success"}");
                    }

                    if (Snapshot(temp.Root) != before)
                    {
                        failures.Add($"{label}: the workspace changed");
                    }
                }
            }
        }

        Assert.IsEmpty(failures, string.Join("\n", failures));
    }

    private static string? TypeOf(JsonElement property) =>
        property.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    private static object Placeholder(JsonElement property) => TypeOf(property) switch
    {
        "integer" or "number" => 0,
        "boolean" => false,
        "array" => Array.Empty<object>(),
        "object" => new Dictionary<string, object?>(),
        _ => "x",
    };

    /// <summary>Every file and directory under <paramref name="root"/> with its text, sorted, so equal states compare equal.</summary>
    private static string Snapshot(string root) =>
        string.Join("\n", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Directory.Exists(path)
                ? $"dir {Path.GetRelativePath(root, path)}"
                : $"file {Path.GetRelativePath(root, path)}\n{File.ReadAllText(path)}"));

    [TestMethod]
    public async Task CallTool_EveryProfile_DenialMatchesCatalogScopes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);

        foreach (var profile in Enum.GetValues<McpProfile>())
        {
            var session = new McpSession(engine, new McpSessionOptions(temp.Root, profile));
            await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
            var scopes = McpProfiles.ScopesOf(profile);

            foreach (var tool in await client.ListToolsAsync(cancellationToken: cts.Token))
            {
                var result = await client.CallToolAsync(tool.Name, new Dictionary<string, object?>(), cancellationToken: cts.Token);
                var denied = result.IsError == true
                    && result.StructuredContent?.GetProperty("code").GetString() == ErrorCodes.PermissionDenied;

                Assert.AreEqual(!McpToolCatalog.IsAllowed(tool.Name, scopes), denied, $"{profile}/{tool.Name}");
            }
        }
    }
}
