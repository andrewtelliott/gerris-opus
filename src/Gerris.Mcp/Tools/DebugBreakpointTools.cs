using System.Text.Json.Serialization;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Breakpoints;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Arguments of the breakpoint rows. <see cref="Path"/> is workspace-relative; <see cref="Line"/> is 1-based. Fields a row does
/// not use are ignored. <see cref="SessionId"/> defaults to the session the UI shows (status and exception filters only).
/// </summary>
internal sealed class DebugBreakpointArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? Path { get; init; }

    public int? Line { get; init; }

    public string? Condition { get; init; }

    public string? HitCondition { get; init; }

    public string? LogMessage { get; init; }

    public bool? Enabled { get; init; }

    public string? SessionId { get; init; }

    public string? Cursor { get; init; }

    public IReadOnlyList<DebugExceptionArg>? Filters { get; init; }
}

/// <summary>One exception filter to enable, by the adapter's filter ID, with an optional condition.</summary>
internal sealed class DebugExceptionArg
{
    public required string FilterId { get; init; }

    public string? Condition { get; init; }
}

/// <summary>One breakpoint of the workspace store, as requested; <see cref="Path"/> is workspace-relative.</summary>
internal sealed record DebugBreakpointItem(string Path, int Line, bool Enabled, string? Condition, string? HitCondition, string? LogMessage);

/// <summary>One page of store breakpoints.</summary>
internal sealed record DebugBreakpointPage(IReadOnlyList<DebugBreakpointItem> Items, string? NextCursor);

/// <summary>
/// What the session made of an enabled breakpoint: <see cref="Verified"/> when the adapter set it, at <see cref="ActualLine"/>;
/// otherwise <see cref="ErrorCode"/> and <see cref="ErrorMessage"/> say why (for example <c>unsupported</c> for a condition the adapter cannot honor).
/// </summary>
internal sealed record DebugBreakpointStatus(string Path, int Line, bool Verified, int? ActualLine, string? ErrorCode, string? ErrorMessage);

/// <summary>One page of breakpoint statuses.</summary>
internal sealed record DebugBreakpointStatusPage(IReadOnlyList<DebugBreakpointStatus> Items, string? NextCursor);

/// <summary>How many breakpoints a clear removed.</summary>
internal sealed record DebugClearResult(int Removed);

/// <summary>One exception filter the session holds, and whether the adapter accepted it.</summary>
internal sealed record DebugExceptionItem(string FilterId, string? Condition, bool Verified);

/// <summary>The exception filters the session now holds.</summary>
internal sealed record DebugExceptionBreakpoints(IReadOnlyList<DebugExceptionItem> Filters);

/// <summary>The source-generated JSON contract of the breakpoint group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DebugBreakpointArgs))]
[JsonSerializable(typeof(DebugBreakpointItem))]
[JsonSerializable(typeof(DebugBreakpointPage))]
[JsonSerializable(typeof(DebugBreakpointStatus))]
[JsonSerializable(typeof(DebugBreakpointStatusPage))]
[JsonSerializable(typeof(DebugClearResult))]
[JsonSerializable(typeof(DebugExceptionBreakpoints))]
internal sealed partial class DebugBreakpointJsonContext : JsonSerializerContext;

