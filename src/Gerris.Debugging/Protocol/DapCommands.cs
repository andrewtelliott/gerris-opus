using System.Collections.Frozen;

namespace Gerris.Debugging.Protocol;

/// <summary>
/// DAP request commands and the capability each one depends on. Source: the request descriptions of the Debug
/// Adapter Protocol 1.71 schema ("Clients should only call this request if the corresponding capability `…` is
/// true"), captured 2026-12-14; the contract test derives the same table from the vendored schema.
/// </summary>
public static class DapCommands
{
    public const string Initialize = "initialize";
    public const string Launch = "launch";
    public const string Attach = "attach";
    public const string ConfigurationDone = "configurationDone";
    public const string Disconnect = "disconnect";
    public const string Terminate = "terminate";
    public const string Restart = "restart";
    public const string SetExceptionBreakpoints = "setExceptionBreakpoints";

    private static readonly FrozenDictionary<string, string> RequiredCapabilities = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cancel"] = DapCapability.SupportsCancelRequest,
        [ConfigurationDone] = DapCapability.SupportsConfigurationDoneRequest,
        [Restart] = DapCapability.SupportsRestartRequest,
        [Terminate] = DapCapability.SupportsTerminateRequest,
        ["breakpointLocations"] = DapCapability.SupportsBreakpointLocationsRequest,
        ["setFunctionBreakpoints"] = DapCapability.SupportsFunctionBreakpoints,
        ["dataBreakpointInfo"] = DapCapability.SupportsDataBreakpoints,
        ["setDataBreakpoints"] = DapCapability.SupportsDataBreakpoints,
        ["setInstructionBreakpoints"] = DapCapability.SupportsInstructionBreakpoints,
        ["stepBack"] = DapCapability.SupportsStepBack,
        ["reverseContinue"] = DapCapability.SupportsStepBack,
        ["restartFrame"] = DapCapability.SupportsRestartFrame,
        ["goto"] = DapCapability.SupportsGotoTargetsRequest,
        ["setVariable"] = DapCapability.SupportsSetVariable,
        ["terminateThreads"] = DapCapability.SupportsTerminateThreadsRequest,
        ["modules"] = DapCapability.SupportsModulesRequest,
        ["loadedSources"] = DapCapability.SupportsLoadedSourcesRequest,
        ["setExpression"] = DapCapability.SupportsSetExpression,
        ["stepInTargets"] = DapCapability.SupportsStepInTargetsRequest,
        ["gotoTargets"] = DapCapability.SupportsGotoTargetsRequest,
        ["completions"] = DapCapability.SupportsCompletionsRequest,
        ["exceptionInfo"] = DapCapability.SupportsExceptionInfoRequest,
        ["readMemory"] = DapCapability.SupportsReadMemoryRequest,
        ["writeMemory"] = DapCapability.SupportsWriteMemoryRequest,
        ["disassemble"] = DapCapability.SupportsDisassembleRequest,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Commands that are only legal when the adapter reported a capability flag.</summary>
    public static IReadOnlyDictionary<string, string> CapabilityGated => RequiredCapabilities;

    /// <summary>
    /// The capability a client needs before sending <paramref name="command"/>, or null when the request is always
    /// available. <c>setExceptionBreakpoints</c> depends on the <c>exceptionBreakpointFilters</c> list being
    /// non-empty rather than on a flag.
    /// </summary>
    public static string? MissingCapability(string command, DebugAdapterCapabilities capabilities)
    {
        if (command == SetExceptionBreakpoints)
        {
            return capabilities.ExceptionBreakpointFilters.Count > 0 ? null : "exceptionBreakpointFilters";
        }

        return RequiredCapabilities.TryGetValue(command, out var capability) && !capabilities.Supports(capability) ? capability : null;
    }
}
