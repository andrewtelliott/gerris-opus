using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>How the client presents itself to debug adapters and how long it waits for them.</summary>
public sealed record DebugSessionOptions
{
    /// <summary>DAP <c>clientID</c>.</summary>
    public string ClientId { get; init; } = "gerris";

    /// <summary>DAP <c>clientName</c>.</summary>
    public string ClientName { get; init; } = "Gerris";

    /// <summary>DAP <c>locale</c> (ISO-639, e.g. en-US) for the adapter's messages.</summary>
    public string Locale { get; init; } = "en-US";

    /// <summary>How long a request waits for its response unless the caller passes another limit.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// One debug session with one debug adapter, over the adapter's output and input streams (not owned).
/// Follows the Debug Adapter Protocol 1.71 (https://microsoft.github.io/debug-adapter-protocol/specification,
/// captured 2026-12-14). Thread-safe; events are raised on the connection's read loop and must not block.
/// </summary>
public sealed class DebugSession : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly DapConnection _connection;
    private readonly DebugSessionOptions _options;
    private DebugAdapterCapabilities _capabilities = DebugAdapterCapabilities.None;
    private OperationError? _initializeError;
    private bool _initializeSent;
    private bool _initialized;

    /// <param name="fromAdapter">The adapter's output (its stdout in single-session mode).</param>
    /// <param name="toAdapter">The adapter's input (its stdin in single-session mode).</param>
    public DebugSession(Stream fromAdapter, Stream toAdapter, DebugConfiguration configuration, DebugSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Configuration = configuration;
        _options = options ?? new DebugSessionOptions();
        _connection = new DapConnection(fromAdapter, toAdapter, OnEvent, _ => { }, _options.Time);
    }

    public DebugConfiguration Configuration { get; }

    /// <summary>
    /// What the adapter supports: empty until <c>initialize</c> is answered, then the adapter's response as updated
    /// by its <c>capabilities</c> events.
    /// </summary>
    public DebugAdapterCapabilities Capabilities
    {
        get
        {
            lock (_gate)
            {
                return _capabilities;
            }
        }
    }

    /// <summary>Raised when the adapter's capabilities become known or change.</summary>
    public event Action<DebugAdapterCapabilities>? CapabilitiesChanged;

    /// <summary>
    /// Sends <c>initialize</c> (once per session, before any other request) and records the adapter's
    /// capabilities. A failure ends the session.
    /// </summary>
    internal async Task<OperationResult<DebugAdapterCapabilities>> InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_initializeSent)
            {
                return InvalidState("already_initialized", "The initialize request may only be sent once per debug session.");
            }

            _initializeSent = true;
        }

        _connection.Start();
        var arguments = new InitializeRequestArguments
        {
            ClientId = _options.ClientId,
            ClientName = _options.ClientName,
            AdapterId = Configuration.Type,
            Locale = _options.Locale,
            LinesStartAt1 = true,
            ColumnsStartAt1 = true,
            PathFormat = "path",
        };
        var response = await _connection.RequestAsync(
            DapCommands.Initialize, arguments, DapJsonContext.Default.InitializeRequestArguments, _options.RequestTimeout, cancellationToken, OnInitializeResponse).ConfigureAwait(false);

        OperationError? error;
        DebugAdapterCapabilities capabilities;
        lock (_gate)
        {
            error = response.Error ?? _initializeError;
            capabilities = _capabilities;
        }

        if (error is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            return error;
        }

        return OperationResult.Success(capabilities);
    }

    /// <summary>
    /// Sends a request to the adapter and returns the response body. Rejected without contacting the adapter when
    /// the session is not initialized (<c>invalid_state</c>) or the adapter did not report the capability the
    /// request depends on (<c>unsupported</c>, details <c>reason=capability_missing</c>, <c>command</c>,
    /// <c>capability</c>). A null <paramref name="timeout"/> uses <see cref="DebugSessionOptions.RequestTimeout"/>.
    /// </summary>
    public Task<OperationResult<JsonElement>> RequestAsync(
        string command,
        JsonElement arguments = default,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        return Reject(command) is { } rejection
            ? Task.FromResult(OperationResult<JsonElement>.Failure(rejection))
            : _connection.RequestAsync(command, arguments, timeout ?? _options.RequestTimeout, cancellationToken);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private OperationError? Reject(string command)
    {
        if (command is DapCommands.Initialize or DapCommands.Launch or DapCommands.Attach or DapCommands.ConfigurationDone)
        {
            return InvalidState("lifecycle_command", $"'{command}' is sent by the debug session itself while it starts.");
        }

        bool initialized;
        DebugAdapterCapabilities capabilities;
        lock (_gate)
        {
            initialized = _initialized;
            capabilities = _capabilities;
        }

        // "Until the debug adapter has responded with an `initialize` response, the client must not send any
        // additional requests or events to the debug adapter."
        if (!initialized)
        {
            return InvalidState("not_initialized", $"'{command}' cannot be sent before the debug adapter has answered initialize.");
        }

        if (DapCommands.MissingCapability(command, capabilities) is { } capability)
        {
            return new OperationError(ErrorCodes.Unsupported, $"The '{Configuration.Type}' debug adapter does not support '{command}' (capability {capability}).", new Dictionary<string, string>
            {
                ["reason"] = "capability_missing",
                ["command"] = command,
                ["capability"] = capability,
            });
        }

        return null;
    }

    /// <summary>Runs on the read loop, so the capabilities are in place before any later message is handled.</summary>
    private void OnInitializeResponse(OperationResult<JsonElement> response)
    {
        if (!response.IsSuccess)
        {
            return;
        }

        var parsed = DebugAdapterCapabilities.Parse(response.Value);
        lock (_gate)
        {
            _initializeError = parsed.Error;
            _initialized = parsed.IsSuccess;
        }

        if (parsed.IsSuccess)
        {
            SetCapabilities(parsed.Value);
        }
    }

    private void OnEvent(DapEvent message)
    {
        switch (message.Event)
        {
            case "capabilities":
                // "Only changed capabilities need to be included, all other capabilities keep their values."
                // The event is a hint, so one that does not match the specification is ignored.
                if (message.Body.ValueKind == JsonValueKind.Object && message.Body.TryGetProperty("capabilities", out var changed)
                    && Capabilities.Merge(changed) is { IsSuccess: true } merged)
                {
                    SetCapabilities(merged.Value);
                }

                break;
        }
    }

    private void SetCapabilities(DebugAdapterCapabilities capabilities)
    {
        lock (_gate)
        {
            _capabilities = capabilities;
        }

        _connection.CancelRequestSupported = capabilities.Supports(DapCapability.SupportsCancelRequest);
        CapabilitiesChanged?.Invoke(capabilities);
    }

    private static OperationError InvalidState(string reason, string message) =>
        new(ErrorCodes.InvalidState, message, new Dictionary<string, string> { ["reason"] = reason });
}
