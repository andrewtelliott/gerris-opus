using System.Diagnostics;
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

            // No provider is running yet, so the tree must be empty before the signal.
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
    public async Task Stdio_TerminateSignalWithRunningProcess_ExitsZeroAndStopsIt()
    {
        using var temp = TempWorkspace.Create();
        var project = PrepareTrustedRunProject(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", project, "--profile", "programmer", "--data-dir", temp.PathOf("data"), "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);
            await StartRunAsync(client, cts.Token);
            var child = await AwaitChildAsync(host.Id, cts.Token);

            using var kill = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-TERM", host.Id.ToString() } })!;
            await kill.WaitForExitAsync(cts.Token);

            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(0, host.ExitCode);
            Assert.IsFalse(IsAlive(child), Describe(child));
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Stdio_StdinEofWithRunningProcess_ExitsZeroAndStopsIt()
    {
        using var temp = TempWorkspace.Create();
        var project = PrepareTrustedRunProject(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", project, "--profile", "programmer", "--data-dir", temp.PathOf("data"), "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);
            await StartRunAsync(client, cts.Token);
            var child = await AwaitChildAsync(host.Id, cts.Token);

            host.StandardInput.Close();

            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(0, host.ExitCode);
            Assert.IsFalse(IsAlive(child), Describe(child));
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
    /// Writes a run configuration that runs a FakeProcess which blocks until killed, and grants the workspace trust in
    /// the data directory the host will read. Returns the workspace path.
    /// </summary>
    private static string PrepareTrustedRunProject(TempWorkspace temp)
    {
        var project = temp.CreateDirectory("proj");
        var executable = System.Text.Json.JsonSerializer.Serialize(FakeProcess.ExecutablePath);
        temp.WriteText(
            "proj/.gerris/execution.json",
            "{ \"version\": 1, \"commands\": [ { \"id\": \"app\", \"kind\": \"run\", \"description\": \"app\", \"executable\": "
            + executable + ", \"args\": [\"sleep-forever\"] } ] }");

        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Trust!.Grant(engine.Workspaces.Open(project).Value.Root);
        return project;
    }

    /// <summary>Starts the run configuration through the official client and checks it was accepted.</summary>
    private static async Task StartRunAsync(McpClient client, CancellationToken cancellationToken)
    {
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken);
        var workspaceId = Structured(workspace).GetProperty("workspaceId").GetString()!;
        var started = await client.CallToolAsync(
            "run_project",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["configurationId"] = "app" },
            cancellationToken: cancellationToken);
        Assert.IsFalse(started.IsError == true, string.Concat(started.Content.OfType<TextContentBlock>().Select(block => block.Text)));
    }

    /// <summary>Waits until the host has a direct child process (the started run) and returns its id.</summary>
    private static async Task<int> AwaitChildAsync(int host, CancellationToken cancellationToken)
    {
        while (true)
        {
            var children = ChildProcessIds(host);
            if (children.Count > 0)
            {
                return children[0];
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>True while the process exists and is not a zombie awaiting reaping.</summary>
    private static string Describe(int pid)
    {
        using var ps = Process.Start(new ProcessStartInfo("ps") { ArgumentList = { "-o", "pid=,ppid=,stat=,command=", "-p", pid.ToString() }, RedirectStandardOutput = true })!;
        var line = ps.StandardOutput.ReadToEnd().Trim();
        ps.WaitForExit();
        return "child still alive: " + line;
    }

    internal static bool IsAlive(int pid)
    {
        using var ps = Process.Start(new ProcessStartInfo("ps") { ArgumentList = { "-o", "stat=", "-p", pid.ToString() }, RedirectStandardOutput = true })!;
        var state = ps.StandardOutput.ReadToEnd().Trim();
        ps.WaitForExit();
        return state.Length > 0 && !state.StartsWith('Z');
    }

    internal static IReadOnlyList<int> ChildProcessIds(int parent)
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
        foreach (var argument in arguments)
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
