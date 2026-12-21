using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.Core.Workspaces;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>One tool's implementation: a name, its input schema and the handler. Built into <see cref="McpToolRegistry"/>.</summary>
/// <param name="Name">Must be a <see cref="McpEntryKind.Tool"/> entry of <see cref="McpToolCatalog"/>; its description, scopes and hints come from there.</param>
/// <param name="InputSchema">The tool's JSON Schema as an object literal, written out explicitly (no reflection-generated schema).</param>
/// <param name="Handler">Runs one call; the arguments are already known to be a JSON object.</param>
/// <param name="ResultContract">The JSON type of the handler's successful result. The regression manifest records its properties; a tool without one fails the manifest test.</param>
public sealed record McpToolRegistration(string Name, string InputSchema, McpToolHandler Handler, JsonTypeInfo? ResultContract = null);

/// <summary>
/// Runs one tool call. The token is the SDK request's token: when the client cancels, it is cancelled, and a handler
/// awaiting it must let the <see cref="OperationCanceledException"/> escape.
/// </summary>
public delegate ValueTask<CallToolResult> McpToolHandler(McpToolCall call, CancellationToken cancellationToken);

/// <summary>Adapters that let a synchronous tool body be registered as a <see cref="McpToolHandler"/> in one line.</summary>
public static class McpToolAdapters
{
    /// <summary>Wraps a synchronous body; the body itself must not block on long waits (use an async handler for those).</summary>
    public static McpToolHandler Sync(Func<McpToolCall, CallToolResult> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return (call, _) => new ValueTask<CallToolResult>(body(call));
    }
}

/// <summary>The call a handler receives: the session it runs for and the raw JSON object of arguments.</summary>
/// <param name="Session">The caller's session; workspace-bound tools resolve their <c>workspaceId</c> through it.</param>
/// <param name="Arguments">The call's arguments, always a JSON object (an absent argument object is passed as <c>{}</c>).</param>
public sealed record McpToolCall(McpSession Session, JsonElement Arguments)
{
    /// <summary>
    /// Reads the arguments into <typeparamref name="T"/> from its source-generated contract. A missing required
    /// member, a wrongly typed value or an unknown member is <c>invalid_argument</c>, which the model can read and retry.
    /// </summary>
    public OperationResult<T> Bind<T>(JsonTypeInfo<T> contract)
    {
        try
        {
            // Arguments is always an object (see McpToolRegistry.Call), so deserialization yields a value.
            return OperationResult<T>.Success(Arguments.Deserialize(contract)!);
        }
        catch (JsonException exception)
        {
            return OperationResult<T>.Failure(ErrorCodes.InvalidArgument, exception.Message);
        }
    }

    /// <summary>
    /// The shared opening of every workspace-bound tool: binds the arguments, resolves their <c>workspaceId</c> and runs
    /// <paramref name="body"/> with the workspace. A failure of either step is returned as the tool error.
    /// </summary>
    internal CallToolResult WithWorkspace<T>(JsonTypeInfo<T> contract, Func<T, Workspace, CallToolResult> body)
        where T : IWorkspaceArguments
    {
        var bound = Bind(contract);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        var workspace = Session.Resolve(bound.Value.WorkspaceId);
        return workspace.IsSuccess ? body(bound.Value, workspace.Value) : McpResults.Failure(workspace.Error);
    }

    /// <summary><see cref="WithWorkspace{T}(JsonTypeInfo{T}, Func{T, Workspace, CallToolResult})"/> for bodies that await.</summary>
    internal async ValueTask<CallToolResult> WithWorkspaceAsync<T>(
        JsonTypeInfo<T> contract,
        Func<T, Workspace, CancellationToken, ValueTask<CallToolResult>> body,
        CancellationToken cancellationToken)
        where T : IWorkspaceArguments
    {
        var bound = Bind(contract);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        var workspace = Session.Resolve(bound.Value.WorkspaceId);
        return workspace.IsSuccess
            ? await body(bound.Value, workspace.Value, cancellationToken).ConfigureAwait(false)
            : McpResults.Failure(workspace.Error);
    }
}

/// <summary>
/// The tools one server exposes, each bound to its catalog entry (G-236). <see cref="ListTools"/> and
/// <see cref="Call"/> apply the session's profile (G-241).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Create"/> rejects a name that is not a tool in <see cref="McpToolCatalog"/> and a name registered twice,
/// so the exposed surface cannot drift from the catalog.
/// </para>
/// <para>
/// A registered tool the session's profile does not allow is listed nowhere and answers a call with a
/// <c>permission_denied</c> tool error. A name that is not registered (including catalog entries not implemented
/// yet) is an unknown tool: a protocol error (<see cref="McpResults.UnknownTool"/>).
/// </para>
/// </remarks>
public sealed class McpToolRegistry
{
    private static readonly JsonElement EmptyObject = JsonElement.Parse("{}"u8);

    private readonly List<(McpToolInfo Info, Tool Tool, McpToolHandler Handler, JsonTypeInfo? ResultContract)> _tools;
    private readonly Dictionary<string, int> _index;
    private readonly SecretRedactor? _redactor;

    private McpToolRegistry(List<(McpToolInfo, Tool, McpToolHandler, JsonTypeInfo?)> tools, SecretRedactor? redactor)
    {
        _tools = tools;
        _redactor = redactor;
        _index = new Dictionary<string, int>(tools.Count, StringComparer.Ordinal);
        for (var i = 0; i < tools.Count; i++)
        {
            _index[tools[i].Item1.Name] = i;
        }
    }

