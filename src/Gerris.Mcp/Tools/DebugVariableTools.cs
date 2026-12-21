using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Arguments of <c>get_local_variables</c> and <c>get_global_variables</c>. The frame is named by <see cref="ThreadId"/>, <see cref="FrameId"/> and
/// the <see cref="StopGeneration"/> it was read in; a frame from an earlier stop is stale and is never answered.
/// </summary>
internal sealed class ScopeVariablesArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required int ThreadId { get; init; }

    public required int FrameId { get; init; }

    public required long StopGeneration { get; init; }

    public int? Start { get; init; }

    public int? Count { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>
/// Arguments of <c>get_variable_children</c>. The container is named by <see cref="VariablesReference"/> and the <see cref="StopGeneration"/>
/// it was read in; a container from an earlier stop is stale and is never answered.
/// </summary>
internal sealed class ChildrenArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required int VariablesReference { get; init; }

    public required long StopGeneration { get; init; }

    public int? Start { get; init; }

    public int? Count { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>get_variable_value</c>: the variable <see cref="Name"/> inside the container named as in <see cref="ChildrenArgs"/>.</summary>
internal sealed class ValueArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required int VariablesReference { get; init; }

    public required long StopGeneration { get; init; }

    public required string Name { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>
/// One DAP <c>Variable</c>. <see cref="VariablesReference"/> is readable only in <see cref="StopGeneration"/>; 0 means no
/// children. <see cref="Value"/> is the adapter's rendering; a value too large for one page is read with <c>get_variable_value</c>.
/// </summary>
internal sealed record DebugVariableItem(string Name, string Value, string? Type, int VariablesReference, long StopGeneration, bool HasChildren, int? NamedVariables, int? IndexedVariables, string? EvaluateName);

/// <summary>
/// One window of children, from index <c>start</c>. Follow <see cref="NextCursor"/> while it is set to read the rest of the window;
/// when it is null and <see cref="NextStart"/> is set, call again with <c>start = NextStart</c> for the next window.
/// </summary>
internal sealed record DebugVariablePage(IReadOnlyList<DebugVariableItem> Items, int? NextStart, string? NextCursor);

/// <summary>The source-generated JSON contract of the variable group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ScopeVariablesArgs))]
[JsonSerializable(typeof(ChildrenArgs))]
[JsonSerializable(typeof(ValueArgs))]
[JsonSerializable(typeof(DebugVariableItem))]
[JsonSerializable(typeof(DebugVariablePage))]
[JsonSerializable(typeof(McpTextPage))]
internal sealed partial class DebugVariableJsonContext : JsonSerializerContext;

/// <summary>Variable read rows (G-267): the locals and globals of a frame, the children of a container, and one value. Read only.</summary>
internal static class DebugVariableTools
{
    private const string ScopeSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"threadId":{"type":"integer"},"frameId":{"type":"integer"},"stopGeneration":{"type":"integer"},"start":{"type":"integer"},"count":{"type":"integer"},"cursor":{"type":"string"}},"required":["workspaceId","threadId","frameId","stopGeneration"],"additionalProperties":false}
        """;

    private const string ChildrenSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"variablesReference":{"type":"integer"},"stopGeneration":{"type":"integer"},"start":{"type":"integer"},"count":{"type":"integer"},"cursor":{"type":"string"}},"required":["workspaceId","variablesReference","stopGeneration"],"additionalProperties":false}
        """;

    private const string ValueSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"variablesReference":{"type":"integer"},"stopGeneration":{"type":"integer"},"name":{"type":"string"},"cursor":{"type":"string"}},"required":["workspaceId","variablesReference","stopGeneration","name"],"additionalProperties":false}
        """;

    private const int DefaultCount = 100;
    private const int MaxCount = 500;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_local_variables", ScopeSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.ScopeVariablesArgs, (args, workspace, token) => ScopeAsync(call.Session.Engine, args, locals: true, token), ct), DebugVariableJsonContext.Default.DebugVariablePage),
        new("get_global_variables", ScopeSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.ScopeVariablesArgs, (args, workspace, token) => ScopeAsync(call.Session.Engine, args, locals: false, token), ct), DebugVariableJsonContext.Default.DebugVariablePage),
        new("get_variable_children", ChildrenSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.ChildrenArgs, (args, workspace, token) => ChildrenAsync(call.Session.Engine, args, token), ct), DebugVariableJsonContext.Default.DebugVariablePage),
        new("get_variable_value", ValueSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.ValueArgs, (args, workspace, token) => ValueAsync(call.Session.Engine, args, token), ct), DebugVariableJsonContext.Default.McpTextPage),
    ];

    private static async ValueTask<CallToolResult> ScopeAsync(GerrisEngine engine, ScopeVariablesArgs args, bool locals, CancellationToken cancellationToken)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var session = resolved.Value.Session;
        var frame = new StackFrameHandle(args.ThreadId, args.FrameId, args.StopGeneration);
        var scopes = await session.ScopesAsync(frame, cancellationToken).ConfigureAwait(false);
        if (!scopes.IsSuccess)
        {
            return McpResults.Failure(scopes.Error);
        }

        var scope = scopes.Value.FirstOrDefault(candidate => IsScope(candidate, locals ? "locals" : "globals"));
        if (scope is null)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.Unsupported, locals ? "The frame has no locals scope." : "The frame has no globals scope.", new Dictionary<string, string> { ["reason"] = locals ? "no_locals_scope" : "no_globals_scope" }));
        }

        return await ReadAsync(session, new VariablesHandle(scope.VariablesReference, scope.Frame.StopGeneration), args.Start, args.Count, args.Cursor, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> ChildrenAsync(GerrisEngine engine, ChildrenArgs args, CancellationToken cancellationToken)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var container = new VariablesHandle(args.VariablesReference, args.StopGeneration);
        return await ReadAsync(resolved.Value.Session, container, args.Start, args.Count, args.Cursor, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> ValueAsync(GerrisEngine engine, ValueArgs args, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(args.Name))
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, "get_variable_value needs a name."));
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var container = new VariablesHandle(args.VariablesReference, args.StopGeneration);
        var found = await FindAsync(resolved.Value.Session, container, args.Name, cancellationToken).ConfigureAwait(false);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        if (found.Value is null)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.NotFound, "The container has no variable with that name.", new Dictionary<string, string> { ["reason"] = "variable_not_found" }));
        }

        var text = McpPaging.Text(found.Value.Value, DebugInspectTools.Digest([found.Value.Name, found.Value.Value]), args.Cursor);
        if (!text.IsSuccess)
        {
            return McpResults.Failure(text.Error);
        }

        return McpResults.Success(text.Value, DebugVariableJsonContext.Default.McpTextPage);
    }

    /// <summary>Reads one window of children of <paramref name="container"/> and pages it over the response cap.</summary>
    private static async ValueTask<CallToolResult> ReadAsync(DebugSession session, VariablesHandle container, int? startArgument, int? countArgument, string? cursor, CancellationToken cancellationToken)
    {
        var start = startArgument ?? 0;
        var count = countArgument ?? DefaultCount;
        if (count is < 1 or > MaxCount)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, $"count must be between 1 and {MaxCount}.", new Dictionary<string, string> { ["reason"] = "count_out_of_range" }));
        }

        var window = await session.GetVariablesAsync(container, start: start, count: count, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!window.IsSuccess)
        {
            return McpResults.Failure(window.Error);
        }

        var items = window.Value.Variables.Select(Item).ToList();
        var page = McpPaging.Items(items, DebugInspectTools.Digest(items.Select(item => $"{item.Name}:{item.VariablesReference}:{item.Value}")), cursor, DebugVariableJsonContext.Default.DebugVariableItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        var nextStart = window.Value.HasMore ? start + items.Count : (int?)null;
        return McpResults.Success(new DebugVariablePage(page.Value.Items, nextStart, page.Value.NextCursor), DebugVariableJsonContext.Default.DebugVariablePage);
    }

    /// <summary>Searches the children of <paramref name="container"/> for <paramref name="name"/>, window by window.</summary>
    private static async Task<OperationResult<DebugVariable?>> FindAsync(DebugSession session, VariablesHandle container, string name, CancellationToken cancellationToken)
    {
        var start = 0;
        while (true)
        {
            var window = await session.GetVariablesAsync(container, start: start, count: MaxCount, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!window.IsSuccess)
            {
                return OperationResult<DebugVariable?>.Failure(window.Error);
            }

            var match = window.Value.Variables.FirstOrDefault(variable => variable.Name == name);
            if (match is not null)
            {
                return OperationResult.Success<DebugVariable?>(match);
            }

            if (!window.Value.HasMore || window.Value.Variables.Count == 0)
            {
                return OperationResult.Success<DebugVariable?>(null);
            }

            start += window.Value.Variables.Count;
        }
    }

    /// <summary>A DAP scope names its kind through <c>presentationHint</c>, or only through its name (<c>Locals</c>, <c>Globals</c>).</summary>
    private static bool IsScope(DebugScope scope, string kind) =>
        string.Equals(scope.PresentationHint, kind, StringComparison.OrdinalIgnoreCase) || string.Equals(scope.Name, kind, StringComparison.OrdinalIgnoreCase);

    private static DebugVariableItem Item(DebugVariable variable) =>
        new(variable.Name, variable.Value, variable.Type, variable.Children.Reference, variable.Children.Generation, variable.HasChildren, variable.NamedVariables, variable.IndexedVariables, variable.EvaluateName);
}
