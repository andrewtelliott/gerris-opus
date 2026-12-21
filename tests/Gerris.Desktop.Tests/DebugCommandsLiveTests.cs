using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Debugging;

namespace Gerris.Desktop.Tests;

/// <summary>
/// The debug commands the toolbar and MCP share, invoked through a <see cref="CommandRegistry"/> against a session
/// that a test-owned <see cref="DebugSessionManager"/> runs on the in-memory fake adapter.
/// </summary>
[TestClass]
public sealed class DebugCommandsLiveTests
{
    private static readonly string Json = """{"name":"Launch","type":"fake","request":"launch","program":"/work/app"}""";

    [TestMethod]
    public async Task StepOver_WhileStopped_SendsNextToAdapter()
    {
        var adapter = new FakeDebugAdapter();
        var (manager, commands) = Create(adapter);
        var session = await StartAsync(manager, adapter);
        await adapter.StopAsync(session.Session);

        var stepping = commands.InvokeAsync(DebugCommands.StepOver, null, CommandContext.Desktop, CancellationToken.None).AsTask();
        await adapter.RespondAsync(await adapter.ReceiveAsync("next"));
        var result = await stepping.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.IsTrue(result.IsSuccess, result.Error?.Message);
    }

    [TestMethod]
    public async Task Pause_WhileRunningWithNoSelectedThread_FailsWithNoThread()
    {
        var adapter = new FakeDebugAdapter();
        var (manager, commands) = Create(adapter);
        await StartAsync(manager, adapter);

        var result = await commands.InvokeAsync(DebugCommands.Pause, null, CommandContext.Desktop, CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("no_thread", result.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task StepOver_WhileRunning_FailsWithInvalidState()
    {
        var adapter = new FakeDebugAdapter();
        var (manager, commands) = Create(adapter);
        await StartAsync(manager, adapter);

        var result = await commands.InvokeAsync(DebugCommands.StepOver, null, CommandContext.Desktop, CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
    }

    [TestMethod]
    public async Task Stop_ActiveSession_DisconnectsAndLeavesNoActiveSession()
    {
        var adapter = new FakeDebugAdapter();
        var (manager, commands) = Create(adapter);
        await StartAsync(manager, adapter);

        var stopping = commands.InvokeAsync(DebugCommands.Stop, null, CommandContext.Desktop, CancellationToken.None).AsTask();
        await adapter.RespondAsync(await adapter.ReceiveAsync("disconnect"));
        var result = await stopping.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.IsTrue(result.IsSuccess, result.Error?.Message);
        Assert.IsNull(manager.Active);
    }

    private static (DebugSessionManager Manager, CommandRegistry Commands) Create(FakeDebugAdapter adapter)
    {
        var manager = new DebugSessionManager((_, _) => ValueTask.FromResult(
            OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput))));
        var commands = new CommandRegistry();
        DebugCommands.Register(commands, manager, _ => null, () => null);
        return (manager, commands);
    }

    /// <summary>Plays a complete start through the manager: the same handshake as <see cref="DebugTestHarness.StartWithAsync"/>.</summary>
    private static async Task<ManagedDebugSession> StartAsync(DebugSessionManager manager, FakeDebugAdapter adapter)
    {
        var configuration = DebugConfiguration.Parse(Json, DebugTestHarness.Catalog).Value;
        var starting = manager.StartAsync(configuration);
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), """{"supportsConfigurationDoneRequest":true}""");
        var launch = await adapter.ReceiveAsync(configuration.Command);
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var result = await starting.WaitAsync(TimeSpan.FromSeconds(30));
        return result.Value ?? throw new AssertFailedException($"The start failed: {result.Error?.Message}");
    }
}
