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

    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
