using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Feasibility.Tests;

/// <summary>G-010: official MCP C# SDK client against the headless prototype over STDIO and local HTTP.</summary>
[TestClass]
public sealed class McpFeasibilityTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task SdkClients_StdioAndHttp_ReadAndEditSameLiveBuffer_WithoutDesktopAssemblies()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var url = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdio = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "gerris-stdio",
            Command = RepoPaths.DotnetHost,
            Arguments = [RepoPaths.ProtoHeadlessDll, "--stdio", "--http", "--port", "0"],
            StandardErrorLines = line =>
            {
                if (line.StartsWith("GERRIS_MCP_HTTP ", StringComparison.Ordinal))
                {
                    url.TrySetResult(line["GERRIS_MCP_HTTP ".Length..]);
                }
            },
        });

        await using var stdioClient = await McpClient.CreateAsync(stdio, cancellationToken: ct);
        var endpoint = await url.Task.WaitAsync(ct);
        StringAssert.StartsWith(endpoint, "http://127.0.0.1:", "HTTP listener must bind to loopback only.");
        await using var httpClient = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Name = "gerris-http", Endpoint = new Uri(endpoint) }),
            cancellationToken: ct);

        var tools = (await stdioClient.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name).ToList();
        CollectionAssert.IsSubsetOf(new[] { "read_document", "apply_edit", "get_loaded_assemblies" }, tools);

        var initial = await Call<DocumentRead>(stdioClient, "read_document", new() { ["path"] = "src/demo.cs" }, ct);
        Assert.AreEqual(1, initial.Version);
        StringAssert.Contains(initial.Text, "😀", "Unsaved Unicode text must round-trip through MCP.");

        var offset = initial.Text.IndexOf("= 1;", StringComparison.Ordinal) + 2;
        var applied = await Call<EditResult>(httpClient, "apply_edit",
            new() { ["path"] = "src/demo.cs", ["expectedVersion"] = 1, ["offset"] = offset, ["length"] = 1, ["text"] = "42" }, ct);
        Assert.IsTrue(applied.Applied);
        Assert.AreEqual(2, applied.Version);

        var afterHttpEdit = await Call<DocumentRead>(stdioClient, "read_document", new() { ["path"] = "src/demo.cs" }, ct);
        Assert.AreEqual(initial.Text.Replace("= 1;", "= 42;", StringComparison.Ordinal), afterHttpEdit.Text, "STDIO client must see the HTTP edit (one live buffer).");
        Assert.AreEqual(2, afterHttpEdit.Version);

        var stale = await Call<EditResult>(stdioClient, "apply_edit",
            new() { ["path"] = "src/demo.cs", ["expectedVersion"] = 1, ["offset"] = 0, ["length"] = 0, ["text"] = "// stale" }, ct);
        Assert.IsFalse(stale.Applied);
        Assert.AreEqual("stale_version", stale.Error);
        var unchanged = await Call<DocumentRead>(httpClient, "read_document", new() { ["path"] = "src/demo.cs" }, ct);
        Assert.AreEqual(afterHttpEdit.Text, unchanged.Text);

        var assemblies = await Call<string[]>(httpClient, "get_loaded_assemblies", [], ct);
        var desktop = assemblies.Where(a => a.StartsWith("Avalonia", StringComparison.Ordinal) || a.Contains("Desktop", StringComparison.Ordinal)).ToList();
        Assert.IsEmpty(desktop, "Headless host loaded UI assemblies: " + string.Join(", ", desktop));
    }

    [TestMethod]
    public void HeadlessPrototype_DependencyManifest_HasNoAvaloniaReference()
    {
        var deps = File.ReadAllText(Path.ChangeExtension(RepoPaths.ProtoHeadlessDll, ".deps.json"));

        Assert.DoesNotContain("Avalonia", deps);
    }

    private static async Task<T> Call<T>(McpClient client, string tool, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
        Assert.IsFalse(result.IsError ?? false, $"{tool} returned an error: {Text(result)}");
        return JsonSerializer.Deserialize<T>(Text(result), Json)!;
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().First().Text;

    private sealed record DocumentRead(string Path, long Version, string Text);

    private sealed record EditResult(bool Applied, long Version, string? Error);
}

internal static class RepoPaths
{
    public static string Root { get; } = FindRoot();

    /// <summary>Build configuration of this test assembly (bin/&lt;Configuration&gt;/net10.0).</summary>
    public static string Configuration { get; } =
        new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Parent!.Name;

    public static string ProtoHeadlessDll =>
        Path.Combine(Root, "prototypes", "Gerris.Proto.Headless", "bin", Configuration, "net10.0", "Gerris.Proto.Headless.dll");

    public static string DotnetHost =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host
            ? host
            : Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? Path.Combine(Root, ".dotnet"), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Gerris.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (Gerris.slnx) not found.");
    }
}
