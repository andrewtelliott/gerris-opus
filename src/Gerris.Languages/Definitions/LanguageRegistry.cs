namespace Gerris.Languages.Definitions;

/// <summary>
/// The set of known languages, immutable once built (adding a language means building a new registry). Definitions
/// are registered in order; one whose id, extension or file name is already taken is rejected as a whole and
/// reported in <see cref="Diagnostics"/>, so the first definition always wins and nothing is half-registered.
/// <see cref="PlainText"/> is always registered first: it is the fallback of <see cref="Detect"/> and cannot be redefined.
/// </summary>
public sealed class LanguageRegistry
{
    private readonly Dictionary<string, LanguageDefinition> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LanguageDefinition> _byExtension = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanguageDefinition> _byFileName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanguageDefinition> _byDebugType = new(StringComparer.Ordinal);
    private readonly List<LanguageDefinition> _languages = [];
    private readonly List<DefinitionDiagnostic> _diagnostics = [];

    private LanguageRegistry() => Register(PlainText);

    /// <summary>The language of every file nothing else claims: no grammar, no providers, default editing settings.</summary>
    public static LanguageDefinition PlainText { get; } = new("plaintext") { Name = "Plain Text", Source = "built-in" };

    /// <summary>
    /// The definition files shipped with the application (<c>languages/*.json</c>): beside the executable, or, in a macOS
    /// app bundle (executable in <c>Contents/MacOS</c>), in <c>Contents/Resources</c> so the bundle can be sealed.
    /// </summary>
    public static DefinitionDirectory BuiltInDirectory { get; } = new(BuiltInDefinitionsPath(), DefinitionOrigin.BuiltIn);

    private static string BuiltInDefinitionsPath()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "languages");
        if (Directory.Exists(beside))
        {
            return beside;
        }

        var baseDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!baseDirectory.EndsWith(Path.Combine("Contents", "MacOS"), StringComparison.Ordinal))
        {
            return beside;
        }

        return Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "Resources", "languages"));
    }

    /// <summary>
    /// The user's definition directory: <c>languages/</c> under the host's data directory (G-322). Its definitions are
    /// the user's own configuration, so they are trusted without a workspace trust decision.
    /// </summary>
    public static DefinitionDirectory UserDirectoryIn(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return new(Path.Combine(dataDirectory, "languages"), DefinitionOrigin.User);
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

    /// <summary>The debug adapter registered for a debugger type, or null when no definition declares that type.</summary>
    public DebugAdapterBinding? FindDebugAdapter(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return _byDebugType.GetValueOrDefault(type) is { DebugAdapter: { } setting } language
            ? new DebugAdapterBinding(setting.Provider, language.Origin)
            : null;
    }

    /// <summary>Every debugger type some registered definition declares.</summary>
    public IEnumerable<string> DebugAdapterTypes => _byDebugType.Keys;

    /// <summary>
    /// The language of a file, from its name alone (the file need not exist; '/' and '\' both separate directories).
    /// An exact file name wins over extensions, and the longest matching extension wins (<c>.d.ts</c> over
    /// <c>.ts</c>); both compare ignoring case. Anything unrecognized is <see cref="PlainText"/>.
    /// </summary>
    public LanguageDefinition Detect(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path.AsSpan(path.AsSpan().LastIndexOfAny('/', '\\') + 1);
        if (_byFileName.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var byName))
        {
            return byName;
        }

        var extensions = _byExtension.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var dot = name.IndexOf('.'); dot >= 0;)
        {
            if (extensions.TryGetValue(name[dot..], out var byExtension))
            {
                return byExtension;
            }

            var next = name[(dot + 1)..].IndexOf('.');
            dot = next < 0 ? -1 : dot + 1 + next;
        }

        return PlainText;
    }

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

        if (definition.DebugAdapter is { } debugAdapter && _byDebugType.TryGetValue(debugAdapter.Type, out var typeOwner))
        {
            Reject("debugAdapter.type", $"Debugger type '{debugAdapter.Type}' is already claimed by {Describe(typeOwner)}.");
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

        if (definition.DebugAdapter is { } debugType)
        {
            _byDebugType.Add(debugType.Type, definition);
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

/// <summary>A debugger type's adapter: the command that starts it and the origin of the definition that declares it.</summary>
public sealed record DebugAdapterBinding(ProviderCommand Command, DefinitionOrigin Origin);