    /// <summary>Builds the registry in registration order.</summary>
    /// <param name="redactor">When set, every tool result leaving <see cref="Call"/> has its secrets replaced (G-290).</param>
    /// <exception cref="ArgumentException">A name is not a catalog tool, or is registered twice.</exception>
    public static McpToolRegistry Create(IEnumerable<McpToolRegistration> registrations, SecretRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        var tools = new List<(McpToolInfo, Tool, McpToolHandler, JsonTypeInfo?)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var registration in registrations)
        {
            var info = McpToolCatalog.Find(registration.Name);
            if (info is null || info.Kind != McpEntryKind.Tool)
            {
                throw new ArgumentException($"'{registration.Name}' is not a tool in McpToolCatalog.", nameof(registrations));
            }

            if (!seen.Add(registration.Name))
            {
                throw new ArgumentException($"'{registration.Name}' is registered more than once.", nameof(registrations));
            }

            var tool = new Tool
            {
                Name = info.Name,
                Description = info.Description,
                InputSchema = JsonElement.Parse(registration.InputSchema),
                Annotations = info.ToAnnotations(),
            };
            tools.Add((info, tool, registration.Handler, registration.ResultContract));
        }

        return new McpToolRegistry(tools, redactor);
    }

    /// <summary>The tools <paramref name="session"/> may call, in registration order.</summary>
    public List<Tool> ListTools(McpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var listed = new List<Tool>(_tools.Count);
        foreach (var (info, tool, _, _) in _tools)
        {
            if (McpToolCatalog.IsAllowed(info.Name, session.Scopes))
            {
                listed.Add(tool);
            }
        }

        return listed;
    }

    /// <summary>Each registered tool's name and declared result contract, in registration order; a null contract means none was declared.</summary>
    internal IEnumerable<(string Name, JsonTypeInfo? ResultContract)> ResultContracts()
    {
        foreach (var (info, _, _, contract) in _tools)
        {
            yield return (info.Name, contract);
        }
    }

    /// <summary>
    /// Runs <paramref name="name"/> for <paramref name="session"/>. This is the one place every tool result leaves the
    /// registry: handler exceptions become <c>internal</c>-style tool errors here, so any redaction of error text is
    /// applied here and nowhere else.
    /// </summary>
    /// <exception cref="McpProtocolException">No tool of that name is registered (JSON-RPC -32602).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; it is not mapped to a tool error.</exception>
    public async ValueTask<CallToolResult> Call(
        McpSession session,
        string name,
        IDictionary<string, JsonElement>? arguments,
        CancellationToken cancellationToken)
    {
        var result = await Invoke(session, name, arguments, cancellationToken).ConfigureAwait(false);
        return _redactor is null ? result : Redact(result, _redactor);
    }

    /// <summary>
    /// Answers <c>resources/read</c> through the same redaction exit as <see cref="Call"/>: text contents and the message of
    /// a refusal are masked (lengths kept). Blob contents are base64 and are returned unchanged.
    /// </summary>
    /// <exception cref="McpProtocolException">The resource is refused; its message is masked when a redactor is set.</exception>
    public ReadResourceResult ReadResource(McpSession session, string uri)
    {
        ReadResourceResult result;
        try
        {
            result = McpResources.Read(session, uri);
        }
        catch (McpProtocolException error) when (_redactor is not null)
        {
            throw new McpProtocolException(_redactor.Mask(error.Message) ?? string.Empty, error.ErrorCode);
        }

        if (_redactor is not null)
        {
            foreach (var content in result.Contents)
            {
                if (content is TextResourceContents text)
                {
                    text.Text = _redactor.Mask(text.Text) ?? string.Empty;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Masks secrets in the text blocks and the string values of the structured content, in place, so annotations, meta and
    /// every other member are kept. Masking keeps lengths, so offsets an agent takes from read_document stay valid.
    /// </summary>
    private static CallToolResult Redact(CallToolResult result, SecretRedactor redactor)
    {
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock text)
            {
                text.Text = redactor.Mask(text.Text) ?? string.Empty;
            }
        }

        if (result.StructuredContent is { } value)
        {
            result.StructuredContent = MaskStrings(value, redactor);
        }

        return result;
    }

    /// <summary>Copies <paramref name="value"/> with every string value masked; property names and other values are kept.</summary>
    private static JsonElement MaskStrings(JsonElement value, SecretRedactor redactor)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteMasked(writer, value, redactor);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteMasked(Utf8JsonWriter writer, JsonElement element, SecretRedactor redactor)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteMasked(writer, property.Value, redactor);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteMasked(writer, item, redactor);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(redactor.Mask(element.GetString()));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private async ValueTask<CallToolResult> Invoke(
        McpSession session,
        string name,
        IDictionary<string, JsonElement>? arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(name);
        if (!_index.TryGetValue(name, out var position))
        {
            throw McpResults.UnknownTool(name);
        }

        var (info, _, handler, _) = _tools[position];
        if (!McpToolCatalog.IsAllowed(name, session.Scopes))
        {
            return McpResults.Failure(new OperationError(
                ErrorCodes.PermissionDenied,
                $"Tool '{name}' is not allowed by the {session.Profile} profile.",
                new Dictionary<string, string>
                {
                    ["tool"] = name,
                    ["requiredScopes"] = info.RequiredScopes.ToString(),
                }));
        }

        try
        {
            return await handler(new McpToolCall(session, ToObject(arguments)), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not McpProtocolException)
        {
            return McpResults.FromException(exception);
        }
    }

    private static JsonElement ToObject(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return EmptyObject;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in arguments)
            {
                writer.WritePropertyName(key);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(buffer.WrittenMemory).RootElement;
    }
}
