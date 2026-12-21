using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Gerris.Languages.Definitions;

/// <summary>Who supplied a definition. Set by the loader from where the file was read, never from the file itself.</summary>
public enum DefinitionOrigin
{
    /// <summary>Shipped with Gerris.</summary>
    BuiltIn,

    /// <summary>The user's own configuration directory.</summary>
    User,

    /// <summary>Files inside the open workspace: untrusted until the user trusts the workspace.</summary>
    Workspace,
}

/// <summary>
/// One language, declared as data (<c>languages/&lt;id&gt;.json</c>): how its files are recognized, which Tree-sitter
/// grammar and queries it uses, its editing settings, and how its language server and debug adapter are started.
/// Omitted properties take the defaults below (constructor defaults, which the source-generated serializer honours).
/// </summary>
/// <param name="Id">Stable identifier (lower-case), e.g. <c>csharp</c>.</param>
/// <param name="Name">Display name; <see cref="DisplayName"/> falls back to the id.</param>
/// <param name="Extensions">File name suffixes including the leading dot (<c>.cs</c>, <c>.d.ts</c>), matched ignoring case.</param>
/// <param name="FileNames">Exact file names (<c>Dockerfile</c>), matched ignoring case; they win over extensions.</param>
/// <param name="Grammar">Tree-sitter grammar id (<c>c-sharp</c> → library <c>tree-sitter-c-sharp</c>); null when there is none.</param>
/// <param name="Queries">Highlight and injection query files.</param>
/// <param name="Comments">Comment markers; none by default.</param>
/// <param name="Indentation">Indentation; <see cref="IndentationSettings.Default"/> when omitted.</param>
/// <param name="LanguageServer">How the language server is started; null when the language has none.</param>
/// <param name="DebugAdapter">The debug adapter this language's debugger type is started with; null when the language has none.</param>
public sealed record LanguageDefinition(
    string Id,
    string? Name = null,
    IReadOnlyList<string>? Extensions = null,
    IReadOnlyList<string>? FileNames = null,
    string? Grammar = null,
    QueryReferences? Queries = null,
    CommentSettings? Comments = null,
    IndentationSettings? Indentation = null,
    ProviderCommand? LanguageServer = null,
    DebugAdapterSetting? DebugAdapter = null)
{
    public IReadOnlyList<string> Extensions { get; init; } = Extensions ?? [];

    public IReadOnlyList<string> FileNames { get; init; } = FileNames ?? [];

    public CommentSettings Comments { get; init; } = Comments ?? CommentSettings.None;

    public IndentationSettings Indentation { get; init; } = Indentation ?? IndentationSettings.Default;

    /// <summary>Who supplied the definition; decides whether its provider commands may run (see <c>ProviderExecutableResolver</c>).</summary>
    [JsonIgnore]
    public DefinitionOrigin Origin { get; init; }

    /// <summary>Where the definition was read from (a file path for loaded definitions).</summary>
    [JsonIgnore]
    public string? Source { get; init; }

    /// <summary>The property names the file actually declared; an override merges only these onto the built-in definition.</summary>
    [JsonIgnore]
    public IReadOnlySet<string> Declared { get; init; } = FrozenSet<string>.Empty;

    /// <summary>The origin of the definition that supplied <see cref="LanguageServer"/>; null means <see cref="Origin"/>.</summary>
    [JsonIgnore]
    public DefinitionOrigin? LanguageServerOrigin { get; init; }

    /// <summary>The origin of the definition that supplied <see cref="DebugAdapter"/>; null means <see cref="Origin"/>.</summary>
    [JsonIgnore]
    public DefinitionOrigin? DebugAdapterOrigin { get; init; }

    /// <summary>Who may run the language server command (see <c>ProviderExecutableResolver</c>).</summary>
    [JsonIgnore]
    public DefinitionOrigin LanguageServerCommandOrigin => LanguageServerOrigin ?? Origin;

    /// <summary>Who may run the debug adapter command (see <c>ProviderExecutableResolver</c>).</summary>
    [JsonIgnore]
    public DefinitionOrigin DebugAdapterCommandOrigin => DebugAdapterOrigin ?? Origin;

    [JsonIgnore]
    public string DisplayName => Name ?? Id;
}

/// <summary>Query files, as '/'-separated paths relative to the definition file's directory.</summary>
public sealed record QueryReferences(string? Highlights = null, string? Injections = null);

public sealed record BlockComment(string Start, string End);

/// <summary>Comment markers; a null marker means the language has no such comment form.</summary>
public sealed record CommentSettings(string? Line = null, BlockComment? Block = null)
{
    public static CommentSettings None { get; } = new();
}

/// <summary>
/// Indentation of one language. <see cref="IncreaseAfter"/> lists line endings after which the next line is indented
/// one level (<c>{</c> for C#, <c>:</c> for Python); <see cref="DecreaseBefore"/> lists line starts that are outdented.
/// </summary>
/// <param name="UseTabs">Indent with tab characters instead of spaces.</param>
/// <param name="Size">Columns per indentation level (also the tab width).</param>
/// <param name="IncreaseAfter">Line endings that open a block.</param>
/// <param name="DecreaseBefore">Line starts that close a block.</param>
public sealed record IndentationSettings(
    bool UseTabs = false,
    int Size = 4,
    IReadOnlyList<string>? IncreaseAfter = null,
    IReadOnlyList<string>? DecreaseBefore = null)
{
    public const int MaxSize = 16;

    /// <summary>Used by every language that does not say otherwise: four spaces, no block rules.</summary>
    public static IndentationSettings Default { get; } = new();

    public IReadOnlyList<string> IncreaseAfter { get; init; } = IncreaseAfter ?? [];

    public IReadOnlyList<string> DecreaseBefore { get; init; } = DecreaseBefore ?? [];

    /// <summary>The text of one indentation level.</summary>
    [JsonIgnore]
    public string Unit => UseTabs ? "\t" : new string(' ', Size);
}

/// <summary>
/// How an external provider (language server or debug adapter) is started. The command is a bare program name, an
/// absolute path or a workspace-relative path; whether it may run is decided by <c>ProviderExecutableResolver</c>.
/// </summary>
public sealed record ProviderCommand(
    string Command,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    [JsonPropertyName("args")]
    public IReadOnlyList<string> Arguments { get; init; } = Arguments ?? [];

    [JsonPropertyName("env")]
    public IReadOnlyDictionary<string, string> Environment { get; init; } = Environment ?? ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>
/// A debug adapter for one debugger <c>type</c> (the key a debug configuration names, e.g. <c>coreclr</c>), started
/// like a <see cref="ProviderCommand"/>. Declared flat in a definition: <c>"debugAdapter": {"type": "coreclr",
/// "command": "netcoredbg", "args": []}</c>.
/// </summary>
public sealed record DebugAdapterSetting(
    string Type,
    string Command,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    [JsonPropertyName("args")]
    public IReadOnlyList<string> Arguments { get; init; } = Arguments ?? [];

    [JsonPropertyName("env")]
    public IReadOnlyDictionary<string, string> Environment { get; init; } = Environment ?? ReadOnlyDictionary<string, string>.Empty;

    /// <summary>The command as a provider command, which is what <c>ProviderExecutableResolver</c> starts.</summary>
    [JsonIgnore]
    public ProviderCommand Provider => new(Command, Arguments, Environment);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    AllowDuplicateProperties = false,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    WriteIndented = true)]
[JsonSerializable(typeof(LanguageDefinition))]
internal sealed partial class LanguageJsonContext : JsonSerializerContext;
