using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gerris.Core.Paths;
using Gerris.Core.Security;
using Gerris.Headless;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Headless.Tests;

/// <summary>
/// G-324: every executable example in <c>docs/mcp.md</c> runs through the official MCP client against the real headless
/// host, once over STDIO and once over loopback HTTP. The block keys are documented in that file.
/// </summary>
[TestClass]
public sealed class McpDocExamplesTests
{
    private const string Prefix = "gerris-headless: MCP at ";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    private static readonly Regex JsonBlock = new("```json\\n(.*?)\\n```", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex JsoncBlock = new("```jsonc\\n(.*?)\\n```", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Stdio_DocExamples_PassAgainstRealHost() => await RunAsync(Transport.Stdio);

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Http_DocExamples_PassAgainstRealHost() => await RunAsync(Transport.Http);

    private enum Transport
    {
        Stdio,
        Http,
    }

    private static async Task RunAsync(Transport transport)
    {
        var examples = Examples();
        Assert.IsNotEmpty(examples, "docs/mcp.md has no executable examples.");

        using var workspace = TempWorkspace.Create();
        using var tokens = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        using var cts = new CancellationTokenSource(Limit);
        // The user grants trust in the desktop app; the store lives in the data directory the host reads. Commands in
        // the examples (run_tests) need that grant, so the test makes it in its own data directory.
        Assert.IsTrue(new WorkspaceTrustStore(Path.Combine(data.Root, "trust.json")).Grant(WorkspaceRoot.Open(workspace.Root).Value).IsSuccess);
        WriteDebugAdapterDefinition(data.Root);
        var captures = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        RunningHost? host = null;
        string? profile = null;
        try
        {
            for (var index = 0; index < examples.Count; index++)
            {
                var example = examples[index];
                var wanted = example.TryGetProperty("profile", out var named) ? named.GetString()! : "programmer";
                if (host is null || wanted != profile)
                {
                    if (host is not null)
                    {
                        await host.DisposeAsync();
                    }

                    host = await RunningHost.StartAsync(transport, workspace.Root, data.Root, tokens.Root, wanted, cts.Token);
                    profile = wanted;
                }

                await ExecuteAsync(host.Client, example, index + 1, captures, cts.Token);
            }
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Writes the language definition in the document's <c>jsonc</c> block into the data directory, with its debug adapter
    /// replaced by the fake debug adapter in its <c>dap:</c> mode. The reader's real adapter is never run by the test.
    /// </summary>
    private static void WriteDebugAdapterDefinition(string dataRoot)
    {
        var match = JsoncBlock.Match(File.ReadAllText(DocPath()));
        Assert.IsTrue(match.Success, "docs/mcp.md has no debug adapter definition.");
        var definition = JsonNode.Parse(match.Groups[1].Value)!.AsObject();
        var adapter = definition["debugAdapter"]!.AsObject();
        adapter["command"] = FakeProcess.ExecutablePath;
        adapter["args"] = new JsonArray("dap:demo-output");
        Directory.CreateDirectory(Path.Combine(dataRoot, "languages"));
        File.WriteAllText(Path.Combine(dataRoot, "languages", "demo.json"), definition.ToJsonString());
    }

    /// <summary>Every fenced <c>json</c> block of the document, parsed; the test asserts the document has examples.</summary>
    private static List<JsonElement> Examples()
    {
        var text = File.ReadAllText(DocPath());
        var examples = new List<JsonElement>();
        foreach (Match match in JsonBlock.Matches(text))
        {
            using var document = JsonDocument.Parse(match.Groups[1].Value);
            examples.Add(document.RootElement.Clone());
        }

        return examples;
    }

    private static async Task ExecuteAsync(McpClient client, JsonElement example, int number, Dictionary<string, JsonElement> captures, CancellationToken cancellationToken)
    {
        var tool = example.GetProperty("tool").GetString()!;
        var label = $"example {number} ({tool})";
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (example.TryGetProperty("arguments", out var values))
        {
            foreach (var property in values.EnumerateObject())
            {
                arguments[property.Name] = Substitute(property.Value, captures, label);
            }
        }

        var result = await client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken);
        if (example.TryGetProperty("pollWhile", out var poll))
        {
            var field = poll.EnumerateObject().Single();
            while (result.IsError != true && Same(Resolve(Structured(result, label), field.Name, label), field.Value))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                result = await client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken);
            }
        }

        if (example.TryGetProperty("expectError", out var code))
        {
            Assert.IsTrue(result.IsError == true, $"{label} succeeded but an error was expected.");
            Assert.AreEqual(code.GetString(), Structured(result, label).GetProperty("code").GetString(), $"{label} returned another error code.");
            CheckExpect(example, Structured(result, label), label);
            return;
        }

        Assert.IsTrue(result.IsError != true, $"{label} failed: {ErrorText(result)}");
        var structured = Structured(result, label);
        CheckExpect(example, structured, label);

        if (example.TryGetProperty("capture", out var capture))
        {
            foreach (var property in capture.EnumerateObject())
            {
                captures[property.Name] = Resolve(structured, property.Value.GetString()!, label).Clone();
            }
        }
    }

    /// <summary>A top-level argument whose value is exactly <c>$name</c> takes the captured value; any other value is sent as written.</summary>
    private static JsonElement Substitute(JsonElement value, Dictionary<string, JsonElement> captures, string label)
    {
        if (value.ValueKind != JsonValueKind.String || !value.GetString()!.StartsWith('$'))
        {
            return value.Clone();
        }

        var name = value.GetString()![1..];
        return captures.TryGetValue(name, out var captured) ? captured : throw new InvalidOperationException($"{label}: no value captured for ${name}.");
    }

    /// <summary>Asserts each documented <c>expect</c> value against the structured result (a success or an error object).</summary>
    private static void CheckExpect(JsonElement example, JsonElement structured, string label)
    {
        if (!example.TryGetProperty("expect", out var expected))
        {
            return;
        }

        foreach (var property in expected.EnumerateObject())
        {
            Assert.IsTrue(Same(Resolve(structured, property.Name, label), property.Value), $"{label}: {property.Name} differs from the documented value.");
        }
    }

    /// <summary>Follows a dotted path; a numeric segment indexes an array.</summary>
    private static JsonElement Resolve(JsonElement root, string path, string label)
    {
        var current = root;
        foreach (var segment in path.Split('.'))
        {
            var found = current.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index) && index < current.GetArrayLength()
                ? current[index]
                : current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var property)
                    ? property
                    : throw new InvalidOperationException($"{label}: the result has no {path}.");
            current = found;
        }

