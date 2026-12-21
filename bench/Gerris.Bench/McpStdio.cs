using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gerris.Bench;

/// <summary>
/// Minimal MCP client over a headless process's stdio: newline-delimited JSON-RPC 2.0 with pipelined requests matched
/// by id. The bench drives the real gerris-headless process this way; it does not run the product's own client.
/// </summary>
public sealed class McpStdioClient : IAsyncDisposable
{
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(60);

    private readonly Process _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonDocument>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _reader;
    private long _nextId;

    private McpStdioClient(Process process)
    {
        _process = process;
        _reader = Task.Run(ReadLoopAsync);
    }

    public Process Process => _process;

    /// <summary>Starts <paramref name="exe"/> with stdin, stdout and stderr redirected. Stderr is drained and discarded.</summary>
    public static McpStdioClient Start(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return new McpStdioClient(process);
    }

    /// <summary>The MCP handshake: <c>initialize</c> then <c>notifications/initialized</c>.</summary>
    public async Task InitializeAsync()
    {
        using var _ = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "gerris-bench", ["version"] = "1" },
        }).ConfigureAwait(false);
        await WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized", ["params"] = new JsonObject() }.ToJsonString()).ConfigureAwait(false);
    }

    /// <summary>Calls one tool; the caller disposes the returned document.</summary>
    public Task<JsonDocument> CallToolAsync(string name, JsonObject arguments) =>
        RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });

    /// <summary>Sends a request and waits for the response with the same id. The caller disposes the returned document.</summary>
    public async Task<JsonDocument> RequestAsync(string method, JsonObject parameters)
    {
        var id = Interlocked.Increment(ref _nextId);
        var response = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = response;
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString();
        await WriteLineAsync(message).ConfigureAwait(false);
        return await response.Task.WaitAsync(ResponseTimeout).ConfigureAwait(false);
    }

    /// <summary>The <c>structuredContent</c> of a tool result.</summary>
    public static JsonElement Structured(JsonDocument result) => result.RootElement.GetProperty("result").GetProperty("structuredContent");

    /// <summary>Whether a tool result reports <c>isError</c>.</summary>
    public static bool IsError(JsonDocument result) =>
        result.RootElement.GetProperty("result").TryGetProperty("isError", out var flag) && flag.GetBoolean();

    private async Task WriteLineAsync(string line)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            var document = JsonDocument.Parse(line);
            if (document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number &&
                _pending.TryRemove(id.GetInt64(), out var response))
            {
                response.TrySetResult(document);
            }
            else
            {
                document.Dispose();
            }
        }

        foreach (var pending in _pending.Values)
        {
            pending.TrySetException(new IOException("gerris-headless closed stdout before responding"));
        }
    }

    /// <summary>Closes stdin (the host exits on EOF), waits briefly, and kills the process tree if it is still running.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }

            await _process.WaitForExitAsync().ConfigureAwait(false);
            await _reader.ConfigureAwait(false);
            _process.Dispose();
        }
    }
}
