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

    /// <summary>
    /// Starts an adapter's <c>runInTerminal</c> request; its result is the launched process id, or a refusal the
    /// adapter receives as a DAP error. Null (the default) leaves the request unsupported and does not announce it.
    /// </summary>
    public Func<RunInTerminalRequest, OperationResult<int>>? RunInTerminal { get; init; }

    /// <summary>
    /// How long <see cref="DebugSession.StartAsync"/> waits, after <c>initialize</c> is answered, for the adapter to
    /// accept configuration and answer <c>launch</c>/<c>attach</c>.
    /// </summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// One debug session with one debug adapter, over the adapter's output and input streams (not owned).
/// Follows the Debug Adapter Protocol 1.71 (https://microsoft.github.io/debug-adapter-protocol/specification,
/// captured 2026-12-14). Thread-safe; events are raised in order and their handlers must not block.
/// <para>
/// <see cref="State"/> follows <see cref="DebugSessionStateMachine"/>: <c>stopped</c>, <c>continued</c> and
/// <c>terminated</c> events, successful requests that imply execution continues (<c>continue</c>, the step
/// requests), a successful <c>disconnect</c> and the end of the connection drive it. Requests that are illegal
/// in the current state are rejected without contacting the adapter.
/// </para>
/// </summary>
public sealed partial class DebugSession : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _configurationSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DapConnection _connection;
    private readonly DebugSessionOptions _options;
    private DebugAdapterCapabilities _capabilities = DebugAdapterCapabilities.None;
    private DebugSessionState _state = DebugSessionState.Starting;
    private long _stopGeneration;
    private OperationError? _initializeError;
    private bool _configurable;
    private bool _initializeSent;
    private bool _initialized;

    /// <param name="fromAdapter">The adapter's output (its stdout in single-session mode).</param>
    /// <param name="toAdapter">The adapter's input (its stdin in single-session mode).</param>
    public DebugSession(Stream fromAdapter, Stream toAdapter, DebugConfiguration configuration, DebugSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Configuration = configuration;
        _options = options ?? new DebugSessionOptions();
        _connection = new DapConnection(fromAdapter, toAdapter, OnEvent, OnClosed, _options.Time, runInTerminal: _options.RunInTerminal);
    }

    public DebugConfiguration Configuration { get; }

    public DebugSessionState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Identifies one uninterrupted suspension of the debuggee. Incremented, together with <see cref="State"/>,
    /// every time the session enters <see cref="DebugSessionState.Stopped"/> and every time it leaves it, and
    /// when a single thread resumes while the session stays stopped for others; a further <c>stopped</c> event
    /// while stopped does not change it. Frame, scope and variable handles belong to the generation they were
    /// read in and are stale in every other one (DAP overview, "Lifetime of Objects References": "Once execution
    /// resumes, object references become invalid and DAP clients must not use them").
    /// </summary>
    public long StopGeneration
    {
        get
        {
            lock (_gate)
            {
                return _stopGeneration;
            }
        }
    }

    /// <summary>
    /// Raised for every change of <see cref="State"/>, in transition order, while the session's lock is held:
    /// handlers must return quickly and must not wait for the session.
    /// </summary>
    public event Action<DebugSessionStateChange>? StateChanged;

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
            SupportsVariableType = true,
            SupportsVariablePaging = true,
            SupportsRunInTerminalRequest = _options.RunInTerminal is null ? null : true,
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
    /// the adapter did not report the capability the request depends on (<c>unsupported</c>, details
    /// <c>reason=capability_missing</c>, <c>command</c>, <c>capability</c>) or the request is illegal now
    /// (<c>invalid_state</c>, details <c>reason</c> = <c>not_initialized</c>, <c>lifecycle_command</c>,
    /// <c>illegal_in_state</c> with <c>state</c>, or <c>not_configurable</c> for a configuration request before the
    /// adapter's <c>initialized</c> event). A null <paramref name="timeout"/> uses
    /// <see cref="DebugSessionOptions.RequestTimeout"/>.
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
            : _connection.RequestAsync(command, arguments, timeout ?? _options.RequestTimeout, cancellationToken, StateEffect(command, arguments));
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private OperationError? Reject(string command)
    {
        if (command is DapCommands.Initialize or DapCommands.Launch or DapCommands.Attach or DapCommands.ConfigurationDone)
        {
            return InvalidState("lifecycle_command", $"'{command}' is sent by the debug session itself while it starts.");
        }

        bool initialized;
        bool configurable;
        DebugSessionState state;
        DebugAdapterCapabilities capabilities;
        lock (_gate)
        {
            initialized = _initialized;
            configurable = _configurable;
            state = _state;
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

        if (!DebugSessionStateMachine.Allows(state, command))
        {
            var stateName = state.ToString().ToLowerInvariant();
            return new OperationError(ErrorCodes.InvalidState, $"'{command}' is not allowed while the debug session is {stateName}.", new Dictionary<string, string>
            {
                ["reason"] = "illegal_in_state",
                ["command"] = command,
                ["state"] = stateName,
            });
        }

        if (!configurable && DebugSessionStateMachine.IsConfigurationRequest(command))
        {
            return InvalidState("not_configurable", $"'{command}' cannot be sent before the debug adapter has sent the initialized event.");
        }

        return null;
    }

    /// <summary>What a successful response to <paramref name="command"/> means for the session state.</summary>
    private Action<OperationResult<JsonElement>>? StateEffect(string command, JsonElement arguments)
    {
        switch (command)
        {
            case DapCommands.Disconnect:
                return OnDisconnectResponse;

            // "a debug adapter is not expected to send [the continued] event in response to a request that
            // implies that execution continues"; the step requests answer first and report `stopped` afterwards.
            case "continue" or "reverseContinue" or "next" or "stepIn" or "stepOut" or "stepBack":
                return ResumeEffect(command, arguments);

            default:
                return null;
        }
    }

    private void OnDisconnectResponse(OperationResult<JsonElement> response)
    {
        if (response.IsSuccess)
        {
            Apply(DebugSessionTrigger.Terminated);
        }
    }

    /// <summary>
    /// <c>allThreadsContinued: false</c> (continue response, continued event): "not all threads were resumed", so
    /// only the request's or event's own thread runs again.
    /// </summary>
    private static bool LeavesThreadsStopped(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty("allThreadsContinued", out var allThreadsContinued)
        && allThreadsContinued.ValueKind == JsonValueKind.False;

    /// <summary>Applies a trigger if the state machine allows it; illegal triggers change nothing.</summary>
    private void Apply(DebugSessionTrigger trigger)
    {
        lock (_gate)
        {
            if (DebugSessionStateMachine.TryTransition(_state, trigger, out var next) && next != _state)
            {
                var change = new DebugSessionStateChange(_state, next, trigger);
                _state = next;
                if (next == DebugSessionState.Terminated)
                {
                    _terminated.TrySetResult();
                }

                OnTransition(change);
                StateChanged?.Invoke(change);
            }
        }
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
            case "initialized":
                lock (_gate)
                {
                    _configurable = true;
                }

                _configurationSignal.TrySetResult();
                break;

            case "stopped":
                OnStopped(message.Body);
                break;

            case "continued":
                OnResumed(Int32Property(message.Body, "threadId"), LeavesThreadsStopped(message.Body));
                break;

            case "thread":
                OnThreadEvent(message.Body);
                break;

            case "terminated":
                Apply(DebugSessionTrigger.Terminated);
                break;

            case "breakpoint":
                OnBreakpointEvent(message.Body);
                break;

            case "output":
                OnOutput(message.Body);
                break;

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

    private void OnClosed(OperationError reason)
    {
        Apply(DebugSessionTrigger.Terminated);
        _configurationSignal.TrySetResult();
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
