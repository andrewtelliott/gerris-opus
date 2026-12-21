using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Gerris.Bench;

/// <summary>The process tree of one gerris-headless run, sampled after the settle time.</summary>
public sealed record HeadlessRun(ProcessSample Root, List<ProcessSample> Tree)
{
    public ulong TreeFootprintBytes => (ulong)Tree.Sum(s => (double)s.PhysFootprintBytes);
}

/// <summary>Counts and latencies from <see cref="HeadlessProbes.ConcurrentMcpAsync"/>.</summary>
public sealed record ConcurrentMcpResult(
    double ElapsedMs,
    List<double> EditMs,
    long StaleAttempts,
    long StaleRejected,
    long UnexpectedErrors,
    List<double> ReaderMs,
    long ReaderErrors);

/// <summary>G-300 headless and MCP session overhead, and G-309 over MCP stdio. Both drive the real gerris-headless process.</summary>
public static class HeadlessProbes
{
    /// <summary>
    /// One headless run. Plain: the host starts and idles with stdin open, no client. MCP: the client initializes, reads
    /// the workspace, opens and reads <paramref name="file"/>, then the process tree is sampled.
    /// </summary>
    public static async Task<HeadlessRun> HeadlessAsync(string exe, string workspace, string dataDirectory, bool withMcp, string file, int settleMs)
    {
        Prepare(dataDirectory);
        await using var client = McpStdioClient.Start(exe, ["--workspace", workspace, "--profile", "readonly", "--stdio", "--data-dir", dataDirectory]);
        if (withMcp)
        {
            await client.InitializeAsync().ConfigureAwait(false);
            using var workspaceResult = await client.CallToolAsync("get_workspace", new JsonObject()).ConfigureAwait(false);
            var workspaceId = McpStdioClient.Structured(workspaceResult).GetProperty("workspaceId").GetString()!;
            using var opened = await client.CallToolAsync("open_document", Args(workspaceId, file)).ConfigureAwait(false);
            using var read = await client.CallToolAsync("read_document", Args(workspaceId, file)).ConfigureAwait(false);
        }

        await Task.Delay(settleMs).ConfigureAwait(false);
        var tree = MacProcess.SampleTree(client.Process.Id);
        return new HeadlessRun(tree.Single(s => s.Pid == client.Process.Id), tree);
    }

    /// <summary>
    /// G-309 over MCP stdio: one writer and one reader run for <paramref name="duration"/> on the same pipelined session.
    /// The writer applies single-character insert/delete pairs at the current version; every 10th edit carries the previous
    /// version, which must be rejected as <c>stale_version</c>. The reader runs <c>search_workspace</c> back to back.
    /// </summary>
    public static async Task<ConcurrentMcpResult> ConcurrentMcpAsync(string exe, string workspace, string dataDirectory, string file, TimeSpan duration)
    {
        Prepare(dataDirectory);
        await using var client = McpStdioClient.Start(exe, ["--workspace", workspace, "--profile", "programmer", "--stdio", "--data-dir", dataDirectory]);
        await client.InitializeAsync().ConfigureAwait(false);
        using var workspaceResult = await client.CallToolAsync("get_workspace", new JsonObject()).ConfigureAwait(false);
        var workspaceId = McpStdioClient.Structured(workspaceResult).GetProperty("workspaceId").GetString()!;
        using var opened = await client.CallToolAsync("open_document", Args(workspaceId, file)).ConfigureAwait(false);
        var version = McpStdioClient.Structured(opened).GetProperty("version").GetInt64();

        var clock = Stopwatch.StartNew();
        var editMs = new List<double>();
        var readerMs = new List<double>();
        long staleAttempts = 0, staleRejected = 0, unexpected = 0, readerErrors = 0;

        async Task WriteAsync()
        {
            var insert = true;
            var editsOk = 0L;
            for (var iteration = 1; clock.Elapsed < duration; iteration++)
            {
                var stalePass = iteration % 10 == 0 && editsOk > 0;
                var expected = stalePass ? version - 1 : version;
                var edit = new JsonObject { ["offset"] = 0, ["length"] = insert ? 0 : 1, ["text"] = insert ? "x" : "" };
                var started = Stopwatch.GetTimestamp();
                using var result = await client.CallToolAsync("apply_edits", Args(workspaceId, file, expected, edit)).ConfigureAwait(false);
                var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var failed = McpStdioClient.IsError(result);
                if (stalePass)
                {
                    staleAttempts++;
                    if (failed && result.RootElement.GetRawText().Contains("stale_version", StringComparison.Ordinal)) staleRejected++;
                    else unexpected++;
                }
                else if (failed)
                {
                    unexpected++;
                }
                else
                {
                    editMs.Add(ms);
                    editsOk++;
                }

                if (!failed)
                {
                    version = McpStdioClient.Structured(result).GetProperty("version").GetInt64();
                    insert = !insert;
                }
            }
        }

        async Task ReadAsync()
        {
            while (clock.Elapsed < duration)
            {
                var started = Stopwatch.GetTimestamp();
                using var result = await client.CallToolAsync("search_workspace", new JsonObject { ["workspaceId"] = workspaceId, ["pattern"] = "class" }).ConfigureAwait(false);
                if (McpStdioClient.IsError(result))
                {
                    readerErrors++;
                }
                else
                {
                    readerMs.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
        }

        await Task.WhenAll(WriteAsync(), ReadAsync()).ConfigureAwait(false);
        return new ConcurrentMcpResult(clock.Elapsed.TotalMilliseconds, editMs, staleAttempts, staleRejected, unexpected, readerMs, readerErrors);
    }

    private static void Prepare(string dataDirectory)
    {
        if (Directory.Exists(dataDirectory))
        {
            Directory.Delete(dataDirectory, recursive: true);
        }

        Directory.CreateDirectory(dataDirectory);
    }

    private static JsonObject Args(string workspaceId, string path) =>
        new() { ["workspaceId"] = workspaceId, ["path"] = path };

    private static JsonObject Args(string workspaceId, string path, long expectedVersion, JsonObject edit) =>
        new()
        {
            ["workspaceId"] = workspaceId,
            ["path"] = path,
            ["expectedVersion"] = expectedVersion,
            ["edits"] = new JsonArray(edit),
        };
}
