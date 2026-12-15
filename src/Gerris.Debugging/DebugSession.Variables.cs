using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// A DAP <c>variablesReference</c> (of a scope, a variable or an evaluation result) together with the
/// <see cref="DebugSession.StopGeneration"/> it was obtained in. "The `variablesReference` must have been obtained
/// in the current suspended state", so the handle is stale in every other generation. Reference 0 means no children.
/// </summary>
public readonly record struct VariablesHandle(int Reference, long Generation);

/// <summary>DAP <c>VariablesArguments.filter</c>: "limit the child variables to either named or indexed".</summary>
public enum VariableFilter
{
    Named,
    Indexed,
}

/// <summary>A DAP <c>Variable</c>: a name/value pair that may have children.</summary>
/// <param name="Value">May be multi-line; empty when "no value should be shown in the UI".</param>
/// <param name="Type">Null when the adapter reports none.</param>
/// <param name="Children">Where the children are read from (<see cref="DebugSession.GetVariablesAsync"/>); reference 0 when there are none.</param>
/// <param name="NamedVariables">The number of named children, when the adapter reports it so that they can be fetched in chunks.</param>
/// <param name="IndexedVariables">The number of indexed children, when the adapter reports it so that they can be fetched in chunks.</param>
/// <param name="EvaluateName">The expression that evaluates to this variable (<c>evaluate</c>, <c>setExpression</c>), if the adapter gives one.</param>
public sealed record DebugVariable(
    string Name,
    string Value,
    string? Type,
    VariablesHandle Children,
    int? NamedVariables,
    int? IndexedVariables,
    string? EvaluateName,
    VariablePresentationHint? PresentationHint)
{
    /// <summary>"If `variablesReference` is > 0, the variable is structured and its children can be retrieved."</summary>
    public bool HasChildren => Children.Reference > 0;
}

/// <summary>Consecutive children of one container, in the adapter's order, starting at index <see cref="Start"/>.</summary>
/// <param name="HasMore">
/// True when a requested <c>count</c> was filled, so further children may follow. False when everything was
/// requested or the page is short: "if fewer than `count` variables are returned, the client should assume no
/// further variables are available".
/// </param>
public sealed record VariablesPage(int Start, IReadOnlyList<DebugVariable> Variables, bool HasMore);

/// <summary>What a variable holds after <c>setVariable</c> or <c>setExpression</c>.</summary>
/// <param name="Value">The new value as the adapter renders it.</param>
/// <param name="Children">
/// The children of the new value (reference 0: none). Once reported, "any `variablesReference` previously
/// associated with the updated variable, and those of its children, are no longer valid". Null when the adapter
/// does not report a reference.
/// </param>
/// <param name="PresentationHint">Only reported for <c>setExpression</c>.</param>
public sealed record SetVariableResult(
    string Value,
    string? Type,
    VariablesHandle? Children,
    int? NamedVariables,
    int? IndexedVariables,
    VariablePresentationHint? PresentationHint);

public sealed partial class DebugSession
{
    private const string VariablesCommand = "variables";
    private const string SetVariableCommand = "setVariable";
    private const string SetExpressionCommand = "setExpression";

    private readonly VariableCache _variableCache = new();

