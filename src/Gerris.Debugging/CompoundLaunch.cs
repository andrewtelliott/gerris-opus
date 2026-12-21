using System.Globalization;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;

namespace Gerris.Debugging;

/// <summary>
/// A compound debug configuration: <c>{"name", "configurations": ["Backend", "Frontend"]}</c>, the names of the
/// debug configurations to start together, in start order. A Gerris format (DAP does not define launch
/// configurations); properties other than these two are rejected rather than ignored.
/// </summary>
public sealed class CompoundDebugConfiguration
{
    private static readonly JsonDocumentOptions StrictDocument = new() { AllowDuplicateProperties = false };

    private CompoundDebugConfiguration(string name, string[] configurations)
    {
        Name = name;
        Configurations = configurations;
    }

    public string Name { get; }

    /// <summary>The <see cref="DebugConfiguration.Name"/> of each member, in start order; at least one, no duplicates.</summary>
    public IReadOnlyList<string> Configurations { get; }

    /// <summary>
    /// Validates a compound: <c>invalid_argument</c> with details <c>reason</c> (<c>invalid_field</c>, or
    /// <c>duplicate_member</c> with <c>member</c>) and <c>field</c>. Names are case-sensitive.
    /// </summary>
    public static OperationResult<CompoundDebugConfiguration> Create(string name, IReadOnlyList<string> configurations)
    {
        ArgumentNullException.ThrowIfNull(configurations);
        if (string.IsNullOrWhiteSpace(name))
        {
            return Invalid("invalid_field", "name", "'name' must be a non-empty string.");
        }

        if (configurations.Count == 0)
        {
            return Invalid("invalid_field", "configurations", $"Compound '{name}' must name at least one configuration.");
        }

        var members = new string[configurations.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < members.Length; index++)
        {
            var member = configurations[index];
            if (string.IsNullOrWhiteSpace(member))
            {
                return Invalid("invalid_field", "configurations", $"Compound '{name}' has an empty configuration name.");
            }

            if (!seen.Add(member))
            {
                // One configuration is one session; starting it twice would be two indistinguishable sessions.
                return new OperationError(ErrorCodes.InvalidArgument, $"Compound '{name}' lists configuration '{member}' more than once.", new Dictionary<string, string>
                {
                    ["reason"] = "duplicate_member",
                    ["field"] = "configurations",
                    ["member"] = member,
                });
            }

            members[index] = member;
        }

        return OperationResult.Success(new CompoundDebugConfiguration(name, members));
    }

    public static OperationResult<CompoundDebugConfiguration> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, StrictDocument);
            return Parse(document.RootElement);
        }
        catch (JsonException exception)
        {
            return Invalid("invalid_json", "(root)", $"The compound debug configuration is not valid JSON: {exception.Message}");
        }
    }

    public static OperationResult<CompoundDebugConfiguration> Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return Invalid("not_object", "(root)", $"A compound debug configuration must be a JSON object, not {element.ValueKind}.");
        }

        string? name = null;
        List<string>? members = null;
        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                case "name" when name is null:
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        return Invalid("invalid_field", "name", "'name' must be a non-empty string.");
                    }

                    name = property.Value.GetString()!;
                    break;

                case "configurations" when members is null:
                    if (property.Value.ValueKind != JsonValueKind.Array)
                    {
                        return Invalid("invalid_field", "configurations", $"'configurations' must be an array of configuration names, not {property.Value.ValueKind}.");
                    }

                    members = new List<string>(property.Value.GetArrayLength());
                    foreach (var member in property.Value.EnumerateArray())
                    {
                        if (member.ValueKind != JsonValueKind.String)
                        {
                            return Invalid("invalid_field", "configurations", $"'configurations' must contain configuration names, not {member.ValueKind}.");
                        }

                        members.Add(member.GetString()!);
                    }

                    break;

                case "name" or "configurations":
                    return Invalid("duplicate_field", property.Name, $"'{property.Name}' is specified more than once.");

                default:
                    return Invalid("unknown_field", property.Name, $"A compound debug configuration does not support '{property.Name}'.");
            }
        }

        if (name is null)
        {
            return Invalid("missing_field", "name", "A compound debug configuration requires 'name'.");
        }

        if (members is null)
        {
            return Invalid("missing_field", "configurations", "A compound debug configuration requires 'configurations'.");
        }

        return Create(name, members);
    }

    private static OperationError Invalid(string reason, string field, string message) =>
        new(ErrorCodes.InvalidArgument, message, new Dictionary<string, string>
        {
            ["reason"] = reason,
            ["field"] = field,
        });
}

