using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Debugging.Tests;

/// <summary>Shared arrangement for session tests against <see cref="FakeDebugAdapter"/>.</summary>
internal static class SessionTesting
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public static readonly DebugAdapterCatalog Catalog = new(
    [
        new DebugAdapterDefinition(
            "fake",
            "Fake adapter",
            Launch: [new DebugArgument("program", DebugArgumentKind.String, Required: true)],
            Attach: [new DebugArgument("pid", DebugArgumentKind.Number, Required: true)]),
        new DebugAdapterDefinition("lldb-dap", "LLDB", Launch: [], Attach: []),
    ]);

    public static DebugConfiguration Launch(string extra = "") =>
        DebugConfiguration.Parse($$"""{"name":"Launch","type":"fake","request":"launch","program":"/work/app"{{extra}}}""", Catalog).Value;

    public static DebugSession NewSession(FakeDebugAdapter adapter, DebugSessionOptions? options = null, DebugConfiguration? configuration = null) =>
        new(adapter.ClientInput, adapter.ClientOutput, configuration ?? Launch(), options);

    /// <summary>Runs the initialize exchange: the adapter answers with <paramref name="capabilities"/>.</summary>
    public static async Task<OperationResult<DebugAdapterCapabilities>> HandshakeAsync(this DebugSession session, FakeDebugAdapter adapter, string capabilities = "{}")
    {
        var initializing = session.InitializeAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), capabilities);
        return await initializing.WaitAsync(Patience);
    }

    /// <summary>
    /// Plays the adapter side of a complete start for an adapter whose only capability is
    /// <c>supportsConfigurationDoneRequest</c>: initialize, launch/attach, <c>initialized</c> event,
    /// configurationDone, then (after <paramref name="beforeLaunchResponse"/>) the launch/attach response.
    /// </summary>
    public static async Task<OperationResult<DebugSessionStart>> StartWithAsync(this DebugSession session, FakeDebugAdapter adapter, Func<Task>? beforeLaunchResponse = null)
    {
        var starting = session.StartAsync();
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        var launch = await adapter.ReceiveAsync(session.Configuration.Command);
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        if (beforeLaunchResponse is not null)
        {
            await beforeLaunchResponse();
        }

        await adapter.RespondAsync(launch);
        return await starting.WaitAsync(Patience);
    }

    /// <summary>Completes when the session is in <paramref name="expected"/> (now or after a later transition).</summary>
    public static async Task WaitForStateAsync(this DebugSession session, DebugSessionState expected)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(DebugSessionStateChange change)
        {
            if (change.Current == expected)
            {
                reached.TrySetResult();
            }
        }

        session.StateChanged += OnChanged;
        try
        {
            if (session.State != expected)
            {
                await reached.Task.WaitAsync(Patience);
            }
        }
        finally
        {
            session.StateChanged -= OnChanged;
        }
    }

    /// <summary>The adapter reports a breakpoint stop and the session has seen it.</summary>
    public static async Task StopAsync(this FakeDebugAdapter adapter, DebugSession session)
    {
        await adapter.EventAsync("stopped", """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""");
        await session.WaitForStateAsync(DebugSessionState.Stopped);
    }

    /// <summary>
    /// Completes once the session has handled every message the adapter sent before this call: an empty
    /// <c>capabilities</c> event is sent last and messages are handled in order.
    /// </summary>
    public static async Task FlushAsync(this FakeDebugAdapter adapter, DebugSession session)
    {
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(DebugAdapterCapabilities capabilities)
        {
            handled.TrySetResult();
        }

        session.CapabilitiesChanged += OnChanged;
        try
        {
            await adapter.EventAsync("capabilities", """{"capabilities":{}}""");
            await handled.Task.WaitAsync(Patience);
        }
        finally
        {
            session.CapabilitiesChanged -= OnChanged;
        }
    }

    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
