using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Core.Paths;
using Gerris.Engine;

namespace Gerris.Desktop.Build;

/// <summary>
/// The two calls every execution panel makes: invoke a registered command and grant trust. Both run on a worker thread
/// (the command handlers and the trust store do file and process work) and return the message to show, or null.
/// </summary>
internal static class PanelCommands
{
    public static async Task<string?> InvokeAsync(GerrisEngine engine, string commandId)
    {
        var result = await Task.Run(async () => await engine.Commands.InvokeAsync(commandId, null, new CommandContext("desktop"), CancellationToken.None));
        return result.Error?.Message;
    }

    public static async Task<OperationResult<JsonElement?>> InvokeResultAsync(GerrisEngine engine, string commandId) =>
        await Task.Run(async () => await engine.Commands.InvokeAsync(commandId, null, new CommandContext("desktop"), CancellationToken.None));

    public static async Task<string?> GrantTrustAsync(GerrisEngine engine, WorkspaceRoot root)
    {
        var granted = await Task.Run(() => engine.Trust?.Grant(root));
        return granted?.Error?.Message;
    }
}
