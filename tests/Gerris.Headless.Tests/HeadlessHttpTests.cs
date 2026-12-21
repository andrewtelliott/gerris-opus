using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Gerris.TestKit;
using ModelContextProtocol.Client;

namespace Gerris.Headless.Tests;

/// <summary>G-239: the loopback Streamable HTTP host with a bearer credential, driven as a real process.</summary>
[TestClass]
public sealed class HeadlessHttpTests
{
    private const string Prefix = "gerris-headless: MCP at ";

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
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
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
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
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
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
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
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
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Http_UntrustedConfiguration_CannotWidenTheListener()
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        var port = FreePort();
        // A repository used as the working directory ships these files; the host must ignore both.
        File.WriteAllText(Path.Combine(temp.Root, "appsettings.json"),
            "{\"Kestrel\":{\"Endpoints\":{\"public\":{\"Url\":\"http://0.0.0.0:" + port + "\"}}}}");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath, workingDirectory: temp.Root, aspnetcoreUrls: "http://0.0.0.0:0");
        try
        {
            var endpoint = await ReadEndpointAsync(host, cts.Token);

            Assert.AreEqual("127.0.0.1", endpoint.Host);
            using var probe = new TcpClient();
            await Assert.ThrowsExactlyAsync<SocketException>(() => probe.ConnectAsync(IPAddress.Loopback, port, cts.Token).AsTask());
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Http_TokenFile_IsOwnerOnlyNeverPrintedAndRemovedOnShutdown()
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
        StringAssert.DoesNotMatch(output, new Regex(token));
        Assert.IsFalse(File.Exists(tokenPath), "the token file is deleted when the host stops");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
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

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Http_TokenFileInsideWorkspace_ExitsOneAndCreatesNothing()
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "workspace", "token");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, tokenPath);
        try
        {
            await host.WaitForExitAsync(cts.Token);

            Assert.AreEqual(1, host.ExitCode);
            Assert.IsFalse(File.Exists(tokenPath), "a token inside the workspace would be readable through read_document");
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Http_WorkspaceMissing_ExitsOneWithoutCreatingTheToken()
    {
        using var temp = TempWorkspace.Create();
        var tokenPath = Path.Combine(temp.Root, "token");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHostOn(Path.Combine(temp.Root, "missing"), tokenPath);
        try
        {
            await host.WaitForExitAsync(cts.Token);

            Assert.AreEqual(1, host.ExitCode);
            Assert.IsFalse(File.Exists(tokenPath), "the credential is created only after everything else succeeded");
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Http_TokenDirectoryNotWritable_ExitsOne()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("POSIX directory modes are not used on Windows.");
            return;
        }

        using var temp = TempWorkspace.Create();
        var locked = Path.Combine(temp.Root, "locked");
        Directory.CreateDirectory(locked);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(temp.Root, Path.Combine(locked, "token"));
        try
        {
            await host.WaitForExitAsync(cts.Token);

            Assert.AreEqual(1, host.ExitCode);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Stop(host);
        }
    }

    /// <summary>
    /// Starts the host on an ephemeral loopback port with the workspace at <c>root/workspace</c> (created here) and the
    /// credential written to <paramref name="tokenPath"/>.
    /// </summary>
    private static Process StartHost(string root, string tokenPath, string? workingDirectory = null, string? aspnetcoreUrls = null)
    {
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        return StartHostOn(workspace, tokenPath, workingDirectory, aspnetcoreUrls);
    }

    private static Process StartHostOn(string workspace, string tokenPath, string? workingDirectory = null, string? aspnetcoreUrls = null)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        if (aspnetcoreUrls is not null)
        {
            info.Environment["ASPNETCORE_URLS"] = aspnetcoreUrls;
        }

        info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in new[] { "--workspace", workspace, "--profile", "readonly", "--http", "--token-file", tokenPath, "--port", "0", "--data-dir", TempWorkspace.Create("headless-data").Root })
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

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Asks the host to stop with SIGTERM, the signal a graceful shutdown handles (SIGKILL would skip cleanup).</summary>
    private static void Stop(Process host)
    {
        if (host.HasExited)
        {
            return;
        }

        var kill = new ProcessStartInfo("kill") { UseShellExecute = false, CreateNoWindow = true };
        kill.ArgumentList.Add("-TERM");
        kill.ArgumentList.Add(host.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var signal = Process.Start(kill);
        signal?.WaitForExit();
    }
}
