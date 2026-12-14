namespace Gerris.Debugging;

/// <summary>How a debug session reaches its debuggee: the DAP <c>launch</c> or <c>attach</c> request.</summary>
public enum DebugRequestKind
{
    Launch,
    Attach,
}

/// <summary>JSON kind an adapter expects for one launch/attach argument.</summary>
public enum DebugArgumentKind
{
    String,
    Boolean,
    Number,
    Array,
    Object,
}

/// <summary>One adapter-specific launch/attach argument. DAP leaves these to each adapter, so they are declared here.</summary>
public sealed record DebugArgument(string Name, DebugArgumentKind Kind, bool Required = false);

/// <summary>
/// Declarative description of one debug adapter type: the <c>type</c> value that selects it and the arguments its
/// launch and attach requests take. A null argument list means the adapter does not offer that request.
/// </summary>
public sealed record DebugAdapterDefinition(
    string Type,
    string DisplayName,
    IReadOnlyList<DebugArgument>? Launch,
    IReadOnlyList<DebugArgument>? Attach)
{
    public IReadOnlyList<DebugArgument>? ArgumentsFor(DebugRequestKind request) =>
        request == DebugRequestKind.Launch ? Launch : Attach;
}

/// <summary>The registered debug adapter types (internal registration; type names are case-sensitive).</summary>
public sealed class DebugAdapterCatalog
{
    private readonly Dictionary<string, DebugAdapterDefinition> _byType = new(StringComparer.Ordinal);

    /// <exception cref="ArgumentException">A definition has an empty type or two share one type.</exception>
    public DebugAdapterCatalog(IEnumerable<DebugAdapterDefinition> definitions)
    {
        foreach (var definition in definitions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Type, nameof(definitions));
            if (!_byType.TryAdd(definition.Type, definition))
            {
                throw new ArgumentException($"Debug adapter type '{definition.Type}' is defined twice.", nameof(definitions));
            }
        }
    }

    public IReadOnlyCollection<string> Types => _byType.Keys;

    public DebugAdapterDefinition? Find(string type) => _byType.GetValueOrDefault(type);
}
