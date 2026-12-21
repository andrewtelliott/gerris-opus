using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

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

    internal static readonly DebugAdapterCatalog Catalog = new(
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

    /// <summary>The workspace file holding the one launch configuration, named Launch, of the fake type.</summary>
    internal const string LaunchConfigurationFile = ".gerris/debug.json";

    internal const string LaunchConfigurations = """{"configurations":[{"name":"Launch","type":"fake","request":"launch","program":"/work/app"}]}""";

    /// <summary>
    /// Runs <paramref name="body"/> on the UI thread in a shell over a fresh engine whose debug adapter starts connect to
    /// <paramref name="adapter"/>. The engine's trust and configuration gates run unchanged; the workspace is the one on
    /// <paramref name="temp"/>, trusted when <paramref name="trusted"/>.
    /// </summary>
    internal static void WithLiveShell(TempWorkspace temp, FakeDebugAdapter adapter, bool adapterConfigured, bool trusted, Func<ShellWindow, GerrisEngine, Task> body) =>
        UiSession.RunAsync(async () =>
        {
            temp.WriteText("adapter/fake", string.Empty);
            var providers = adapterConfigured ? new Dictionary<string, ProviderCommand> { ["fake"] = new(temp.PathOf("adapter/fake")) } : null;
            using var data = TempWorkspace.Create();
            var options = new EngineOptions(EngineHost.Desktop, DataDirectory: data.Root, DebugAdapters: providers)
            {
                AdapterProcessStarter = _ => OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput)),
            };
            using var engine = GerrisEngine.Create(options);
            engine.Workspaces.Open(temp.Root, watch: false);
            if (trusted)
            {
                Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            }

            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            ShellTesting.Settle(shell);
            await body(shell, engine);
            shell.Close();
        });

    /// <summary>
    /// Plays the adapter side of an engine start <paramref name="starting"/>: initialize, launch, initialized, the
    /// configuration step (<c>setBreakpoints</c>, answered with <paramref name="breakpointsBody"/>, when the store has
    /// breakpoints), configurationDone, then the launch response. Fails the test unless the start succeeds.
    /// </summary>
    internal static async Task PlayEngineStartAsync(this FakeDebugAdapter adapter, Task<OperationResult<JsonElement?>> starting, string? breakpointsBody = null)
    {
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        if (starting.IsCompleted)
        {
            var ended = await starting;
            throw new AssertFailedException($"The engine start ended before launch: {ended.Error?.Code} {ended.Error?.Message}");
        }

        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        if (breakpointsBody is not null)
        {
            await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), breakpointsBody);
        }

        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var result = await starting.WaitAsync(Patience);
        if (!result.IsSuccess)
        {
            throw new AssertFailedException($"The engine start failed: {result.Error!.Message}");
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
