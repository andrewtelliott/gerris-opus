using System.Text.Json;
using Gerris.Debugging;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// A deterministic in-memory debug adapter for the Desktop tests: the test plays the adapter, answering each request
/// and emitting events when it chooses. A minimal copy of the Debugging tests' fake; framing uses the TestKit oracle.
/// </summary>
internal sealed class FakeDebugAdapter
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TransportEndpoint _adapter;
    private readonly TransportEndpoint _client;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _seq;

    public FakeDebugAdapter()
    {
        (_client, _adapter) = InMemoryTransport.CreatePair();
    }

    /// <summary>What the client reads: the adapter's output.</summary>
    public Stream ClientInput => _client.Input;

    /// <summary>What the client writes: the adapter's input.</summary>
    public Stream ClientOutput => _client.Output;

    /// <summary>The next request the client sent. Fails the test if the next message is anything else.</summary>
    public async Task<FakeRequest> ReceiveAsync(string? expectedCommand = null)
    {
        using var patience = new CancellationTokenSource(Patience);
        var raw = await ContentLengthFraming.ReadFrameAsync(_adapter.Input, patience.Token)
            ?? throw new AssertFailedException($"The client closed the connection instead of sending '{expectedCommand ?? "a request"}'.");
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        Assert.AreEqual("request", root.GetProperty("type").GetString(), raw);
        var arguments = root.TryGetProperty("arguments", out var argumentsElement) ? argumentsElement.Clone() : default;
        var request = new FakeRequest(root.GetProperty("seq").GetInt32(), root.GetProperty("command").GetString()!, arguments);
        if (expectedCommand is not null)
        {
            Assert.AreEqual(expectedCommand, request.Command, $"Unexpected request: {raw}");
        }

        return request;
    }

    public Task RespondAsync(FakeRequest request, string? body = null) =>
        SendAsync(seq => $$"""{"seq":{{seq}},"type":"response","request_seq":{{request.Seq}},"success":true,"command":"{{request.Command}}"{{(body is null ? string.Empty : $",\"body\":{body}")}}}""");

    public Task RespondFailureAsync(FakeRequest request, string message) =>
        SendAsync(seq => $$"""{"seq":{{seq}},"type":"response","request_seq":{{request.Seq}},"success":false,"command":"{{request.Command}}","message":"{{message}}"}""");

    public Task EventAsync(string name, string? body = null) =>
        SendAsync(seq => $$"""{"seq":{{seq}},"type":"event","event":"{{name}}"{{(body is null ? string.Empty : $",\"body\":{body}")}}}""");

    private async Task SendAsync(Func<int, string> message)
    {
        using var patience = new CancellationTokenSource(Patience);
        await _sendGate.WaitAsync(patience.Token);
        try
        {
            await ContentLengthFraming.WriteFrameAsync(_adapter.Output, message(++_seq), patience.Token);
        }
        finally
        {
            _sendGate.Release();
        }
    }
}

/// <summary>A request as the fake adapter received it; <see cref="Arguments"/> is default when the request had none.</summary>
internal sealed record FakeRequest(int Seq, string Command, JsonElement Arguments = default);

/// <summary>Answers the next <paramref name="count"/> requests whatever their command, in arrival order, and returns them.</summary>
internal static class FakeDebugAdapterExtensions
{
    public static async Task<List<FakeRequest>> ServeAsync(this FakeDebugAdapter adapter, int count, Func<FakeRequest, string> body)
    {
        var served = new List<FakeRequest>();
        for (var i = 0; i < count; i++)
        {
            var request = await adapter.ReceiveAsync();
            served.Add(request);
            await adapter.RespondAsync(request, body(request));
        }

        return served;
    }
}

/// <summary>Shared arrangement for session tests against <see cref="FakeDebugAdapter"/>.</summary>
internal static class DebugTestHarness
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly DebugAdapterCatalog Catalog = new(
    [
        new DebugAdapterDefinition(
            "fake",
            "Fake adapter",
            Launch: [new DebugArgument("program", DebugArgumentKind.String, Required: true)],
            Attach: [new DebugArgument("pid", DebugArgumentKind.Number, Required: true)]),
    ]);

    /// <summary>A session over <paramref name="adapter"/>, launching a fake program.</summary>
    public static DebugSession NewSession(FakeDebugAdapter adapter)
    {
        var configuration = DebugConfiguration.Parse("""{"name":"Launch","type":"fake","request":"launch","program":"/work/app"}""", Catalog).Value;
        return new DebugSession(adapter.ClientInput, adapter.ClientOutput, configuration);
    }

    /// <summary>
    /// Plays a complete start: initialize (answered with <paramref name="capabilities"/>), launch, initialized,
    /// configurationDone, then the launch response.
    /// </summary>
    public static async Task StartWithAsync(this DebugSession session, FakeDebugAdapter adapter, string capabilities)
    {
        var starting = session.StartAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), capabilities);
        var launch = await adapter.ReceiveAsync(session.Configuration.Command);
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var result = await starting.WaitAsync(Patience);
        if (result.Error is { } error)
        {
            throw new AssertFailedException($"The fake start failed: {error.Message}");
        }
    }

    /// <summary>The adapter reports a breakpoint stop and the session has seen it.</summary>
    public static async Task StopAsync(this FakeDebugAdapter adapter, DebugSession session)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(DebugSessionStateChange change)
        {
            if (change.Current == DebugSessionState.Stopped)
            {
                stopped.TrySetResult();
            }
        }

        session.StateChanged += OnChanged;
        try
        {
            await adapter.EventAsync("stopped", """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""");
            if (session.State != DebugSessionState.Stopped)
            {
                await stopped.Task.WaitAsync(Patience);
            }
        }
        finally
        {
            session.StateChanged -= OnChanged;
        }
    }
}