    /// <summary>
    /// DAP <c>variables</c> (1.71, captured 2026-12-14): the children of <paramref name="container"/>, optionally
    /// only the named or the indexed ones, from index <paramref name="start"/>, at most <paramref name="count"/>
    /// of them (0 = all). Only while stopped.
    /// <para>
    /// <c>start</c> and <c>count</c> are honored by adapters for a client that declares
    /// <c>supportsVariablePaging</c>, which this one does in <c>initialize</c>. An adapter that returns more than
    /// <paramref name="count"/> variables did not page; the requested window is then cut from its answer here.
    /// </para>
    /// A handle from another stop generation is rejected without contacting the adapter (<c>stale_version</c>,
    /// details <c>reason=stale_reference</c>). Reference 0 has no children: an empty page, nothing is sent. A page
    /// read before is answered from the session's cache until the debuggee continues or the variables are
    /// invalidated (<see cref="SetVariableAsync"/>, <see cref="SetExpressionAsync"/>,
    /// <see cref="InvalidateVariables"/>).
    /// </summary>
    public async Task<OperationResult<VariablesPage>> GetVariablesAsync(
        VariablesHandle container,
        VariableFilter? filter = null,
        int start = 0,
        int count = 0,
        CancellationToken cancellationToken = default)
    {
        var filterName = filter switch
        {
            null => null,
            VariableFilter.Named => "named",
            VariableFilter.Indexed => "indexed",
            _ => throw new ArgumentOutOfRangeException(nameof(filter)),
        };
        if (container.Reference < 0 || start < 0 || count < 0)
        {
            return InvalidVariableArgument("invalid_range", "The variables reference, start and count must not be negative.");
        }

        // One snapshot: the children belong to the stop in which the request was allowed.
        long generation;
        long epoch = 0;
        OperationError? rejection;
        VariablesPage? cached = null;
        lock (_gate)
        {
            generation = StopGeneration;
            rejection = container.Generation != generation ? StaleVariables(container, generation) : Reject(VariablesCommand);
            if (rejection is null && container.Reference > 0)
            {
                cached = _variableCache.Find(generation, container.Reference, filter, start, count);
                epoch = _variableCache.Epoch;
            }
        }

        if (rejection is not null)
        {
            return rejection;
        }

        if (container.Reference == 0)
        {
            return OperationResult.Success(new VariablesPage(start, [], false));
        }

        if (cached is not null)
        {
            return OperationResult.Success(cached);
        }

        // "If omitted children start at 0"; "if count is missing or 0, all variables are returned".
        var arguments = new VariablesArguments
        {
            VariablesReference = container.Reference,
            Filter = filterName,
            Start = start > 0 ? start : null,
            Count = count > 0 ? count : null,
        };
        var response = await _connection.RequestAsync(
            VariablesCommand, arguments, DapVariablesJsonContext.Default.VariablesArguments, _options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        if (ReadVariablesBody(response.Value, DapVariablesJsonContext.Default.VariablesResponseBody) is not { } body)
        {
            return MalformedVariablesResponse(VariablesCommand);
        }

        var received = body.Variables;
        var first = 0;
        var length = received.Length;
        var hasMore = count > 0 && length == count;
        if (count > 0 && length > count)
        {
            // More than asked for: the adapter ignored the paging arguments and sent every child.
            first = Math.Min(start, received.Length);
            length = Math.Min(count, received.Length - first);
            hasMore = first + length < received.Length;
        }

        var variables = new DebugVariable[length];
        for (var i = 0; i < length; i++)
        {
            if (received[first + i] is not { VariablesReference: >= 0 } variable)
            {
                return MalformedVariablesResponse(VariablesCommand);
            }

            variables[i] = new DebugVariable(
                variable.Name,
                variable.Value,
                variable.Type,
                new VariablesHandle(variable.VariablesReference, generation),
                variable.NamedVariables,
                variable.IndexedVariables,
                variable.EvaluateName,
                variable.PresentationHint);
        }

        var page = new VariablesPage(start, variables, hasMore);
        lock (_gate)
        {
            _variableCache.Store(generation, epoch, container.Reference, filter, start, count, page);
        }

        return OperationResult.Success(page);
    }

    /// <summary>
    /// DAP <c>setVariable</c> (1.71, captured 2026-12-14): sets the variable <paramref name="name"/> of the
    /// container <paramref name="parent"/> to <paramref name="value"/> and returns what it then holds. Only while
    /// stopped and only for an adapter with <c>supportsSetVariable</c>; otherwise nothing is sent and the error is
    /// <c>unsupported</c> (details <c>reason=capability_missing</c>, <c>command</c>, <c>capability</c>). A parent
    /// from another stop generation is <c>stale_version</c> (<c>reason=stale_reference</c>).
    /// <para>
    /// When the adapter confirms the change, the cached children of <paramref name="parent"/> and everything cached
    /// below the changed variable are dropped, even if the caller has stopped waiting by then. A change the adapter
    /// rejects leaves the cache as it is.
    /// </para>
    /// "If a debug adapter implements both `setVariable` and `setExpression`, a client will only use
    /// `setExpression` if the variable has an `evaluateName` property": see <see cref="SetExpressionAsync"/>.
    /// </summary>
    public async Task<OperationResult<SetVariableResult>> SetVariableAsync(
        VariablesHandle parent,
        string name,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (parent.Reference <= 0)
        {
            return InvalidVariableArgument("no_container", "A variable is set in a container, which has a positive variables reference.");
        }

        if (name.Length == 0)
        {
            return InvalidVariableArgument("empty_name", "The name of the variable to set is empty.");
        }

        long generation;
        OperationError? rejection;
        lock (_gate)
        {
            generation = StopGeneration;
            rejection = Reject(SetVariableCommand);
            if (rejection?.Code != ErrorCodes.Unsupported && parent.Generation != generation)
            {
                rejection = StaleVariables(parent, generation);
            }
        }

        if (rejection is not null)
        {
            return rejection;
        }

        var arguments = new SetVariableArguments { VariablesReference = parent.Reference, Name = name, Value = value };
        var response = await _connection.RequestAsync(
            SetVariableCommand,
            arguments,
            DapVariablesJsonContext.Default.SetVariableArguments,
            _options.RequestTimeout,
            cancellationToken,
            answer =>
            {
                if (answer.IsSuccess)
                {
                    lock (_gate)
                    {
                        _variableCache.InvalidateVariable(generation, parent.Reference, name);
                    }
                }
            }).ConfigureAwait(false);
        return ReadSetValueResponse(SetVariableCommand, response, generation);
    }

    /// <summary>
    /// DAP <c>setExpression</c> (1.71, captured 2026-12-14): evaluates <paramref name="value"/> and assigns it to
    /// the l-value <paramref name="expression"/>, in the stack frame <paramref name="frameId"/> or, without one, in
    /// the global scope. Only while stopped and only for an adapter with <c>supportsSetExpression</c>; otherwise
    /// nothing is sent and the error is <c>unsupported</c> (details <c>reason=capability_missing</c>,
    /// <c>command</c>, <c>capability</c>). A frame id is only valid in the stop it was obtained in
    /// (<paramref name="frameGeneration"/>, the <see cref="StopGeneration"/> of that stop); in any other the error
    /// is <c>stale_version</c> (<c>reason=stale_frame</c>).
    /// <para>
    /// An expression can change any variable, so when the adapter confirms the assignment every cached variable of
    /// the stop is dropped, even if the caller has stopped waiting by then. An assignment the adapter rejects
    /// leaves the cache as it is.
    /// </para>
    /// </summary>
    public async Task<OperationResult<SetVariableResult>> SetExpressionAsync(
        string expression,
        string value,
        int? frameId = null,
        long frameGeneration = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(expression) || string.IsNullOrWhiteSpace(value))
        {
            return InvalidVariableArgument("empty_expression", "The expression to assign to and the value expression must not be empty.");
        }

        long generation;
        OperationError? rejection;
        lock (_gate)
        {
            generation = StopGeneration;
            rejection = Reject(SetExpressionCommand);
            if (rejection?.Code != ErrorCodes.Unsupported && frameId is { } frame && frameGeneration != generation)
            {
                rejection = new OperationError(ErrorCodes.StaleVersion, "The stack frame is from an earlier stop; frame ids are only valid until execution continues.", new Dictionary<string, string>
                {
                    ["reason"] = "stale_frame",
                    ["frameId"] = frame.ToString(CultureInfo.InvariantCulture),
                    ["frameGeneration"] = frameGeneration.ToString(CultureInfo.InvariantCulture),
                    ["stopGeneration"] = generation.ToString(CultureInfo.InvariantCulture),
                });
            }
        }

        if (rejection is not null)
        {
            return rejection;
        }

        var arguments = new SetExpressionArguments { Expression = expression, Value = value, FrameId = frameId };
        var response = await _connection.RequestAsync(
            SetExpressionCommand,
            arguments,
            DapVariablesJsonContext.Default.SetExpressionArguments,
            _options.RequestTimeout,
            cancellationToken,
            answer =>
            {
                if (answer.IsSuccess)
                {
                    InvalidateVariables();
                }
            }).ConfigureAwait(false);
        return ReadSetValueResponse(SetExpressionCommand, response, generation);
    }

