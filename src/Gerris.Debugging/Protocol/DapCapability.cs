namespace Gerris.Debugging.Protocol;

/// <summary>
/// Names of the boolean feature flags of the DAP <c>Capabilities</c> type, in specification order.
/// Spec: Debug Adapter Protocol 1.71, https://microsoft.github.io/debug-adapter-protocol/debugAdapterProtocol.json
/// (captured 2026-12-14; the contract test compares this list with the vendored schema).
/// </summary>
public static class DapCapability
{
    public const string SupportsConfigurationDoneRequest = "supportsConfigurationDoneRequest";
    public const string SupportsFunctionBreakpoints = "supportsFunctionBreakpoints";
    public const string SupportsConditionalBreakpoints = "supportsConditionalBreakpoints";
    public const string SupportsHitConditionalBreakpoints = "supportsHitConditionalBreakpoints";
    public const string SupportsEvaluateForHovers = "supportsEvaluateForHovers";
    public const string SupportsStepBack = "supportsStepBack";
    public const string SupportsSetVariable = "supportsSetVariable";
    public const string SupportsRestartFrame = "supportsRestartFrame";
    public const string SupportsGotoTargetsRequest = "supportsGotoTargetsRequest";
    public const string SupportsStepInTargetsRequest = "supportsStepInTargetsRequest";
    public const string SupportsCompletionsRequest = "supportsCompletionsRequest";
    public const string SupportsModulesRequest = "supportsModulesRequest";
    public const string SupportsRestartRequest = "supportsRestartRequest";
    public const string SupportsExceptionOptions = "supportsExceptionOptions";
    public const string SupportsValueFormattingOptions = "supportsValueFormattingOptions";
    public const string SupportsExceptionInfoRequest = "supportsExceptionInfoRequest";
    public const string SupportTerminateDebuggee = "supportTerminateDebuggee";
    public const string SupportSuspendDebuggee = "supportSuspendDebuggee";
    public const string SupportsDelayedStackTraceLoading = "supportsDelayedStackTraceLoading";
    public const string SupportsLoadedSourcesRequest = "supportsLoadedSourcesRequest";
    public const string SupportsLogPoints = "supportsLogPoints";
    public const string SupportsTerminateThreadsRequest = "supportsTerminateThreadsRequest";
    public const string SupportsSetExpression = "supportsSetExpression";
    public const string SupportsTerminateRequest = "supportsTerminateRequest";
    public const string SupportsDataBreakpoints = "supportsDataBreakpoints";
    public const string SupportsReadMemoryRequest = "supportsReadMemoryRequest";
    public const string SupportsWriteMemoryRequest = "supportsWriteMemoryRequest";
    public const string SupportsDisassembleRequest = "supportsDisassembleRequest";
    public const string SupportsCancelRequest = "supportsCancelRequest";
    public const string SupportsBreakpointLocationsRequest = "supportsBreakpointLocationsRequest";
    public const string SupportsClipboardContext = "supportsClipboardContext";
    public const string SupportsSteppingGranularity = "supportsSteppingGranularity";
    public const string SupportsInstructionBreakpoints = "supportsInstructionBreakpoints";
    public const string SupportsExceptionFilterOptions = "supportsExceptionFilterOptions";
    public const string SupportsSingleThreadExecutionRequests = "supportsSingleThreadExecutionRequests";
    public const string SupportsDataBreakpointBytes = "supportsDataBreakpointBytes";
    public const string SupportsANSIStyling = "supportsANSIStyling";

    public static IReadOnlyList<string> All { get; } =
    [
        SupportsConfigurationDoneRequest, SupportsFunctionBreakpoints, SupportsConditionalBreakpoints,
        SupportsHitConditionalBreakpoints, SupportsEvaluateForHovers, SupportsStepBack, SupportsSetVariable,
        SupportsRestartFrame, SupportsGotoTargetsRequest, SupportsStepInTargetsRequest, SupportsCompletionsRequest,
        SupportsModulesRequest, SupportsRestartRequest, SupportsExceptionOptions, SupportsValueFormattingOptions,
        SupportsExceptionInfoRequest, SupportTerminateDebuggee, SupportSuspendDebuggee, SupportsDelayedStackTraceLoading,
        SupportsLoadedSourcesRequest, SupportsLogPoints, SupportsTerminateThreadsRequest, SupportsSetExpression,
        SupportsTerminateRequest, SupportsDataBreakpoints, SupportsReadMemoryRequest, SupportsWriteMemoryRequest,
        SupportsDisassembleRequest, SupportsCancelRequest, SupportsBreakpointLocationsRequest, SupportsClipboardContext,
        SupportsSteppingGranularity, SupportsInstructionBreakpoints, SupportsExceptionFilterOptions,
        SupportsSingleThreadExecutionRequests, SupportsDataBreakpointBytes, SupportsANSIStyling,
    ];
}