public sealed partial class DebugSessionManager
{
    /// <summary>
    /// Starts the members of <paramref name="compound"/> one after the other, in the compound's order; each must
    /// have started (<see cref="StartAsync"/>) before the next adapter is started. Returns the sessions in that
    /// order. Members are independent once started: one that ends while a later member starts does not fail the
    /// launch.
    /// <para>
    /// Every member is resolved by name in <paramref name="configurations"/> before anything is started: a name
    /// that is not there is <c>not_found</c> (details <c>reason=unknown_configuration</c>), one that is there more
    /// than once <c>invalid_argument</c> (<c>reason=ambiguous_configuration</c>), both with <c>member</c>.
    /// </para>
    /// <para>
    /// When a member fails to start (or the launch is cancelled), the sessions this launch started are terminated
    /// again, newest first, each completely (adapter released) before the next; sessions started otherwise are not
    /// touched. The error keeps the member's code and details and adds <c>compound</c>, <c>member</c>,
    /// <c>memberIndex</c> (zero-based) and <c>rolledBack</c> (the number of earlier members that had started).
    /// </para>
    /// </summary>
    public Task<OperationResult<IReadOnlyList<ManagedDebugSession>>> StartCompoundAsync(
        CompoundDebugConfiguration compound,
        IReadOnlyList<DebugConfiguration> configurations,
        IReadOnlyList<SourceBreakpoints>? breakpoints = null,
        CancellationToken cancellationToken = default) =>
        StartCompoundCoreAsync(compound, configurations, breakpoints, store: null, cancellationToken);

    /// <summary>
    /// Starts a compound launch whose members follow <paramref name="store"/> like <see cref="StartAsync(DebugConfiguration, BreakpointStore, CancellationToken)"/>:
    /// every member's enabled breakpoints are set before <c>configurationDone</c>, and later store changes reach each member's adapter.
    /// Member failure and cancellation roll back as for the snapshot overload.
    /// </summary>
    public Task<OperationResult<IReadOnlyList<ManagedDebugSession>>> StartCompoundAsync(
        CompoundDebugConfiguration compound,
        IReadOnlyList<DebugConfiguration> configurations,
        BreakpointStore store,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return StartCompoundCoreAsync(compound, configurations, breakpoints: null, store, cancellationToken);
    }

    private async Task<OperationResult<IReadOnlyList<ManagedDebugSession>>> StartCompoundCoreAsync(
        CompoundDebugConfiguration compound,
        IReadOnlyList<DebugConfiguration> configurations,
        IReadOnlyList<SourceBreakpoints>? breakpoints,
        BreakpointStore? store,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compound);
        ArgumentNullException.ThrowIfNull(configurations);
        var members = new DebugConfiguration[compound.Configurations.Count];
        for (var index = 0; index < members.Length; index++)
        {
            var name = compound.Configurations[index];
            DebugConfiguration? match = null;
            foreach (var configuration in configurations)
            {
                if (configuration.Name != name)
                {
                    continue;
                }

                if (match is not null)
                {
                    return new OperationError(ErrorCodes.InvalidArgument, $"Compound '{compound.Name}' names '{name}', but more than one debug configuration has that name.", new Dictionary<string, string>
                    {
                        ["reason"] = "ambiguous_configuration",
                        ["member"] = name,
                    });
                }

                match = configuration;
            }

            if (match is null)
            {
                return new OperationError(ErrorCodes.NotFound, $"Compound '{compound.Name}' names '{name}', which is not a debug configuration.", new Dictionary<string, string>
                {
                    ["reason"] = "unknown_configuration",
                    ["member"] = name,
                });
            }

            members[index] = match;
        }

        var started = new List<ManagedDebugSession>(members.Length);
        try
        {
            for (var index = 0; index < members.Length; index++)
            {
                OperationResult<ManagedDebugSession> member = cancellationToken.IsCancellationRequested
                    ? new OperationError(ErrorCodes.Cancelled, "The compound launch was cancelled.")
                    : await StartCoreAsync(members[index], breakpoints, store, cancellationToken).ConfigureAwait(false);
                if (member.IsSuccess)
                {
                    started.Add(member.Value);
                    continue;
                }

                await RollBackAsync(started).ConfigureAwait(false);
                return MemberFailed(compound, index, member.Error, started.Count);
            }
        }
        catch
        {
            // The adapter starter threw: the members that are already running still belong to this launch.
            await RollBackAsync(started).ConfigureAwait(false);
            throw;
        }

        return OperationResult.Success<IReadOnlyList<ManagedDebugSession>>(started);
    }

    /// <summary>Newest first; a session that has ended by itself in the meantime is simply gone.</summary>
    private async Task RollBackAsync(List<ManagedDebugSession> started)
    {
        for (var index = started.Count - 1; index >= 0; index--)
        {
            await TerminateAsync(started[index].Id).ConfigureAwait(false);
        }
    }

    private static OperationError MemberFailed(CompoundDebugConfiguration compound, int index, OperationError error, int rolledBack)
    {
        var member = compound.Configurations[index];
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        if (error.Details is { } inner)
        {
            foreach (var (key, value) in inner)
            {
                details[key] = value;
            }
        }

        details["compound"] = compound.Name;
        details["member"] = member;
        details["memberIndex"] = index.ToString(CultureInfo.InvariantCulture);
        details["rolledBack"] = rolledBack.ToString(CultureInfo.InvariantCulture);
        return new OperationError(
            error.Code,
            $"Compound '{compound.Name}' could not start '{member}' ({index + 1} of {compound.Configurations.Count}): {error.Message}",
            details);
    }
}