    /// <summary>
    /// Drops every cached variable, so the next read asks the adapter again. For changes of the debuggee's data
    /// that do not go through <see cref="SetVariableAsync"/> or <see cref="SetExpressionAsync"/>, such as an
    /// evaluation with side effects.
    /// </summary>
    public void InvalidateVariables()
    {
        lock (_gate)
        {
            _variableCache.Clear();
        }
    }

    private static OperationResult<SetVariableResult> ReadSetValueResponse(string command, OperationResult<JsonElement> response, long generation)
    {
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        if (ReadVariablesBody(response.Value, DapVariablesJsonContext.Default.SetValueResponseBody) is not { VariablesReference: null or >= 0 } body)
        {
            return MalformedVariablesResponse(command);
        }

        VariablesHandle? children = body.VariablesReference is { } reference ? new VariablesHandle(reference, generation) : null;
        return OperationResult.Success(new SetVariableResult(body.Value, body.Type, children, body.NamedVariables, body.IndexedVariables, body.PresentationHint));
    }

    private static OperationError StaleVariables(VariablesHandle handle, long currentGeneration) =>
        new(ErrorCodes.StaleVersion, "The variables reference belongs to an earlier stop of the debuggee; retrieve the scopes and variables again.", new Dictionary<string, string>
        {
            ["reason"] = "stale_reference",
            ["variablesReference"] = handle.Reference.ToString(CultureInfo.InvariantCulture),
            ["referenceGeneration"] = handle.Generation.ToString(CultureInfo.InvariantCulture),
            ["stopGeneration"] = currentGeneration.ToString(CultureInfo.InvariantCulture),
        });

