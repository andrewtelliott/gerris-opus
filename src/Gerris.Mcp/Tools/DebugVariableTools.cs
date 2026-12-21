using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Arguments of the variable read rows. A scope row names its frame by <see cref="ThreadId"/>, <see cref="FrameId"/> and
/// <see cref="StopGeneration"/>; a children or value row names its container by <see cref="VariablesReference"/> and the
/// <see cref="StopGeneration"/> it was read in. A container from an earlier stop is stale and is never answered.
/// </summary>
internal sealed class DebugVariableArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public int? ThreadId { get; init; }

    public int? FrameId { get; init; }

    public long? StopGeneration { get; init; }

    public int? VariablesReference { get; init; }

    public string? Name { get; init; }

    public int? Start { get; init; }

    public int? Count { get; init; }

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
[JsonSerializable(typeof(DebugVariableArgs))]
[JsonSerializable(typeof(DebugVariableItem))]
[JsonSerializable(typeof(DebugVariablePage))]
[JsonSerializable(typeof(McpTextPage))]
internal sealed partial class DebugVariableJsonContext : JsonSerializerContext;

/// <summary>Variable read rows (G-267): the locals and globals of a frame, the children of a container, and one value. Read only.</summary>
internal static class DebugVariableTools
{
    private const string VariableSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"threadId":{"type":"integer"},"frameId":{"type":"integer"},"stopGeneration":{"type":"integer"},"variablesReference":{"type":"integer"},"name":{"type":"string"},"start":{"type":"integer"},"count":{"type":"integer"},"cursor":{"type":"string"}},"required":["workspaceId"],"additionalProperties":false}
        """;

    private const int DefaultCount = 100;
    private const int MaxCount = 500;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_local_variables", VariableSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.DebugVariableArgs, (args, workspace, token) => ScopeAsync(call.Session.Engine, args, locals: true, token), ct), DebugVariableJsonContext.Default.DebugVariablePage),
        new("get_global_variables", VariableSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.DebugVariableArgs, (args, workspace, token) => ScopeAsync(call.Session.Engine, args, locals: false, token), ct), DebugVariableJsonContext.Default.DebugVariablePage),
        new("get_variable_children", VariableSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.DebugVariableArgs, (args, workspace, token) => ChildrenAsync(call.Session.Engine, args, token), ct), DebugVariableJsonContext.Default.DebugVariablePage),
        new("get_variable_value", VariableSchema, (call, ct) => call.WithWorkspaceAsync(DebugVariableJsonContext.Default.DebugVariableArgs, (args, workspace, token) => ValueAsync(call.Session.Engine, args, token), ct), DebugVariableJsonContext.Default.McpTextPage),
    ];

    private static async ValueTask<CallToolResult> ScopeAsync(GerrisEngine engine, DebugVariableArgs args, bool locals, CancellationToken cancellationToken)
    {
        if (args.ThreadId is null || args.FrameId is null || args.StopGeneration is null)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, "This variable row needs threadId, frameId and stopGeneration."));
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var session = resolved.Value.Session;
        var frame = new StackFrameHandle(args.ThreadId.Value, args.FrameId.Value, args.StopGeneration.Value);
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

        return await ReadAsync(session, new VariablesHandle(scope.VariablesReference, scope.Frame.StopGeneration), args, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> ChildrenAsync(GerrisEngine engine, DebugVariableArgs args, CancellationToken cancellationToken)
    {
        var container = ContainerOf(args);
        if (!container.IsSuccess)
        {
            return McpResults.Failure(container.Error);
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        return await ReadAsync(resolved.Value.Session, container.Value, args, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> ValueAsync(GerrisEngine engine, DebugVariableArgs args, CancellationToken cancellationToken)
    {
        var container = ContainerOf(args);
        if (!container.IsSuccess)
        {
            return McpResults.Failure(container.Error);
        }

        if (string.IsNullOrEmpty(args.Name))
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, "get_variable_value needs a name."));
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var found = await FindAsync(resolved.Value.Session, container.Value, args.Name, cancellationToken).ConfigureAwait(false);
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
    private static async ValueTask<CallToolResult> ReadAsync(DebugSession session, VariablesHandle container, DebugVariableArgs args, CancellationToken cancellationToken)
    {
        var start = args.Start ?? 0;
        var count = args.Count ?? DefaultCount;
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
        var page = McpPaging.Items(items, DebugInspectTools.Digest(items.Select(item => $"{item.Name}:{item.VariablesReference}:{item.Value}")), args.Cursor, DebugVariableJsonContext.Default.DebugVariableItem);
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

    private static OperationResult<VariablesHandle> ContainerOf(DebugVariableArgs args)
    {
        if (args.VariablesReference is null || args.StopGeneration is null)
        {
            return OperationResult<VariablesHandle>.Failure(ErrorCodes.InvalidArgument, "This variable row needs variablesReference and stopGeneration.");
        }

        return OperationResult.Success(new VariablesHandle(args.VariablesReference.Value, args.StopGeneration.Value));
    }

    /// <summary>A DAP scope names its kind through <c>presentationHint</c>, or only through its name (<c>Locals</c>, <c>Globals</c>).</summary>
    private static bool IsScope(DebugScope scope, string kind) =>
        string.Equals(scope.PresentationHint, kind, StringComparison.OrdinalIgnoreCase) || string.Equals(scope.Name, kind, StringComparison.OrdinalIgnoreCase);

    private static DebugVariableItem Item(DebugVariable variable) =>
        new(variable.Name, variable.Value, variable.Type, variable.Children.Reference, variable.Children.Generation, variable.HasChildren, variable.NamedVariables, variable.IndexedVariables, variable.EvaluateName);
}
