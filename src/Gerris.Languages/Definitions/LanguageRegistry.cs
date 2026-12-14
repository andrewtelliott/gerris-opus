namespace Gerris.Languages.Definitions;

/// <summary>
/// The set of known languages, immutable once built (adding a language means building a new registry). Definitions
/// are registered in order; one whose id, extension or file name is already taken is rejected as a whole and
/// reported in <see cref="Diagnostics"/>, so the first definition always wins and nothing is half-registered.
/// </summary>
public sealed class LanguageRegistry
{
    private readonly Dictionary<string, LanguageDefinition> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LanguageDefinition> _byExtension = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanguageDefinition> _byFileName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LanguageDefinition> _languages = [];
    private readonly List<DefinitionDiagnostic> _diagnostics = [];

    private LanguageRegistry()
    {
    }

    /// <summary>Registered languages in registration order.</summary>
    public IReadOnlyList<LanguageDefinition> Languages => _languages;

    /// <summary>Everything that was rejected while loading and building this registry.</summary>
    public IReadOnlyList<DefinitionDiagnostic> Diagnostics => _diagnostics;

    /// <summary>Builds a registry from definitions made in code; each is validated like a loaded file.</summary>
    public static LanguageRegistry Create(IEnumerable<LanguageDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var registry = new LanguageRegistry();
        foreach (var definition in definitions)
        {
            if (LanguageDefinitionReader.Validate(definition, registry._diagnostics))
            {
                registry.Register(definition);
            }
        }

        return registry;
    }

    /// <summary>Loads every definition file of the given directories, in order (earlier directories win conflicts).</summary>
    public static LanguageRegistry Load(params ReadOnlySpan<DefinitionDirectory> directories)
    {
        var registry = new LanguageRegistry();
        foreach (var directory in directories)
        {
            foreach (var definition in LanguageDefinitionReader.LoadDirectory(directory.Path, directory.Origin, registry._diagnostics))
            {
                registry.Register(definition);
            }
        }

        return registry;
    }

    public LanguageDefinition? Find(string id) => _byId.GetValueOrDefault(id);

    private void Register(LanguageDefinition definition)
    {
        var source = definition.Source ?? definition.Id;
        var accepted = true;
        if (_byId.TryGetValue(definition.Id, out var sameId))
        {
            Reject("id", $"Language '{definition.Id}' is already defined by {Describe(sameId)}.");
        }

        for (var i = 0; i < definition.Extensions.Count; i++)
        {
            if (_byExtension.TryGetValue(definition.Extensions[i], out var owner))
            {
                Reject($"extensions[{i}]", $"Extension '{definition.Extensions[i]}' is already claimed by {Describe(owner)}.");
            }
        }

        for (var i = 0; i < definition.FileNames.Count; i++)
        {
            if (_byFileName.TryGetValue(definition.FileNames[i], out var owner))
            {
                Reject($"fileNames[{i}]", $"File name '{definition.FileNames[i]}' is already claimed by {Describe(owner)}.");
            }
        }

        if (!accepted)
        {
            return;
        }

        _byId.Add(definition.Id, definition);
        _languages.Add(definition);
        foreach (var extension in definition.Extensions)
        {
            _byExtension.Add(extension, definition);
        }

        foreach (var fileName in definition.FileNames)
        {
            _byFileName.Add(fileName, definition);
        }

        void Reject(string property, string message)
        {
            accepted = false;
            _diagnostics.Add(new DefinitionDiagnostic(source, property, message));
        }
    }

    private static string Describe(LanguageDefinition definition) =>
        definition.Source is { } source && source != definition.Id ? $"'{definition.Id}' ({source})" : $"'{definition.Id}'";
}

/// <summary>A directory of definition files and the trust origin its definitions get.</summary>
public readonly record struct DefinitionDirectory(string Path, DefinitionOrigin Origin);