    private static OperationError InvalidVariableArgument(string reason, string message) =>
        new(ErrorCodes.InvalidArgument, message, new Dictionary<string, string> { ["reason"] = reason });

    /// <summary>The response body as <typeparamref name="T"/>, or null when it does not match the specification.</summary>
    private static T? ReadVariablesBody<T>(JsonElement body, JsonTypeInfo<T> type)
        where T : class
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return body.Deserialize(type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static OperationError MalformedVariablesResponse(string command) =>
        new(ErrorCodes.ProviderFailure, $"The debug adapter's {command} response does not match the Debug Adapter Protocol.", new Dictionary<string, string>
        {
            ["reason"] = "malformed_response",
            ["command"] = command,
        });
}

/// <summary>
/// The pages of variables read in one stop generation, by container reference. References are only meaningful
/// within their generation, so entering another one empties the cache. Bounded: when the cached variables would
/// exceed the capacity, the cache starts over. Not thread-safe; the session's lock guards it.
/// </summary>
internal sealed class VariableCache(int capacity = VariableCache.DefaultCapacity)
{
    /// <summary>Cached variables, counting one extra per page so that empty pages are bounded too.</summary>
    public const int DefaultCapacity = 16_384;

    private readonly Dictionary<int, List<CachedPage>> _pages = [];
    private long _generation;
    private int _size;

    /// <summary>
    /// Changes whenever cached pages are invalidated. A page requested in an earlier epoch may show the debuggee
    /// as it was before the change, so <see cref="Store"/> does not keep it.
    /// </summary>
    public long Epoch { get; private set; }