/// <summary>
/// Breakpoint rows (G-265). The store is the workspace's one <see cref="BreakpointStore"/> that the UI edits, so a change made
/// here is what the UI shows and what every session sends to its adapter. The list, clear and status rows cover breakpoints of
/// this workspace only; a breakpoint the UI set on a file outside it is not visible here and is never removed.
/// </summary>
internal static class DebugBreakpointTools
{
    private const string BreakpointSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"path":{"type":"string"},"line":{"type":"integer"},"condition":{"type":"string"},"hitCondition":{"type":"string"},"logMessage":{"type":"string"},"enabled":{"type":"boolean"},"sessionId":{"type":"string"},"cursor":{"type":"string"},"filters":{"type":"array","items":{"type":"object","properties":{"filterId":{"type":"string"},"condition":{"type":"string"}},"required":["filterId"],"additionalProperties":false}}},"required":["workspaceId"],"additionalProperties":false}
        """;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("set_breakpoint", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(Set(call.Session.Engine, workspace, args)), ct), DebugBreakpointJsonContext.Default.DebugBreakpointItem),
        new("remove_breakpoint", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(Remove(call.Session.Engine, workspace, args)), ct), DebugBreakpointJsonContext.Default.DebugBreakpointItem),
        new("list_breakpoints", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(List(call.Session.Engine, workspace, args)), ct), DebugBreakpointJsonContext.Default.DebugBreakpointPage),
        new("clear_breakpoints", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(Clear(call.Session.Engine, workspace, args)), ct), DebugBreakpointJsonContext.Default.DebugClearResult),
        new("enable_breakpoint", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(SetEnabled(call.Session.Engine, workspace, args, enabled: true)), ct), DebugBreakpointJsonContext.Default.DebugBreakpointItem),
        new("disable_breakpoint", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(SetEnabled(call.Session.Engine, workspace, args, enabled: false)), ct), DebugBreakpointJsonContext.Default.DebugBreakpointItem),
        new("set_breakpoint_condition", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(SetConditions(call.Session.Engine, workspace, args)), ct), DebugBreakpointJsonContext.Default.DebugBreakpointItem),
        new("set_exception_breakpoints", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, _, token) => ExceptionsAsync(call.Session.Engine, args, token), ct), DebugBreakpointJsonContext.Default.DebugExceptionBreakpoints),
        new("get_breakpoint_status", BreakpointSchema, (call, ct) => call.WithWorkspaceAsync(DebugBreakpointJsonContext.Default.DebugBreakpointArgs, (args, workspace, _) => ValueTask.FromResult(Status(call.Session.Engine, workspace, args)), ct), DebugBreakpointJsonContext.Default.DebugBreakpointStatusPage),
    ];

    private static CallToolResult Set(GerrisEngine engine, Workspace workspace, DebugBreakpointArgs args)
    {
        if (args.Path is null || args.Line is null)
        {
            return Invalid("set_breakpoint needs path and line.");
        }

        var absolute = AbsoluteOf(workspace, args.Path);
        if (!absolute.IsSuccess)
        {
            return McpResults.Failure(absolute.Error);
        }

        var added = engine.Breakpoints!.Add(absolute.Value, args.Line.Value, args.Condition, args.HitCondition, args.LogMessage, args.Enabled ?? true);
        return McpResults.From(added.Map(breakpoint => Item(workspace, breakpoint)), DebugBreakpointJsonContext.Default.DebugBreakpointItem);
    }

    private static CallToolResult Remove(GerrisEngine engine, Workspace workspace, DebugBreakpointArgs args)
    {
        var target = Target(workspace, args);
        if (!target.IsSuccess)
        {
            return McpResults.Failure(target.Error);
        }

        var removed = engine.Breakpoints!.Remove(target.Value.Path, target.Value.Line);
        return McpResults.From(removed.Map(breakpoint => Item(workspace, breakpoint)), DebugBreakpointJsonContext.Default.DebugBreakpointItem);
    }

    private static CallToolResult SetEnabled(GerrisEngine engine, Workspace workspace, DebugBreakpointArgs args, bool enabled)
    {
        var target = Target(workspace, args);
        if (!target.IsSuccess)
        {
            return McpResults.Failure(target.Error);
        }

        var changed = engine.Breakpoints!.SetEnabled(target.Value.Path, target.Value.Line, enabled);
        return McpResults.From(changed.Map(breakpoint => Item(workspace, breakpoint)), DebugBreakpointJsonContext.Default.DebugBreakpointItem);
    }

    private static CallToolResult SetConditions(GerrisEngine engine, Workspace workspace, DebugBreakpointArgs args)
    {
        var target = Target(workspace, args);
        if (!target.IsSuccess)
        {
            return McpResults.Failure(target.Error);
        }

        var changed = engine.Breakpoints!.SetConditions(target.Value.Path, target.Value.Line, args.Condition, args.HitCondition, args.LogMessage);
        return McpResults.From(changed.Map(breakpoint => Item(workspace, breakpoint)), DebugBreakpointJsonContext.Default.DebugBreakpointItem);
    }

    private static CallToolResult List(GerrisEngine engine, Workspace workspace, DebugBreakpointArgs args)
    {
        var found = WorkspaceBreakpoints(workspace, engine.Breakpoints!, args.Path);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        var items = found.Value.Select(breakpoint => Item(workspace, breakpoint)).ToList();
        var page = McpPaging.Items(items, DebugInspectTools.Digest(items.Select(item => $"{item.Path}:{item.Line}:{item.Enabled}:{item.Condition}:{item.HitCondition}:{item.LogMessage}")), args.Cursor, DebugBreakpointJsonContext.Default.DebugBreakpointItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(new DebugBreakpointPage(page.Value.Items, page.Value.NextCursor), DebugBreakpointJsonContext.Default.DebugBreakpointPage);
    }

    private static CallToolResult Clear(GerrisEngine engine, Workspace workspace, DebugBreakpointArgs args)
    {
        var found = WorkspaceBreakpoints(workspace, engine.Breakpoints!, args.Path);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        var removed = 0;
        foreach (var breakpoint in found.Value)
        {
            var result = engine.Breakpoints!.Remove(breakpoint.Path, breakpoint.Line);
            if (!result.IsSuccess)
            {
                return McpResults.Failure(result.Error);
            }

            removed++;
        }

        return McpResults.Success(new DebugClearResult(removed), DebugBreakpointJsonContext.Default.DebugClearResult);
    }

    private static CallToolResult Status(GerrisEngine engine, Workspace workspace, DebugBreakpointArgs args)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        string? absolute = null;
        if (args.Path is not null)
        {
            var path = AbsoluteOf(workspace, args.Path);
            if (!path.IsSuccess)
            {
                return McpResults.Failure(path.Error);
            }

            absolute = path.Value;
        }

        var statuses = resolved.Value.Session.Breakpoints
            .Where(breakpoint => workspace.Root.Contains(breakpoint.Requested.Path))
            .Where(breakpoint => absolute is null || string.Equals(breakpoint.Requested.Path, absolute, StringComparison.Ordinal))
            .Where(breakpoint => args.Line is null || breakpoint.Requested.Line == args.Line)
            .Select(breakpoint => new DebugBreakpointStatus(RelativeOf(workspace, breakpoint.Requested.Path), breakpoint.Requested.Line, breakpoint.Verified, breakpoint.Adapter?.Line, breakpoint.Error?.Code, breakpoint.Error?.Message))
            .ToList();
        var page = McpPaging.Items(statuses, DebugInspectTools.Digest(statuses.Select(status => $"{status.Path}:{status.Line}:{status.Verified}:{status.ErrorCode}")), args.Cursor, DebugBreakpointJsonContext.Default.DebugBreakpointStatus);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(new DebugBreakpointStatusPage(page.Value.Items, page.Value.NextCursor), DebugBreakpointJsonContext.Default.DebugBreakpointStatusPage);
    }

    private static async ValueTask<CallToolResult> ExceptionsAsync(GerrisEngine engine, DebugBreakpointArgs args, CancellationToken cancellationToken)
    {
        if (args.Filters is null)
        {
            return Invalid("set_exception_breakpoints needs filters; an empty list clears them.");
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var selections = args.Filters.Select(filter => new ExceptionFilterSelection(filter.FilterId, filter.Condition)).ToList();
        var set = await resolved.Value.Session.SetExceptionBreakpointsAsync(selections, cancellationToken).ConfigureAwait(false);
        return McpResults.From(set.Map(filters => new DebugExceptionBreakpoints(filters.Select(filter => new DebugExceptionItem(filter.Selection.FilterId, filter.Selection.Condition, filter.Adapter?.Verified ?? false)).ToList())), DebugBreakpointJsonContext.Default.DebugExceptionBreakpoints);
    }

    /// <summary>The breakpoints of this workspace: one file's when <paramref name="path"/> is given, otherwise all of them.</summary>
    private static OperationResult<IReadOnlyList<StoredBreakpoint>> WorkspaceBreakpoints(Workspace workspace, BreakpointStore store, string? path)
    {
        IReadOnlyList<StoredBreakpoint> all;
        if (path is null)
        {
            all = store.List();
        }
        else
        {
            var absolute = AbsoluteOf(workspace, path);
            if (!absolute.IsSuccess)
            {
                return OperationResult<IReadOnlyList<StoredBreakpoint>>.Failure(absolute.Error);
            }

            all = store.InFile(absolute.Value);
        }

        return OperationResult.Success<IReadOnlyList<StoredBreakpoint>>(all.Where(breakpoint => workspace.Root.Contains(breakpoint.Path)).ToList());
    }

    /// <summary>The absolute path and line a row addresses; <c>invalid_argument</c> when either is missing.</summary>
    private static OperationResult<(string Path, int Line)> Target(Workspace workspace, DebugBreakpointArgs args)
    {
        if (args.Path is null || args.Line is null)
        {
            return OperationResult<(string Path, int Line)>.Failure(ErrorCodes.InvalidArgument, "This breakpoint row needs path and line.");
        }

        var absolute = AbsoluteOf(workspace, args.Path);
        return absolute.IsSuccess ? OperationResult.Success((absolute.Value, args.Line.Value)) : OperationResult<(string Path, int Line)>.Failure(absolute.Error);
    }

    private static OperationResult<string> AbsoluteOf(Workspace workspace, string path)
    {
        var resolved = workspace.Root.Resolve(path);
        return resolved.IsSuccess ? OperationResult.Success(resolved.Value.Absolute.Value) : OperationResult<string>.Failure(resolved.Error);
    }

    private static DebugBreakpointItem Item(Workspace workspace, StoredBreakpoint breakpoint) =>
        new(RelativeOf(workspace, breakpoint.Path), breakpoint.Line, breakpoint.Enabled, breakpoint.Condition, breakpoint.HitCondition, breakpoint.LogMessage);

    /// <summary>
    /// The path relative to the workspace root (<c>/</c>-separated); an absolute path outside it is returned unchanged.
    /// A path spelled through a link to the root (macOS <c>/var</c> for <c>/private/var</c>) is followed to its canonical form.
    /// </summary>
    internal static string RelativeOf(Workspace workspace, string absolute)
    {
        var separator = workspace.Root.Rules.Style == PathStyle.Windows ? '\\' : '/';
        var root = workspace.Root.Path.Value;
        var prefix = root.EndsWith(separator) ? root : root + separator;
        if (absolute.StartsWith(prefix, StringComparison.Ordinal))
        {
            return absolute[prefix.Length..].Replace(separator, '/');
        }

        var resolved = workspace.Root.Resolve(absolute);
        return resolved.IsSuccess ? resolved.Value.Relative.Value : absolute;
    }

    private static CallToolResult Invalid(string message) => McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));
}
