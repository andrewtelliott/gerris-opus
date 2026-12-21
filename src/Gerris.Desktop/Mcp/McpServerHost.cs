using System.Collections;
using System.Text.Json;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.Engine;
using Gerris.Mcp;

namespace Gerris.Desktop.Mcp;

/// <summary>
/// The desktop's own MCP endpoint (G-285). It is off until the user starts it, through the MCP panel or
/// <see cref="ToggleCommand"/>. It serves the same engine the UI edits, so an external client sees the buffers and debug
/// state the user sees. Starting writes a new owner-only token file at <see cref="TokenPath"/>; stopping cancels
/// the listener, waits until it releases the port, and deletes the token file. Only the UI thread calls it.
/// </summary>
internal sealed class McpServerHost : IDisposable
{
    /// <summary>Starts the server when it is off and stops it when it is on. UI-only: an MCP client cannot start its own endpoint.</summary>
    public const string ToggleCommand = "gerris.mcp.toggle-server";

    private static readonly TimeSpan CompletedOperationRetention = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(5);

    private readonly GerrisEngine _engine;
    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource? _cancellation;
    private Task? _serving;
    private McpOperations? _operations;
    private int _disposed;

    public McpServerHost(GerrisEngine engine, string tokenPath)
    {
        _engine = engine;
        TokenPath = tokenPath;
        _dispatcher = Dispatcher.UIThread;
        _engine.Commands.Register(new CommandDescriptor(ToggleCommand, "Toggle MCP Server", "Tools", UiOnly: true), async (_, _, _) =>
        {
            var result = _dispatcher.CheckAccess() ? await ToggleAsync() : await _dispatcher.InvokeAsync(() => ToggleAsync());
            return result.IsSuccess
                ? OperationResult.Success<JsonElement?>(null)
                : OperationResult<JsonElement?>.Failure(result.Error);
        });
    }

    /// <summary>The profile a started server grants. Changed only while the server is off.</summary>
    public McpProfile Profile { get; set; } = McpProfile.ReadOnly;

    /// <summary>Where the token file is written. The token itself is never shown in the UI.</summary>
    public string TokenPath { get; }

    /// <summary>The full endpoint URL while running; null when off.</summary>
    public string? Endpoint { get; private set; }

    public bool IsRunning => _serving is not null;

    /// <summary>Raised on the UI thread after the server starts, stops or fails to start.</summary>
    public event Action? Changed;

    private async Task<OperationResult<Unit>> ToggleAsync() => IsRunning ? await StopAsync() : await StartAsync();

    private async Task<OperationResult<Unit>> StartAsync()
    {
        var root = _engine.Workspaces.Current?.Root.Path.Value;
        if (root is null)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "Open a workspace before starting the MCP server.");
        }

        string token;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
            // A token left by a run that did not stop cleanly is replaced; this path belongs to this host alone.
            DeleteToken();
            token = OwnerOnlyTokenFile.Create(TokenPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.Internal, $"The MCP token file could not be written to '{TokenPath}': {error.Message}");
        }

        var operations = new McpOperations(TimeProvider.System, CompletedOperationRetention);
        var registry = McpToolTable.CreateRegistry(new SecretRedactor([], EnvironmentVariables()));
        var cancellation = new CancellationTokenSource();
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Port 0: the OS picks a free loopback port, so the desktop never clashes with a headless host on a fixed one.
        var serving = McpHttpHost.RunAsync(0, token, _engine, root, Profile, registry, operations, url => listening.TrySetResult(url), cancellation.Token);
        _serving = serving;
        _cancellation = cancellation;
        _operations = operations;

        var first = await Task.WhenAny(listening.Task, serving);
        if (first != listening.Task)
        {
            var reason = serving.Exception?.GetBaseException().Message ?? "the listener stopped before it was ready";
            Reset();
            return OperationResult<Unit>.Failure(ErrorCodes.Internal, $"The MCP server could not start: {reason}");
        }

        Endpoint = listening.Task.Result;
        Changed?.Invoke();
        return OperationResult.Success();
    }

    private async Task<OperationResult<Unit>> StopAsync()
    {
        _cancellation!.Cancel();
        // The listener's task ends once its requests drain; its exception, if any, was already reported when it started.
        await Task.WhenAny(_serving!);
        Reset();
        return OperationResult.Success();
    }

    private void Reset()
    {
        _cancellation?.Dispose();
        _cancellation = null;
        _serving = null;
        Endpoint = null;
        _operations?.Dispose();
        _operations = null;
        DeleteToken();
        Changed?.Invoke();
    }

    private void DeleteToken()
    {
        try
        {
            File.Delete(TokenPath);
        }
        catch (IOException)
        {
            // Still present; the next start replaces it, and it sits in the user's own data folder.
        }
    }

    /// <summary>Stops the listener on window close and removes the token. The process ends with the window.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cancellation?.Cancel();
        // Bounded, so a listener that will not drain cannot hang window close. WhenAny never throws on a faulted listener.
        if (_serving is not null)
        {
            _ = Task.WhenAny(_serving).Wait(DisposeWait);
        }
        DeleteToken();
    }

    private static IEnumerable<KeyValuePair<string, string?>> EnvironmentVariables() =>
        Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(entry => new KeyValuePair<string, string?>((string)entry.Key, entry.Value as string));
}
