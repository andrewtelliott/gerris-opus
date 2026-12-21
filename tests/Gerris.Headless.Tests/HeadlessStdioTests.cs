using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    [TestMethod]
    public async Task Stdio_StdinEofWithStartedLanguageServer_ExitsZeroAndStopsIt()
    {
        using var temp = TempWorkspace.Create();
        var project = PrepareTrustedLanguageProject(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", project, "--data-dir", temp.PathOf("data"), "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);
            var server = await StartLanguageServerAsync(client, host.Id, cts.Token);

            host.StandardInput.Close();

            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(0, host.ExitCode);
            Assert.IsFalse(IsAlive(server), Describe(server));
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Stdio_TerminateSignalWithStartedLanguageServer_ExitsZeroAndStopsIt()
    {
        using var temp = TempWorkspace.Create();
        var project = PrepareTrustedLanguageProject(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--workspace", project, "--data-dir", temp.PathOf("data"), "--stdio");
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);
            var server = await StartLanguageServerAsync(client, host.Id, cts.Token);

            using var kill = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-TERM", host.Id.ToString() } })!;
            await kill.WaitForExitAsync(cts.Token);

            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(0, host.ExitCode);
            Assert.IsFalse(IsAlive(server), Describe(server));
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Stdio_TransportErrorWhenReaderIsGone_ExitsOneWithinDeadline()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The broken stdout pipe is set up with /bin/bash; macOS and Linux only.");
        }

        using var temp = TempWorkspace.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // The reader closes its copy of the pipe's read end (fd 0) before it signals ready, so no reader exists when the
        // host's first response is written. Without the gate, the write could land in the pipe buffer and the host would hang.
        var ready = temp.PathOf("ready");
        using var host = StartPipedHost($"{{ exec 0<&-; touch '{ready}'; }}", "--workspace", temp.CreateDirectory("proj"), "--stdio", "--data-dir", temp.PathOf("data"));
        try
        {
            while (!File.Exists(ready))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), cts.Token);
            }

            var stderr = host.StandardError.ReadToEndAsync(cts.Token);
            await host.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"test\",\"version\":\"1\"}}}".AsMemory(), cts.Token);
            await host.StandardInput.FlushAsync(cts.Token);

            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(1, host.ExitCode, await stderr);
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Stdio_TransportErrorWithStartedLanguageServer_ExitsOneAndStopsIt()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The broken stdout pipe is set up with /bin/bash; macOS and Linux only.");
        }

        using var temp = TempWorkspace.Create();
        // A label unique to this test identifies its server in the process table; other tests use the shared label.
        var label = "transport-" + Guid.NewGuid().ToString("N");
        var project = PrepareTrustedLanguageProject(temp, label);
        var answers = temp.PathOf("answers.txt");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // The reader keeps the initialize and get_workspace answers, then holds the pipe open until the test has seen the
        // language server. It then closes its copy of the pipe and signals ready, so the next answer is a write with no reader.
        var go = temp.PathOf("go");
        var ready = temp.PathOf("ready");
        using var host = StartPipedHost(
            $"{{ head -n 2 > \"{answers}\"; i=0; until [ -e \"{go}\" ] || [ $i -ge 6000 ]; do sleep 0.01; i=$((i+1)); done; exec 0<&-; touch \"{ready}\"; }}",
            "--workspace", project, "--stdio", "--data-dir", temp.PathOf("data"));
        try
        {
            var stderr = host.StandardError.ReadToEndAsync();
            await SendAsync(host, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"test\",\"version\":\"1\"}}}", cts.Token);
            await SendAsync(host, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", cts.Token);
            await SendAsync(host, "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_workspace\",\"arguments\":{}}}", cts.Token);
            var workspaceId = await AwaitWorkspaceIdAsync(answers, cts.Token);
            await SendAsync(host, $"{{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{{\"name\":\"get_completions\",\"arguments\":{{\"workspaceId\":\"{workspaceId}\",\"path\":\"a.demo\",\"offset\":0}}}}}}", cts.Token);
            await AwaitServerAsync(label, host, cts.Token);
            File.WriteAllText(go, string.Empty);
            while (!File.Exists(ready))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), cts.Token);
            }

            await SendAsync(host, "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_workspace\",\"arguments\":{}}}", cts.Token);
            await host.WaitForExitAsync(cts.Token);
            Assert.AreEqual(1, host.ExitCode, await stderr);
            while (ProcessesWithArgument(label).Count > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), cts.Token);
            }
        }
        finally
        {
            Stop(host);
        }
    }

    private static async Task SendAsync(Process host, string line, CancellationToken cancellationToken)
    {
        await host.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken);
        await host.StandardInput.FlushAsync(cancellationToken);
    }

    /// <summary>Polls the reader's capture until the get_workspace answer (the second line) is complete, and returns its workspace id.</summary>
    private static async Task<string> AwaitWorkspaceIdAsync(string answers, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (File.Exists(answers))
            {
                var text = File.ReadAllText(answers);
                var lines = text.Split('\n');
                if (lines.Length > 2)
                {
                    using var document = JsonDocument.Parse(lines[1]);
                    return document.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("workspaceId").GetString()!;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>Waits until the language server labelled <paramref name="label"/> is running. The host must still be running
    /// when it is seen: the test then checks that the server is gone after the host's transport failure.</summary>
    private static async Task AwaitServerAsync(string label, Process host, CancellationToken cancellationToken)
    {
        while (ProcessesWithArgument(label).Count == 0)
        {
            if (host.HasExited)
            {
                Assert.Fail($"The host exited {host.ExitCode} before a language server started.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>The process ids whose command line contains <paramref name="text"/>.</summary>
    private static List<int> ProcessesWithArgument(string text)
    {
        using var ps = Process.Start(new ProcessStartInfo("ps") { ArgumentList = { "-axo", "pid=,command=" }, RedirectStandardOutput = true })!;
        var output = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        return output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(text, StringComparison.Ordinal))
            .Select(line => int.Parse(line.TrimStart().Split(' ', 2)[0], System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
    }

    /// <summary>Writes a user language whose server is the FakeProcess LSP mode labelled <paramref name="label"/>, and grants trust to the project.</summary>
    private static string PrepareTrustedLanguageProject(TempWorkspace temp, string label = "demoItem")
    {
        var project = temp.CreateDirectory("proj");
        temp.WriteText("proj/a.demo", "let x");
        var server = System.Text.Json.JsonSerializer.Serialize(FakeProcess.ExecutablePath);
        temp.WriteText(
            "data/languages/demo.json",
            "{ \"id\": \"demo\", \"name\": \"Demo\", \"extensions\": [\".demo\"], \"languageServer\": { \"command\": " + server + ", \"args\": [\"lsp:" + label + "\"] } }");

        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Trust!.Grant(engine.Workspaces.Open(project).Value.Root);
        return project;
    }

    /// <summary>Requests completions, which starts the language server, and returns the server's process id.</summary>
    private static async Task<int> StartLanguageServerAsync(McpClient client, int host, CancellationToken cancellationToken)
    {
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken);
        var workspaceId = Structured(workspace).GetProperty("workspaceId").GetString()!;
        var completions = await client.CallToolAsync(
            "get_completions",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.demo", ["offset"] = 0 },
            cancellationToken: cancellationToken);
        Assert.IsFalse(completions.IsError == true, string.Concat(completions.Content.OfType<TextContentBlock>().Select(block => block.Text)));
        return await AwaitChildAsync(host, cancellationToken);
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
    public void Output_HeadlessFolderAndDeps_ContainNoAvaloniaOrSkia()
    {
        var folder = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
        var files = Directory.GetFiles(folder).Select(Path.GetFileName).ToArray();
        var deps = Directory.GetFiles(folder, "*.deps.json").Select(File.ReadAllText).ToArray();

        Assert.IsFalse(files.Any(name => name!.Contains("Avalonia", StringComparison.OrdinalIgnoreCase) || name.Contains("Skia", StringComparison.OrdinalIgnoreCase)), string.Join(", ", files));
        Assert.IsFalse(deps.Any(text => text.Contains("Avalonia", StringComparison.OrdinalIgnoreCase) || text.Contains("Skia", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task Stdio_RunningHost_MapsNoAvaloniaOrSkia()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("The loaded-image check uses lsof and runs on macOS only.");
        }

        using var temp = TempWorkspace.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var host = StartHost("--data-dir", temp.PathOf("data"), "--stdio");
        try
        {
            using var lsof = Process.Start(new ProcessStartInfo("lsof") { ArgumentList = { "-p", host.Id.ToString() }, RedirectStandardOutput = true })!;
            var listing = await lsof.StandardOutput.ReadToEndAsync(cts.Token);
            await lsof.WaitForExitAsync(cts.Token);

            Assert.IsFalse(listing.Contains("Avalonia", StringComparison.OrdinalIgnoreCase) || listing.Contains("Skia", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Stop(host);
        }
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

    /// <summary>Starts the host with its stdout piped into <paramref name="reader"/> (shell text). The exit code is the
    /// host's, because the shell runs with pipefail. Once the reader exits, the host's next write fails with EPIPE.</summary>
    private static Process StartPipedHost(string reader, params string[] arguments)
    {
        var info = new ProcessStartInfo("/bin/bash")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add($"set -o pipefail; \"$0\" \"$@\" | {reader}");
        info.ArgumentList.Add("dotnet");
        info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("The shell did not start.");
    }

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

    [TestMethod]
    public async Task Stdio_DebugProfileUserAdapter_BreakpointStopOutputAndStopEndToEnd()
    {
        using var temp = TempWorkspace.Create();
        var project = PrepareDebugProject(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var host = StartHost("--workspace", project, "--profile", "debug", "--stdio", "--data-dir", temp.PathOf("data"));
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);
            var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token)).GetProperty("workspaceId").GetString()!;
            var sessionId = await StartAtBreakpointAsync(client, workspaceId, cts.Token);

            var stopped = await WaitForStopAsync(client, workspaceId, sessionId, cts.Token);
            Assert.IsTrue(stopped, "The breakpoint must stop the session.");
            var pid = PidOf(await OutputTextAsync(client, workspaceId, sessionId, cts.Token));
            Assert.IsTrue(IsAlive(pid), "The adapter process must run while the session is stopped.");

            await client.CallToolAsync(
                "stop_debugging",
                new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId },
                cancellationToken: cts.Token);
            Assert.IsFalse(IsAlive(pid), "Stopping the session must end its adapter process.");
        }
        finally
        {
            Stop(host);
        }
    }

    [TestMethod]
    public async Task Stdio_HostExitWithSessionRunning_AdapterProcessGone()
    {
        using var temp = TempWorkspace.Create();
        var project = PrepareDebugProject(temp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var host = StartHost("--workspace", project, "--profile", "debug", "--stdio", "--data-dir", temp.PathOf("data"));
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(host.StandardInput.BaseStream, host.StandardOutput.BaseStream),
                null,
                null,
                cts.Token);
            var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token)).GetProperty("workspaceId").GetString()!;
            var sessionId = await StartAtBreakpointAsync(client, workspaceId, cts.Token);
            Assert.IsTrue(await WaitForStopAsync(client, workspaceId, sessionId, cts.Token));
            var pid = PidOf(await OutputTextAsync(client, workspaceId, sessionId, cts.Token));

            // End of input is the host's normal exit: the engine disposes, which must end the adapter.
            host.StandardInput.Close();
            await host.WaitForExitAsync(cts.Token);

            Assert.AreEqual(0, host.ExitCode);
            Assert.IsFalse(IsAlive(pid), "The host exiting must end its adapter process.");
        }
        finally
        {
            Stop(host);
        }
    }

    /// <summary>A user adapter (the fake process in its <c>dap:</c> mode) declared in the data directory, and a trusted workspace whose
    /// <c>.gerris/debug.json</c> launches it with a breakpoint on line 2 of <c>main.demo</c>.</summary>
    private static string PrepareDebugProject(TempWorkspace temp)
    {
        temp.WriteText("data/languages/demo.json", $$"""
            {
              "id": "demo",
              "name": "Demo",
              "extensions": [".demo"],
              "debugAdapter": { "type": "demo-dap", "command": "{{FakeProcess.ExecutablePath.Replace("\\", "\\\\")}}", "args": ["dap:demo-output"] }
            }
            """);
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"demo-dap\",\"request\":\"launch\"}]}");
        temp.WriteText("proj/main.demo", "first\nsecond\nthird\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Trust!.Grant(engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value.Root);
        return temp.PathOf("proj");
    }

    /// <summary>Sets a breakpoint on line 2 of <c>main.demo</c> and starts the configuration, so the session stops there.</summary>
    private static async Task<string> StartAtBreakpointAsync(McpClient client, string workspaceId, CancellationToken cancellationToken)
    {
        await client.CallToolAsync(
            "set_breakpoint",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "main.demo", ["line"] = 2 },
            cancellationToken: cancellationToken);
        var started = await client.CallToolAsync(
            "start_debugging",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["configurationName"] = "run" },
            cancellationToken: cancellationToken);
        return Structured(started).GetProperty("sessions")[0].GetProperty("id").GetString()!;
    }

    /// <summary>Waits for a <c>Stopped</c> event of the session, reading event batches from the cursor onward.</summary>
    private static async Task<bool> WaitForStopAsync(McpClient client, string workspaceId, string sessionId, CancellationToken cancellationToken)
    {
        long cursor = 0;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var batch = await client.CallToolAsync(
                "wait_for_debug_event",
                new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["afterSequence"] = cursor, ["timeoutMs"] = 10000 },
                cancellationToken: cancellationToken);
            var result = Structured(batch);
            cursor = result.GetProperty("nextCursor").GetInt64();
            foreach (var item in result.GetProperty("events").EnumerateArray())
            {
                if (item.GetProperty("sessionId").GetString() == sessionId && item.GetProperty("state").GetString() == "Stopped")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task<string> OutputTextAsync(McpClient client, string workspaceId, string sessionId, CancellationToken cancellationToken)
    {
        var output = await client.CallToolAsync(
            "get_debug_output",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId },
            cancellationToken: cancellationToken);
        return string.Concat(Structured(output).GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("text").GetString()));
    }

    /// <summary>The adapter reports its own pid as console output at launch.</summary>
    private static int PidOf(string text) => int.Parse(Regex.Match(text, @"pid:(\d+)", RegexOptions.CultureInvariant).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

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
