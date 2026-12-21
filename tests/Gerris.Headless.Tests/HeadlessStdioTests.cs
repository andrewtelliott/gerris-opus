using System.Diagnostics;
using System.Text;
using Gerris.Core.Security;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Headless.Tests;

/// <summary>
/// G-238, G-283 and G-284: the real gerris-headless process over stdio. The official MCP client talks to it through the
/// process's pipes, so any stray byte on stdout breaks the protocol here.
/// </summary>
[TestClass]
public sealed class HeadlessStdioTests
{
    [TestMethod]
    public async Task Stdio_OfficialClientInitializesListsToolsAndReadsFixture()
    {
        using var temp = TempWorkspace.Create();
        File.WriteAllText(Path.Combine(temp.Root, "a.txt"), "one\ntwo\n");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", temp.Root, "--profile", "readonly", "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);

            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            CollectionAssert.Contains(tools.Select(tool => tool.Name).ToList(), "read_document");

            var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token);
            var workspaceId = Structured(workspace).GetProperty("workspaceId").GetString()!;
            var page = await client.CallToolAsync(
                "read_document",
                new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["maxLines"] = 2 },
                cancellationToken: cts.Token);
            Assert.AreEqual("one\ntwo\n", Structured(page).GetProperty("text").GetString());
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Stdio_WorkspaceErrorNamesEnvironmentSecret_StderrHoldsOnlyTheMarker()
    {
        const string secret = "gerris-test-secret-91f2";
        using var temp = TempWorkspace.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // The missing workspace path contains a value of an environment variable whose name looks secret.
        using var host = StartHost(
            new Dictionary<string, string> { ["GERRIS_TEST_TOKEN"] = secret },
            "--workspace", Path.Combine(temp.Root, secret), "--stdio");

        await host.WaitForExitAsync(cts.Token);
        var stderr = await host.StandardError.ReadToEndAsync();

        Assert.AreEqual(1, host.ExitCode);
        Assert.DoesNotContain(secret, stderr);
        Assert.Contains(SecretRedactor.Marker, stderr);
    }

    [TestMethod]
    public async Task Stdio_StdinReachesEof_ExitsWithZero()
    {
        using var temp = TempWorkspace.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", temp.Root, "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);

            host.StandardInput.Close();

            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(0, host.ExitCode);
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public async Task Stdio_TerminateSignal_ExitsGracefullyWithZero()
    {
        using var temp = TempWorkspace.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", temp.Root, "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);

            // The headless host starts no child processes yet; a provider that spawns one must be stopped by the
            // graceful path, so the tree is checked before and the exit is bounded.
            Assert.IsEmpty(ChildProcessIds(host.Id));

            using var kill = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-TERM", host.Id.ToString() } })!;
            await kill.WaitForExitAsync(cts.Token);

            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(0, host.ExitCode);
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    [DataRow("--bogus")]
    [DataRow("--stdio")]
    [DataRow("--workspace ws --profile nope --stdio")]
    public async Task Serve_InvalidArguments_ExitsTwoWithUsageOnStderr(string arguments)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost(arguments.Split(' '));
        try
        {
            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(2, host.ExitCode);
            StringAssert.Contains(await host.StandardError.ReadToEndAsync(cts.Token), "usage:");
        }
        finally
        {
            Stop(host);
        }
    }

    /// <summary>
    /// G-321: a host killed with SIGKILL after an unsaved edit leaves the text in the journal; the next engine on the same
    /// data directory is told the previous session was interrupted and recovers the text, with the disk file untouched.
    /// </summary>
    [TestMethod]
    public async Task Stdio_KilledWithUnsavedEdit_NextEngineRecoversTheText()
    {
        const string edited = "edited by agent\n";
        using var temp = TempWorkspace.Create();
        File.WriteAllText(Path.Combine(temp.Root, "a.txt"), "on disk\n");
        var data = temp.PathOf("data");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", temp.Root, "--profile", "programmer", "--data-dir", data, "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);

            var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token))
                .GetProperty("workspaceId").GetString()!;
            var opened = await client.CallToolAsync(
                "open_document",
                new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt" },
                cancellationToken: cts.Token);
            var version = Structured(opened).GetProperty("version").GetInt64();
            await client.CallToolAsync(
                "replace_document",
                new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["expectedVersion"] = version, ["text"] = edited },
                cancellationToken: cts.Token);

            // The journal writes after its quiet period, so the kill must wait until the edit is on disk.
            await WaitForJournalAsync(data, Encoding.Unicode.GetBytes(edited), cts.Token);
            host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync(cts.Token);
        }
        finally
        {
            Stop(host);
        }

        using var engine = HeadlessHost.CreateEngine(data);
        Assert.IsTrue(engine.Workspaces.Open(temp.Root, watch: false).IsSuccess);
        Assert.IsTrue(engine.Recovery!.PreviousSessionInterrupted);
        var recovered = engine.Recovery.Recover(engine.Recovery.Recoverable.Single(), engine.Workspaces.Current!.Documents);
        Assert.IsTrue(recovered.IsSuccess);
        Assert.IsTrue(recovered.Value.Document.Document.IsDirty);
        Assert.AreEqual(edited, recovered.Value.Document.Document.Current.Snapshot.GetText());
        Assert.AreEqual("on disk\n", File.ReadAllText(Path.Combine(temp.Root, "a.txt")));
    }

    /// <summary>Polls the journal directory until a recovery entry holds <paramref name="text"/>; the token bounds the wait.</summary>
    private static async Task WaitForJournalAsync(string dataDirectory, byte[] text, CancellationToken token)
    {
        var journal = Path.Combine(dataDirectory, "recovery");
        while (!Directory.Exists(journal) ||
               !Directory.EnumerateFiles(journal, "*.gerris-recovery", SearchOption.AllDirectories).Any(file => File.ReadAllBytes(file).AsSpan().IndexOf(text) >= 0))
        {
            await Task.Delay(50, token);
        }
    }

    private static IReadOnlyList<int> ChildProcessIds(int parent)
    {
        using var ps = Process.Start(new ProcessStartInfo("ps") { ArgumentList = { "-axo", "pid=,ppid=" }, RedirectStandardOutput = true })!;
        var output = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        return output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length == 2 && int.Parse(fields[1]) == parent)
            .Select(fields => int.Parse(fields[0]))
            .ToArray();
    }

    [TestMethod]
    public void Serve_WorkspaceOwnedByAnotherHost_ExitsOneNamingTheOwner()
    {
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create("headless-data");
        using var held = WorkspaceOwnerLock.Acquire(data.Root, temp.Root, "desktop").Value;
        using var host = StartHost("--workspace", temp.Root, "--stdio", "--data-dir", data.Root);

        Assert.IsTrue(host.WaitForExit(60_000));
        var stderr = host.StandardError.ReadToEnd();
        Assert.AreEqual(1, host.ExitCode);
        StringAssert.Contains(stderr, "already open in the desktop host");
    }

    [TestMethod]
    public void Serve_SecondHeadlessProcessOnHeldWorkspace_ExitsOneNamingTheFirstProcess()
    {
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create("headless-data");
        using var first = StartHost("--workspace", temp.Root, "--stdio", "--data-dir", data.Root);
        var locks = Path.Combine(data.Root, "locks");
        var deadline = DateTime.UtcNow.AddSeconds(60);
        // The first process is ready once it has written its owner file; it keeps the lock while its stdin stays open.
        while (!(Directory.Exists(locks) && Directory.GetFiles(locks, "*.owner").Length > 0))
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, "The first host never took the workspace lock.");
            Thread.Sleep(50);
        }

        try
        {
            using var second = StartHost("--workspace", temp.Root, "--stdio", "--data-dir", data.Root);

            Assert.IsTrue(second.WaitForExit(60_000));
            Assert.AreEqual(1, second.ExitCode);
            StringAssert.Contains(second.StandardError.ReadToEnd(), $"already open in the headless host (process {first.Id})");
        }
        finally
        {
            Stop(first);
        }
    }

    /// <summary>Starts the built host with the same runtime that runs the tests; stdout and stderr are the pipes.</summary>
    private static Process StartHost(params string[] arguments) => StartHost(new Dictionary<string, string>(), arguments);

    private static Process StartHost(IReadOnlyDictionary<string, string> environment, params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments.Contains("--data-dir") ? arguments : [.. arguments, "--data-dir", TempWorkspace.Create("headless-data").Root])
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("The host process did not start.");
    }

    private static void Stop(Process host)
    {
        if (!host.HasExited)
        {
            host.Kill(entireProcessTree: true);
        }
    }

    private static System.Text.Json.JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
