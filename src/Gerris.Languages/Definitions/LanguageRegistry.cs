namespace Gerris.Languages.Definitions;

/// <summary>
/// The set of known languages, immutable once built (adding a language means building a new registry). Definitions
/// are registered in order; one whose id, extension or file name is already taken is rejected as a whole and
/// reported in <see cref="Diagnostics"/>, so the first definition always wins and nothing is half-registered.
/// <see cref="Load"/> adds two exceptions for user definitions: a user file whose id is a built-in one overrides it
/// field by field (see <see cref="Merge"/>), and a user definition claiming an extension or debugger type of a built-in
/// one takes it over, with a diagnostic. <see cref="PlainText"/> is always registered first: it is the fallback of
/// <see cref="Detect"/> and cannot be redefined.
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
    public static DefinitionDirectory BuiltInDirectory { get; } = new(BuiltInDefinitionsPath(AppContext.BaseDirectory), DefinitionOrigin.BuiltIn);

    /// <summary>Where the shipped definitions of an application in <paramref name="baseDirectory"/> are.</summary>
    internal static string BuiltInDefinitionsPath(string baseDirectory)
    {
        var directory = Path.TrimEndingDirectorySeparator(baseDirectory);
        var beside = Path.Combine(directory, "languages");
        return !Directory.Exists(beside) && directory.EndsWith(Path.Combine("Contents", "MacOS"), StringComparison.Ordinal)
            ? Path.Combine(Path.GetDirectoryName(directory)!, "Resources", "languages")
            : beside;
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

    /// <summary>
    /// Loads every definition file of the given directories, in order. Built-in definitions come first; a User file
    /// with the same id overrides the built-in one (once per id); a Workspace file never replaces an existing id.
    /// </summary>
    public static LanguageRegistry Load(params ReadOnlySpan<DefinitionDirectory> directories)
    {
        var registry = new LanguageRegistry();
        var definitions = new List<LanguageDefinition>();
        var overridden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            foreach (var definition in LanguageDefinitionReader.LoadDirectory(directory.Path, directory.Origin, registry._diagnostics))
            {
                Combine(definitions, overridden, definition, registry._diagnostics);
            }
        }

        foreach (var definition in definitions)
        {
            registry.Register(definition);
        }

        return registry;
    }

    public LanguageDefinition? Find(string id) => _byId.GetValueOrDefault(id);

    /// <summary>The debug adapter registered for a debugger type, or null when no definition declares that type.</summary>
    public DebugAdapterBinding? FindDebugAdapter(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return _byDebugType.GetValueOrDefault(type) is { DebugAdapter: { } setting } language
            ? new DebugAdapterBinding(setting.Provider, language.DebugAdapterCommandOrigin)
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

    /// <summary>Adds one loaded definition to the list, applying the override rules of <see cref="Load"/>.</summary>
    private static void Combine(
        List<LanguageDefinition> definitions,
        HashSet<string> overridden,
        LanguageDefinition incoming,
        List<DefinitionDiagnostic> diagnostics)
    {
        var index = definitions.FindIndex(d => d.Id == incoming.Id);
        if (index >= 0)
        {
            var existing = definitions[index];
            if (incoming.Origin != DefinitionOrigin.User || existing.Origin != DefinitionOrigin.BuiltIn || !overridden.Add(incoming.Id))
            {
                diagnostics.Add(new DefinitionDiagnostic(incoming.Source ?? incoming.Id, "id", $"Language '{incoming.Id}' is already defined by {Describe(existing)}."));
                return;
            }

            incoming = Merge(existing, incoming);
        }

        if (incoming.Origin == DefinitionOrigin.User)
        {
            TakeClaims(definitions, overridden, incoming, diagnostics);
        }

        if (index >= 0)
        {
            definitions[index] = incoming;
        }
        else
        {
            definitions.Add(incoming);
        }
    }

    /// <summary>
    /// The built-in definition with the properties the user file declares replaced. A property the file does not declare
    /// is inherited; a declared <c>"languageServer": null</c> switches the language server off. The merged definition keeps
    /// the built-in origin, and each command keeps the origin of the file that supplied it.
    /// </summary>
    private static LanguageDefinition Merge(LanguageDefinition builtIn, LanguageDefinition user)
    {
        var declared = user.Declared;
        return builtIn with
        {
            Name = declared.Contains("name") ? user.Name : builtIn.Name,
            Extensions = declared.Contains("extensions") ? user.Extensions : builtIn.Extensions,
            FileNames = declared.Contains("fileNames") ? user.FileNames : builtIn.FileNames,
            Grammar = declared.Contains("grammar") ? user.Grammar : builtIn.Grammar,
            Queries = declared.Contains("queries") ? user.Queries : builtIn.Queries,
            Comments = declared.Contains("comments") ? user.Comments : builtIn.Comments,
            Indentation = declared.Contains("indentation") ? user.Indentation : builtIn.Indentation,
            LanguageServer = declared.Contains("languageServer") ? user.LanguageServer : builtIn.LanguageServer,
            LanguageServerOrigin = declared.Contains("languageServer") ? user.Origin : builtIn.LanguageServerCommandOrigin,
            DebugAdapter = declared.Contains("debugAdapter") ? user.DebugAdapter : builtIn.DebugAdapter,
            DebugAdapterOrigin = declared.Contains("debugAdapter") ? user.Origin : builtIn.DebugAdapterCommandOrigin,
            Source = declared.Contains("queries") ? user.Source : builtIn.Source,
        };
    }

    /// <summary>
    /// A user definition takes an extension or debugger type that a built-in definition claims, and that built-in loses
    /// it with a diagnostic. Only done when that is the sole conflict: otherwise the claimant is left for
    /// <see cref="Register"/> to reject as usual.
    /// </summary>
    private static void TakeClaims(
        List<LanguageDefinition> definitions,
        HashSet<string> overridden,
        LanguageDefinition claimant,
        List<DefinitionDiagnostic> diagnostics)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var others = definitions.Where(d => d.Id != claimant.Id).ToList();
        var contested = claimant.Id == PlainText.Id
            || claimant.FileNames.Any(name => others.Any(d => d.FileNames.Contains(name, comparer)))
            || claimant.Extensions.Any(extension => others.Any(d => d.Extensions.Contains(extension, comparer) && !IsTakeable(d, overridden)))
            || claimant.DebugAdapter is { } claimed && others.Any(d => d.DebugAdapter?.Type == claimed.Type && !IsTakeable(d, overridden));
        if (contested)
        {
            return;
        }

        var source = claimant.Source ?? claimant.Id;
        for (var i = 0; i < definitions.Count; i++)
        {
            var owner = definitions[i];
            if (owner.Id == claimant.Id || !IsTakeable(owner, overridden))
            {
                continue;
            }

            var updated = owner;
            for (var k = 0; k < claimant.Extensions.Count; k++)
            {
                var extension = claimant.Extensions[k];
                if (updated.Extensions.Contains(extension, comparer))
                {
                    updated = updated with { Extensions = updated.Extensions.Where(e => !comparer.Equals(e, extension)).ToList() };
                    diagnostics.Add(new DefinitionDiagnostic(source, $"extensions[{k}]",
                        $"Extension '{extension}' moves from built-in '{owner.Id}' to '{claimant.Id}': user definitions win."));
                }
            }

            if (claimant.DebugAdapter is { } takenAdapter && updated.DebugAdapter?.Type == takenAdapter.Type)
            {
                updated = updated with { DebugAdapter = null, DebugAdapterOrigin = null };
                diagnostics.Add(new DefinitionDiagnostic(source, "debugAdapter.type",
                    $"Debugger type '{takenAdapter.Type}' moves from built-in '{owner.Id}' to '{claimant.Id}': user definitions win."));
            }

            definitions[i] = updated;
        }
    }

    /// <summary>A built-in definition no user file has overridden: its claims may be taken over by a user definition.</summary>
    private static bool IsTakeable(LanguageDefinition definition, HashSet<string> overridden) =>
        definition.Origin == DefinitionOrigin.BuiltIn && !overridden.Contains(definition.Id);
}

/// <summary>A directory of definition files and the trust origin its definitions get.</summary>
public readonly record struct DefinitionDirectory(string Path, DefinitionOrigin Origin);

/// <summary>A debugger type's adapter: the command that starts it and the origin of the definition that declares it.</summary>
public sealed record DebugAdapterBinding(ProviderCommand Command, DefinitionOrigin Origin);