    /// <summary>The cached page, or null. <paramref name="generation"/> is the session's current stop generation.</summary>
    public VariablesPage? Find(long generation, int reference, VariableFilter? filter, int start, int count)
    {
        if (generation != _generation)
        {
            _generation = generation;
            Clear();
        }

        if (_pages.TryGetValue(reference, out var pages))
        {
            foreach (var cached in pages)
            {
                if (cached.Matches(filter, start, count))
                {
                    return cached.Page;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Keeps a page that was requested in <paramref name="generation"/> and <paramref name="epoch"/>, unless the
    /// cache has moved on from either or the page alone exceeds the capacity.
    /// </summary>
    public void Store(long generation, long epoch, int reference, VariableFilter? filter, int start, int count, VariablesPage page)
    {
        var weight = Weight(page);
        if (generation != _generation || epoch != Epoch || weight > capacity)
        {
            return;
        }

        if (_size + weight > capacity)
        {
            Clear();
        }

        if (!_pages.TryGetValue(reference, out var pages))
        {
            _pages[reference] = pages = [];
        }

        // Two callers may have requested the same page at the same time.
        for (var i = 0; i < pages.Count; i++)
        {
            if (pages[i].Matches(filter, start, count))
            {
                _size -= Weight(pages[i].Page);
                pages.RemoveAt(i);
                break;
            }
        }

        pages.Add(new CachedPage(filter, start, count, page));
        _size += weight;
    }

    /// <summary>Invalidates everything.</summary>
    public void Clear()
    {
        _pages.Clear();
        _size = 0;
        Epoch++;
    }

    /// <summary>
    /// The variable <paramref name="name"/> of <paramref name="container"/> changed in
    /// <paramref name="generation"/>: drops the pages of the container and, as far as the cached pages lead,
    /// everything below that variable (its old reference and those of its children are no longer valid).
    /// </summary>
    public void InvalidateVariable(long generation, int container, string name)
    {
        if (generation != _generation)
        {
            return;
        }

        Epoch++;
        var stale = new Stack<(int Reference, string? Child)>();
        stale.Push((container, name));
        while (stale.TryPop(out var next))
        {
            // Removed before its children are followed, so references that form a cycle end the walk.
            if (!_pages.Remove(next.Reference, out var pages))
            {
                continue;
            }

            foreach (var cached in pages)
            {
                _size -= Weight(cached.Page);
                foreach (var variable in cached.Page.Variables)
                {
                    if (variable.HasChildren && (next.Child is null || variable.Name == next.Child))
                    {
                        stale.Push((variable.Children.Reference, null));
                    }
                }
            }
        }
    }

    private static int Weight(VariablesPage page) => page.Variables.Count + 1;

    private readonly record struct CachedPage(VariableFilter? Filter, int Start, int Count, VariablesPage Page)
    {
        public bool Matches(VariableFilter? filter, int start, int count) => Filter == filter && Start == start && Count == count;
    }
}

// Mirrors of Debug Adapter Protocol 1.71 types (https://microsoft.github.io/debug-adapter-protocol/specification,
// captured 2026-12-14; vendored schema tests/Gerris.Debugging.Tests/Spec/debugAdapterProtocol.json). `required`
// members are the specification's required properties, so a message that omits one fails to deserialize.
// Properties the session does not use (`format`, memory and location references) are not mirrored.

/// <summary>DAP <c>VariablesArguments</c> (without <c>format</c>).</summary>
internal sealed record VariablesArguments
{
    public required int VariablesReference { get; init; }

    /// <summary><c>indexed</c> or <c>named</c>. "If omitted, both types are fetched."</summary>
    public string? Filter { get; init; }

    public int? Start { get; init; }

    public int? Count { get; init; }
}

/// <summary>Body of the <c>variables</c> response.</summary>
internal sealed record VariablesResponseBody
{
    public required DapVariable[] Variables { get; init; }
}

/// <summary>DAP <c>Variable</c>.</summary>
internal sealed record DapVariable
{
    public required string Name { get; init; }

    public required string Value { get; init; }

    public string? Type { get; init; }

    public VariablePresentationHint? PresentationHint { get; init; }

    public string? EvaluateName { get; init; }

    public required int VariablesReference { get; init; }

    public int? NamedVariables { get; init; }

    public int? IndexedVariables { get; init; }
}

/// <summary>DAP <c>SetVariableArguments</c> (without <c>format</c>).</summary>
internal sealed record SetVariableArguments
{
    public required int VariablesReference { get; init; }

    public required string Name { get; init; }

    public required string Value { get; init; }
}

/// <summary>DAP <c>SetExpressionArguments</c> (without <c>format</c>).</summary>
internal sealed record SetExpressionArguments
{
    public required string Expression { get; init; }

    public required string Value { get; init; }

    /// <summary>"If not specified, the expressions are evaluated in the global scope."</summary>
    public int? FrameId { get; init; }
}

/// <summary>
/// Body of the <c>setVariable</c> and <c>setExpression</c> responses: <c>value</c> is required by both;
/// <c>presentationHint</c> is defined for <c>setExpression</c> only.
/// </summary>
internal sealed record SetValueResponseBody
{
    public required string Value { get; init; }

    public string? Type { get; init; }

    public VariablePresentationHint? PresentationHint { get; init; }

    public int? VariablesReference { get; init; }

    public int? NamedVariables { get; init; }

    public int? IndexedVariables { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(VariablesArguments))]
[JsonSerializable(typeof(VariablesResponseBody))]
[JsonSerializable(typeof(SetVariableArguments))]
[JsonSerializable(typeof(SetExpressionArguments))]
[JsonSerializable(typeof(SetValueResponseBody))]
internal sealed partial class DapVariablesJsonContext : JsonSerializerContext;