        return current;
    }

    private static bool Same(JsonElement actual, JsonElement expected) => (actual.ValueKind, expected.ValueKind) switch
    {
        (JsonValueKind.String, JsonValueKind.String) => actual.GetString() == expected.GetString(),
        (JsonValueKind.Number, JsonValueKind.Number) => actual.GetDecimal() == expected.GetDecimal(),
        (JsonValueKind.True or JsonValueKind.False, JsonValueKind.True or JsonValueKind.False) => actual.GetBoolean() == expected.GetBoolean(),
        _ => actual.GetRawText() == expected.GetRawText(),
    };

    private static JsonElement Structured(CallToolResult result, string label) =>
        result.StructuredContent ?? throw new InvalidOperationException($"{label}: the result has no structured content.");

    private static string ErrorText(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string DocPath([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "docs", "mcp.md"));

    /// <summary>One host process and the official client connected to it, over one transport.</summary>
    private sealed class RunningHost : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly HttpClient? _http;

        private RunningHost(Process process, McpClient client, HttpClient? http)
        {
            _process = process;
            Client = client;
            _http = http;
        }

        public McpClient Client { get; }

        public static async Task<RunningHost> StartAsync(Transport transport, string workspace, string dataRoot, string tokenRoot, string profile, CancellationToken cancellationToken)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
            info.ArgumentList.Add("--workspace");
            info.ArgumentList.Add(workspace);
            info.ArgumentList.Add("--profile");
            info.ArgumentList.Add(profile);
            info.ArgumentList.Add("--data-dir");
            info.ArgumentList.Add(dataRoot);

            if (transport == Transport.Stdio)
            {
                info.ArgumentList.Add("--stdio");
                var process = Process.Start(info) ?? throw new InvalidOperationException("The host process did not start.");
                var client = await McpClient.CreateAsync(
                    new StreamClientTransport(process.StandardInput.BaseStream, process.StandardOutput.BaseStream),
                    null,
                    null,
                    cancellationToken);
                return new RunningHost(process, client, null);
            }

            var tokenPath = Path.Combine(tokenRoot, Guid.NewGuid().ToString("N"));
            info.ArgumentList.Add("--http");
            info.ArgumentList.Add("--token-file");
            info.ArgumentList.Add(tokenPath);
            var http = Process.Start(info) ?? throw new InvalidOperationException("The host process did not start.");
            var endpoint = await ReadEndpointAsync(http, cancellationToken);
            var httpClient = new HttpClient();
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(tokenPath));
            var mcp = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions { Endpoint = endpoint }, httpClient),
                null,
                null,
                cancellationToken);
            return new RunningHost(http, mcp, httpClient);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            _http?.Dispose();
            if (!_process.HasExited)
            {
                // SIGTERM is the graceful path: the host exits 0 and removes its token file.
                var kill = new ProcessStartInfo("kill") { UseShellExecute = false, CreateNoWindow = true };
                kill.ArgumentList.Add("-TERM");
                kill.ArgumentList.Add(_process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var signal = Process.Start(kill);
                signal?.WaitForExit();
            }

            await _process.WaitForExitAsync(CancellationToken.None);
            _process.Dispose();
        }

        private static async Task<Uri> ReadEndpointAsync(Process host, CancellationToken cancellationToken)
        {
            while (await host.StandardError.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    return new Uri(line[Prefix.Length..]);
                }
            }

            throw new InvalidOperationException("The host exited before it reported its endpoint.");
        }
    }
}
