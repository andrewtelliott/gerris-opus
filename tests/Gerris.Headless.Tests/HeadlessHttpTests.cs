using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Gerris.Headless;
using Gerris.TestKit;
using ModelContextProtocol.Client;

namespace Gerris.Headless.Tests;

/// <summary>G-239: the loopback Streamable HTTP host with a bearer credential, driven as a real process.</summary>
[TestClass]
public sealed class HeadlessHttpTests
{
    private const string Prefix = "gerris-headless: MCP at ";

    [TestMethod]
    public async Task Http_ValidCredential_ClientListsTools()
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath);
        try
        {
            var endpoint = await ReadEndpointAsync(host, cts.Token);
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(tokenPath));

            await using var client = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions { Endpoint = endpoint }, http),
                null,
                null,
                cts.Token);

            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            CollectionAssert.Contains(tools.Select(tool => tool.Name).ToList(), "read_document");
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("Bearer 0000000000000000000000000000000000000000000000000000000000000000")]
    [DataRow("Basic dXNlcjpwYXNz")]
    public async Task Http_MissingOrWrongCredential_Returns401(string? authorization)
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath);
        try
        {
            var endpoint = await ReadEndpointAsync(host, cts.Token);
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            if (authorization is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            }

            using var response = await http.SendAsync(request, cts.Token);

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            CollectionAssert.Contains(response.Headers.WwwAuthenticate.Select(challenge => challenge.Scheme).ToList(), "Bearer");
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    [DataRow("Host", "evil.example")]
    [DataRow("Origin", "http://evil.example")]
    public async Task Http_ForeignHostOrOrigin_Returns403EvenWithValidCredential(string header, string value)
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath);
        try
        {
            var endpoint = await ReadEndpointAsync(host, cts.Token);
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + File.ReadAllText(tokenPath));
            if (header == "Host")
            {
                request.Headers.Host = value;
            }
            else
            {
                request.Headers.TryAddWithoutValidation(header, value);
            }

            using var response = await http.SendAsync(request, cts.Token);

            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Http_Listener_BindsLoopbackOnly()
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath);
        try
        {
            var endpoint = await ReadEndpointAsync(host, cts.Token);

            Assert.AreEqual("127.0.0.1", endpoint.Host);
            Assert.AreEqual("/mcp", endpoint.AbsolutePath);
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Http_TokenFile_IsOwnerOnlyAndNeverPrinted()
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath);
        string token;
        try
        {
            await ReadEndpointAsync(host, cts.Token);
            token = File.ReadAllText(tokenPath);
            if (!OperatingSystem.IsWindows())
            {
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(tokenPath));
            }

            Assert.AreEqual(64, token.Length, "a 256-bit credential is 64 hex characters");
        }
        finally
        {
            Stop(host);
        }

        await host.WaitForExitAsync(cts.Token);
        var output = await host.StandardOutput.ReadToEndAsync(cts.Token) + await host.StandardError.ReadToEndAsync(cts.Token);
        StringAssert.DoesNotMatch(output, new System.Text.RegularExpressions.Regex(token));
    }

    [TestMethod]
    public async Task Http_TokenFileAlreadyExists_ExitsOneAndKeepsTheFile()
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        File.WriteAllText(tokenPath, "existing");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath);
        try
        {
            await host.WaitForExitAsync(cts.Token);

            Assert.AreEqual(1, host.ExitCode);
            Assert.AreEqual("existing", File.ReadAllText(tokenPath));
        }
        finally
        {
            Stop(host);
        }
    }

    /// <summary>Starts the host on an ephemeral loopback port and writes its credential to <paramref name="tokenPath"/>.</summary>
    private static Process StartHost(string workspace, string tokenPath)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in new[] { "--workspace", workspace, "--profile", "readonly", "--http", "--token-file", tokenPath, "--port", "0" })
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("The host process did not start.");
    }

    /// <summary>Reads the endpoint the host prints on stderr once it is listening.</summary>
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

    private static void Stop(Process host)
    {
        if (!host.HasExited)
        {
            host.Kill(entireProcessTree: true);
        }
    }
}
