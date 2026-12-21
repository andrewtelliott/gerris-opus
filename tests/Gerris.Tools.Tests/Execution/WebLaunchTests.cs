using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>
/// G-215 and G-216: the browser opens once, after the server answers and never before; only loopback http and https URLs
/// are probed or opened; the profile's application URLs reach the launched process; an untrusted certificate is reported,
/// never accepted.
/// </summary>
[TestClass]
public sealed class WebLaunchTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private const string OpenSslPath = "/usr/bin/openssl";

    [TestMethod]
    public async Task OpenWhenReady_ProbeNotReadyThenReady_OpensBrowserOnceAfterReady()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var operation = service.Start(Fixture("run", ["sleep-forever"])).Value;
        var events = new List<string>();
        var probes = 0;
        Func<Uri, CancellationToken, Task<ReadinessState>> probe = (_, _) =>
        {
            probes++;
            var state = probes < 3 ? ReadinessState.NotReady : ReadinessState.Ready;
            events.Add($"probe:{state}");
            return Task.FromResult(state);
        };
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> open = (_, _) =>
        {
            events.Add("open");
            return Task.FromResult(OperationResult.Success());
        };

        var result = await WebLaunch.OpenWhenReadyAsync(operation, [new Uri("http://127.0.0.1:5000/")], open, Limit, probe).WaitAsync(Limit);

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { "probe:NotReady", "probe:NotReady", "probe:Ready", "open" }, events);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task OpenWhenReady_ServerAnswers_OpensBrowserOnceWithFirstUrlAfterAHttpResponse()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        using var server = new LoopbackServer();
        var operation = service.Start(Fixture("run", ["sleep-forever"])).Value;
        var openedUrls = new List<Uri>();
        var requestsAtOpen = -1;
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> open = (url, _) =>
        {
            openedUrls.Add(url);
            requestsAtOpen = server.Requests;
            return Task.FromResult(OperationResult.Success());
        };
        var first = server.Url();
        var second = new Uri(first, "/other");

        var result = await WebLaunch.OpenWhenReadyAsync(operation, [first, second], open, Limit).WaitAsync(Limit);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(1, openedUrls.Count);
        Assert.AreEqual(first, openedUrls[0]);
        Assert.IsGreaterThanOrEqualTo(1, requestsAtOpen);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task OpenWhenReady_UntrustedHttpsCertificate_ReportsCertificateFailureAndDoesNotOpen()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var url = FreeLoopbackUrl("https");
        var tls = await StartTlsServerAsync(url, workspace.Root);
        var operation = service.Start(Fixture("run", ["sleep-forever"])).Value;
        var opened = 0;
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> open = (_, _) =>
        {
            opened++;
            return Task.FromResult(OperationResult.Success());
        };

        try
        {
            var result = await WebLaunch.OpenWhenReadyAsync(operation, [url], open, Limit).WaitAsync(Limit);

            Assert.AreEqual(WebLaunch.CertificateUntrustedCode, result.Error?.Code);
            Assert.AreEqual(0, opened);
        }
        finally
        {
            await tls.TerminateTreeAsync();
        }
    }

    [TestMethod]
    public async Task OpenWhenReady_NonLoopbackOrNonWebUrl_FailsWithInvalidArgumentWithoutProbing()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var operation = service.Start(Fixture("run", ["sleep-forever"])).Value;
        var probes = 0;
        Func<Uri, CancellationToken, Task<ReadinessState>> probe = (_, _) =>
        {
            probes++;
            return Task.FromResult(ReadinessState.Ready);
        };
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> open = (_, _) => Task.FromResult(OperationResult.Success());

        var remote = await WebLaunch.OpenWhenReadyAsync(operation, [new Uri("https://example.com/")], open, Limit, probe);
        var ftp = await WebLaunch.OpenWhenReadyAsync(operation, [new Uri("ftp://127.0.0.1/")], open, Limit, probe);

        Assert.AreEqual(ErrorCodes.InvalidArgument, remote.Error?.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, ftp.Error?.Code);
        Assert.AreEqual(0, probes);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task OpenWhenReady_ProcessExitsBeforeReady_FailsWithoutOpening()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var operation = service.Start(Fixture("run", ["sleep-forever"])).Value;
        var opened = 0;
        Func<Uri, CancellationToken, Task<ReadinessState>> probe = (_, _) => Task.FromResult(ReadinessState.NotReady);
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> open = (_, _) =>
        {
            opened++;
            return Task.FromResult(OperationResult.Success());
        };

        var pending = WebLaunch.OpenWhenReadyAsync(operation, [new Uri("http://127.0.0.1:5000/")], open, Limit, probe);
        Assert.IsTrue(service.Stop(operation.Snapshot().Id).IsSuccess);
        var result = await pending.WaitAsync(Limit);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error?.Code);
        Assert.AreEqual(0, opened);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task OpenWhenReady_ServerNeverReady_TimesOutWithoutOpening()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var operation = service.Start(Fixture("run", ["sleep-forever"])).Value;
        var opened = 0;
        Func<Uri, CancellationToken, Task<ReadinessState>> probe = (_, _) => Task.FromResult(ReadinessState.NotReady);
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> open = (_, _) =>
        {
            opened++;
            return Task.FromResult(OperationResult.Success());
        };

        var result = await WebLaunch.OpenWhenReadyAsync(operation, [new Uri("http://127.0.0.1:5000/")], open, TimeSpan.FromMilliseconds(50), probe).WaitAsync(Limit);

        Assert.AreEqual(ErrorCodes.Timeout, result.Error?.Code);
        Assert.AreEqual(0, opened);
    }

    [TestMethod]
    public void LaunchSpec_HttpUrl_PassesTheUrlAsOneArgument()
    {
        var url = new Uri("http://127.0.0.1:5000/?a=1&b=2");

        var spec = ExternalBrowser.LaunchSpec(url);

        if (OperatingSystem.IsMacOS())
        {
            Assert.AreEqual("open", spec.Value.Executable);
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.AreEqual("xdg-open", spec.Value.Executable);
        }
        else
        {
            Assert.AreEqual(ErrorCodes.Unsupported, spec.Error?.Code);
            return;
        }

        CollectionAssert.AreEqual(new[] { url.AbsoluteUri }, spec.Value.Arguments.ToArray());
    }

    [TestMethod]
    public void LaunchSpec_NonWebScheme_FailsWithInvalidArgument()
    {
        Assert.AreEqual(ErrorCodes.InvalidArgument, ExternalBrowser.LaunchSpec(new Uri("file:///etc/hosts")).Error?.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, ExternalBrowser.LaunchSpec(new Uri("ftp://127.0.0.1/")).Error?.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Launch_ProfileApplicationUrls_ReachTheProcessAsAspnetcoreUrls()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var profile = new LaunchProfile("Web", [], new Dictionary<string, string>(), ["https://127.0.0.1:5001", "http://127.0.0.1:5000"]);
        var merged = LaunchMerge.Merge(new Dictionary<string, string>(), profile, null, null);
        var command = Fixture("run", ["env:ASPNETCORE_URLS"]) with { Environment = merged.Environment };

        var operation = service.Start(command).Value;
        await operation.Completion.WaitAsync(Limit);

        Assert.AreEqual("https://127.0.0.1:5001;http://127.0.0.1:5000\n", Text(operation.Snapshot(), "stdout"));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Launch_ConfiguredHttpsUrlWithUntrustedCertificate_IsReportedAndNotOpened()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var url = FreeLoopbackUrl("https");
        var profile = new LaunchProfile("Web", [], new Dictionary<string, string>(), [url.AbsoluteUri]);
        var merged = LaunchMerge.Merge(new Dictionary<string, string>(), profile, null, null);
        Assert.AreEqual(url.AbsoluteUri, merged.Environment["ASPNETCORE_URLS"]);
        var tls = await StartTlsServerAsync(url, workspace.Root);
        var operation = service.Start(Fixture("run", ["sleep-forever"])).Value;
        var opened = 0;
        Func<Uri, CancellationToken, Task<OperationResult<Unit>>> open = (_, _) =>
        {
            opened++;
            return Task.FromResult(OperationResult.Success());
        };

        try
        {
            var result = await WebLaunch.OpenWhenReadyAsync(operation, [url], open, Limit).WaitAsync(Limit);

            Assert.AreEqual(WebLaunch.CertificateUntrustedCode, result.Error?.Code);
            Assert.AreEqual(0, opened);
        }
        finally
        {
            await tls.TerminateTreeAsync();
        }
    }

    private static ExecutionService NewService(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.Root).Value, _ => true);

    private static ExecutionCommand Fixture(string id, string[] arguments) =>
        new()
        {
            Id = id,
            Kind = ExecutionCommandKind.Run,
            Executable = FakeProcess.ExecutablePath,
            Arguments = arguments,
        };

    private static string Text(ExecutionSnapshot snapshot, string channel) =>
        string.Concat(snapshot.Output.Entries.Where(e => e.Channel == channel).Select(e => e.Text));

    /// <summary>A free loopback URL, found by binding port 0 and releasing it.</summary>
    private static Uri FreeLoopbackUrl(string scheme)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return new Uri($"{scheme}://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
    }

    /// <summary>
    /// Generates a one-day self-signed localhost certificate and key with <c>openssl req</c> into <paramref name="directory"/>
    /// (the test's temp workspace, deleted with it), then starts <c>openssl s_server</c> on the URL's port. The certificate is
    /// not trusted by the system, so a probe must report it untrusted. No .NET certificate or keychain is involved. Inconclusive
    /// when openssl is missing; never green. The caller must stop the process with <see cref="OwnedProcess.TerminateTreeAsync"/>.
    /// </summary>
    private static async Task<OwnedProcess> StartTlsServerAsync(Uri url, string directory)
    {
        if (!File.Exists(OpenSslPath))
        {
            Assert.Inconclusive($"{OpenSslPath} is missing; the untrusted-certificate test cannot run.");
        }

        var certificate = Path.Combine(directory, "localhost.cert.pem");
        var key = Path.Combine(directory, "localhost.key.pem");
        var generate = ProcessLauncher.Start(new ProcessSpec(OpenSslPath,
        [
            "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1", "-subj", "/CN=localhost",
            "-keyout", key, "-out", certificate,
        ])).Value;
        await generate.WaitForExitAsync().WaitAsync(Limit);
        Assert.AreEqual(0, generate.ExitCode, "openssl req failed to create the test certificate.");

        var spec = new ProcessSpec(OpenSslPath,
        [
            "s_server",
            "-accept", url.Port.ToString(CultureInfo.InvariantCulture),
            "-cert", certificate,
            "-key", key,
            "-www",
        ]);
        return ProcessLauncher.Start(spec).Value;
    }

    /// <summary>A plain-HTTP loopback server that answers every request with an empty 200 and counts answered requests.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private static readonly byte[] Response = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
        private readonly TcpListener _listener;
        private int _requests;

        public LoopbackServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        public int Requests => Volatile.Read(ref _requests);

        public Uri Url() => new(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}/"));

        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    if (string.IsNullOrEmpty(await reader.ReadLineAsync().ConfigureAwait(false)))
                    {
                        return;
                    }

                    while (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 })
                    {
                    }

                    Interlocked.Increment(ref _requests);
                    await stream.WriteAsync(Response).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
