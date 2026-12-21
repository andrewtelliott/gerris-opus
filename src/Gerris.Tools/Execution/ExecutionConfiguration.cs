using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Tools.Execution;

/// <summary>What a command is for; the wire names are the lower-case member names (<c>build</c>, <c>run</c>, ...).</summary>
[JsonConverter(typeof(ExecutionCommandKindConverter))]
public enum ExecutionCommandKind
{
    Build,
    Run,
    Test,
    Clean,
    Restore,

    /// <summary>Anything else the workspace wants to offer by id.</summary>
    Custom,
}

/// <summary>Where a declared command's program runs.</summary>
public enum ExecutionConsole
{
    /// <summary>Output is captured into the execution operation; the program has no terminal.</summary>
    Captured,

    /// <summary>Runs in a pseudo-terminal of the integrated terminal panel: typed input reaches the program.</summary>
    IntegratedTerminal,
}

/// <summary>
/// One declared command: a program and its argument array, started without a shell, so every argument reaches the
/// program verbatim (spaces, quotes and metacharacters included).
/// </summary>
public sealed record ExecutionCommand
{
    /// <summary>Stable identifier, unique in the file: 1-64 characters from a-z, 0-9, '-', '_' and '.', starting with a letter or digit.</summary>
    public required string Id { get; init; }

    public required ExecutionCommandKind Kind { get; init; }

    /// <summary>Optional text shown next to the id.</summary>
    public string? Description { get; init; }

    /// <summary>Where the program runs; <see cref="ExecutionConsole.Captured"/> unless the file says <c>integratedTerminal</c>.</summary>
    [JsonConverter(typeof(ExecutionConsoleConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ExecutionConsole Console { get; init; } = ExecutionConsole.Captured;

    /// <summary>The program: a name or path. How it is located, and whether it may run, is decided when it is launched.</summary>
    public required string Executable { get; init; }

    /// <summary>One entry per argument, in order. Never a command line: nothing is split, expanded or quoted.</summary>
    [JsonPropertyName("args")]
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// '/'-separated directory relative to the workspace root; null means the root itself. Validated on reading, and
    /// resolved again through <see cref="WorkspaceRoot.Resolve"/> at launch, because links can change in between.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Variables set on top of the inherited environment, in file order.</summary>
    [JsonPropertyName("env")]
    public IReadOnlyDictionary<string, string> Environment { get; init; } = ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>
/// The workspace's declared build/run/test commands (<see cref="FilePath"/>).
/// <para>
/// The file lives inside the workspace, so it is untrusted input: it only describes commands, and nothing in it can
/// state or grant trust (such a property is an unknown property). Running any of its commands requires execution
/// trust for the workspace, which the launching side enforces (G-212, G-287).
/// </para>
/// </summary>
public sealed record ExecutionConfiguration
{
    public const int CurrentVersion = 1;

    /// <summary>Where the file lives, relative to the workspace root.</summary>
    public const string FilePath = ".gerris/execution.json";

    public static ExecutionConfiguration Empty { get; } = new();

    /// <summary>Schema version; optional in the file, always written.</summary>
    public int Version { get; init; } = CurrentVersion;

    public IReadOnlyList<ExecutionCommand> Commands { get; init; } = [];
}

/// <summary>Stable identifiers of <see cref="ExecutionDiagnostic.Code"/>.</summary>
public static class ExecutionDiagnosticCodes
{
    /// <summary>Not JSON at all, or a property is repeated within one object.</summary>
    public const string InvalidJson = "invalid_json";

    /// <summary>A value has the wrong JSON type (null included).</summary>
    public const string InvalidType = "invalid_type";

    public const string UnknownProperty = "unknown_property";

    /// <summary>A command's <c>console</c> is not a known console name.</summary>
    public const string InvalidConsole = "invalid_console";

    public const string MissingProperty = "missing_property";
    public const string UnsupportedVersion = "unsupported_version";
    public const string InvalidId = "invalid_id";
    public const string DuplicateId = "duplicate_id";
    public const string InvalidKind = "invalid_kind";
    public const string EmptyExecutable = "empty_executable";

    /// <summary><c>args</c> is a command-line string (or anything else that is not an array).</summary>
    public const string ArgumentsNotArray = "arguments_not_array";

    /// <summary>A NUL character in the executable, an argument or an environment value: no OS can pass it.</summary>
    public const string NulCharacter = "nul_character";

    public const string InvalidEnvironmentName = "invalid_environment_name";
    public const string AbsoluteWorkingDirectory = "absolute_working_directory";

    /// <summary>The working directory leaves the workspace, by <c>..</c> or through a link.</summary>
    public const string WorkingDirectoryOutsideWorkspace = "working_directory_outside_workspace";

    /// <summary>The working directory is not a portable '/'-separated directory path, or names a file.</summary>
    public const string InvalidWorkingDirectory = "invalid_working_directory";

    /// <summary>The configuration file exists but could not be read (I/O error, or it resolves outside the workspace).</summary>
    public const string Unreadable = "unreadable";

    public const string TooLarge = "too_large";
}

/// <summary>One problem in a configuration file. <see cref="Path"/> is a JSON path such as <c>$.commands[2].args</c>.</summary>
public sealed record ExecutionDiagnostic(string Code, string Path, string Message)
{
    public override string ToString() => $"{Path}: {Code}: {Message}";
}

/// <summary>
/// What a file yielded: the commands that passed every check, and one diagnostic per problem. A command with any
/// problem is left out, so when <see cref="IsValid"/> is false the configuration is incomplete and must not be
/// written back over the file.
/// </summary>
public sealed record ExecutionConfigurationResult(ExecutionConfiguration Configuration, IReadOnlyList<ExecutionDiagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.Count == 0;
}

/// <summary>
/// Reads and writes the execution configuration file. Reading never throws for bad input: every problem becomes an
/// <see cref="ExecutionDiagnostic"/>. Hand-written files may contain comments and trailing commas; a file without
/// content is an empty configuration. Writing produces strict, canonical JSON (fixed property order, two-space
/// indentation, LF line endings, readable Unicode), so reading and writing a written file reproduces it byte for byte.
/// Comments are not preserved.
/// </summary>
public static class ExecutionConfigurationReader
{
    /// <summary>Configuration files are small; anything larger is rejected unread.</summary>
    public const int MaxFileBytes = 256 * 1024;

    private const int MaxIdLength = 64;

    private static readonly string[] RootProperties = ["version", "commands"];

    private static readonly string[] CommandProperties = ["id", "kind", "description", "console", "executable", "args", "workingDirectory", "env"];

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
    };

    private static readonly ExecutionJsonContext Canonical = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        NewLine = "\n",
    });

    /// <summary>
    /// Reads <see cref="ExecutionConfiguration.FilePath"/> of the workspace. A missing file is an empty, valid
    /// configuration; a file that is a link to somewhere outside the workspace is not read.
    /// </summary>
    public static ExecutionConfigurationResult Load(WorkspaceRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var file = root.Resolve(ExecutionConfiguration.FilePath);
        if (!file.IsSuccess)
        {
            return Failed(ExecutionDiagnosticCodes.Unreadable, file.Error.Message);
        }

        if (!file.Value.Exists)
        {
            return new ExecutionConfigurationResult(ExecutionConfiguration.Empty, []);
        }

        string json;
        try
        {
            var path = file.Value.Absolute.Value;
            var length = new FileInfo(path).Length;
            if (length > MaxFileBytes)
            {
                return Failed(ExecutionDiagnosticCodes.TooLarge, $"The configuration file is {length} bytes; the limit is {MaxFileBytes}.");
            }

            json = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failed(ExecutionDiagnosticCodes.Unreadable, OperationError.FromException(exception).Message);
        }

        return Read(json, root);
    }

    /// <summary>Parses and validates the text of a configuration file; working directories are confined to <paramref name="root"/>.</summary>
    public static ExecutionConfigurationResult Read(string json, WorkspaceRoot root)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(root);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ExecutionConfigurationResult(ExecutionConfiguration.Empty, []);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, DocumentOptions);
        }
        catch (JsonException exception)
        {
            return Failed(ExecutionDiagnosticCodes.InvalidJson, exception.Message);
        }

        using (document)
        {
            var diagnostics = new List<ExecutionDiagnostic>();
            var commands = ReadCommands(document.RootElement, root, diagnostics);
            var configuration = commands.Count == 0 ? ExecutionConfiguration.Empty : new ExecutionConfiguration { Commands = commands };
            return new ExecutionConfigurationResult(configuration, diagnostics);
        }
    }

    /// <summary>Serializes a configuration in the canonical file form accepted by <see cref="Read"/>.</summary>
    public static string Write(ExecutionConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return JsonSerializer.Serialize(configuration, Canonical.ExecutionConfiguration) + "\n";
    }

    private static ExecutionConfigurationResult Failed(string code, string message) =>
        new(ExecutionConfiguration.Empty, [new ExecutionDiagnostic(code, "$", message)]);

    private static List<ExecutionCommand> ReadCommands(JsonElement file, WorkspaceRoot root, List<ExecutionDiagnostic> diagnostics)
    {
        var commands = new List<ExecutionCommand>();
        if (file.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, "$", $"The configuration must be a JSON object, not {file.ValueKind}."));
            return commands;
        }

        foreach (var property in file.EnumerateObject())
        {
            if (!IsKnown(property, RootProperties))
            {
                diagnostics.Add(new ExecutionDiagnostic(
                    ExecutionDiagnosticCodes.UnknownProperty, $"$.{property.Name}", $"'{property.Name}' is not a configuration property: use version and commands."));
            }
        }

        // A file of another schema version cannot be interpreted, so none of its commands are taken.
        if (file.TryGetProperty("version", out var version))
        {
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number))
            {
                diagnostics.Add(new ExecutionDiagnostic(
                    ExecutionDiagnosticCodes.InvalidType, "$.version", $"'version' must be the integer {ExecutionConfiguration.CurrentVersion}."));
                return commands;
            }

            if (number != ExecutionConfiguration.CurrentVersion)
            {
                diagnostics.Add(new ExecutionDiagnostic(
                    ExecutionDiagnosticCodes.UnsupportedVersion, "$.version", $"Version {number} is not supported; this Gerris reads version {ExecutionConfiguration.CurrentVersion}."));
                return commands;
            }
        }

        if (!file.TryGetProperty("commands", out var list))
        {
            return commands;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, "$.commands", $"'commands' must be an array of command objects, not {list.ValueKind}."));
            return commands;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            if (ReadCommand(item, index++, root, ids, diagnostics) is { } command)
            {
                commands.Add(command);
            }
        }

        return commands;
    }

    /// <summary>Checks every property, reporting all problems; returns the command only when there were none.</summary>
    private static ExecutionCommand? ReadCommand(JsonElement element, int index, WorkspaceRoot root, HashSet<string> ids, List<ExecutionDiagnostic> diagnostics)
    {
        var before = diagnostics.Count;
        if (element.ValueKind != JsonValueKind.Object)
        {
            Report(ExecutionDiagnosticCodes.InvalidType, string.Empty, $"A command must be a JSON object, not {element.ValueKind}.");
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!IsKnown(property, CommandProperties))
            {
                Report(
                    ExecutionDiagnosticCodes.UnknownProperty,
                    $".{property.Name}",
                    $"'{property.Name}' is not a command property: use id, kind, description, executable, args, workingDirectory and env.");
            }
        }

        var id = Text("id", required: true);
        if (id is not null)
        {
            if (!IsIdentifier(id))
            {
                Report(
                    ExecutionDiagnosticCodes.InvalidId,
                    ".id",
                    $"'{id}' is not a command id: use 1-{MaxIdLength} characters from a-z, 0-9, '-', '_' and '.', starting with a letter or digit.");
            }
            else if (!ids.Add(id))
            {
                Report(ExecutionDiagnosticCodes.DuplicateId, ".id", $"Command id '{id}' is already used by an earlier command.");
            }
        }

        var kind = default(ExecutionCommandKind);
        if (Text("kind", required: true) is { } kindName && !ExecutionCommandKindConverter.TryParse(kindName, out kind))
        {
            Report(ExecutionDiagnosticCodes.InvalidKind, ".kind", $"'{kindName}' is not a command kind: use {string.Join(", ", ExecutionCommandKindConverter.Names)}.");
        }

        var description = Text("description", required: false);

        var console = ExecutionConsole.Captured;
        if (Text("console", required: false) is { } consoleName)
        {
            if (consoleName == "integratedTerminal")
            {
                console = ExecutionConsole.IntegratedTerminal;
            }
            else
            {
                Report(ExecutionDiagnosticCodes.InvalidConsole, ".console", $"'{consoleName}' is not a console: use integratedTerminal, or omit 'console' to capture output.");
            }
        }

        var executable = Text("executable", required: true);
        if (executable is not null)
        {
            if (string.IsNullOrWhiteSpace(executable))
            {
                Report(ExecutionDiagnosticCodes.EmptyExecutable, ".executable", "'executable' must name a program.");
            }
            else if (executable.Contains('\0'))
            {
                Report(ExecutionDiagnosticCodes.NulCharacter, ".executable", "'executable' contains a NUL character.");
            }
        }

        IReadOnlyList<string> arguments = [];
        if (element.TryGetProperty("args", out var args))
        {
            if (args.ValueKind != JsonValueKind.Array)
            {
                Report(
                    ExecutionDiagnosticCodes.ArgumentsNotArray,
                    ".args",
                    $"'args' must be an array with one string per argument, not {args.ValueKind}: arguments reach the program verbatim and are never split or run through a shell.");
            }
            else
            {
                var values = new string[args.GetArrayLength()];
                var i = 0;
                foreach (var item in args.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        Report(ExecutionDiagnosticCodes.InvalidType, $".args[{i}]", $"An argument must be a string, not {item.ValueKind}.");
                    }
                    else if ((values[i] = item.GetString()!).Contains('\0'))
                    {
                        Report(ExecutionDiagnosticCodes.NulCharacter, $".args[{i}]", "The argument contains a NUL character.");
                    }

                    i++;
                }

                arguments = values;
            }
        }

        var workingDirectory = Text("workingDirectory", required: false);
        if (workingDirectory is not null && WorkingDirectoryProblem(workingDirectory, root) is { } problem)
        {
            Report(problem.Code, ".workingDirectory", problem.Message);
        }

        IReadOnlyDictionary<string, string> environment = ReadOnlyDictionary<string, string>.Empty;
        if (element.TryGetProperty("env", out var env))
        {
            if (env.ValueKind != JsonValueKind.Object)
            {
                Report(ExecutionDiagnosticCodes.InvalidType, ".env", $"'env' must be an object mapping variable names to string values, not {env.ValueKind}.");
            }
            else
            {
                // Insertion-ordered, so the variables are written back in file order.
                var variables = new OrderedDictionary<string, string>();
                foreach (var variable in env.EnumerateObject())
                {
                    var name = variable.Name;
                    if (name.Length == 0 || name.Contains('=') || name.Contains('\0'))
                    {
                        Report(ExecutionDiagnosticCodes.InvalidEnvironmentName, ".env", $"'{name}' is not an environment variable name: it must not be empty or contain '='.");
                    }
                    else if (variable.Value.ValueKind != JsonValueKind.String)
                    {
                        Report(ExecutionDiagnosticCodes.InvalidType, $".env.{name}", $"The value of '{name}' must be a string, not {variable.Value.ValueKind}.");
                    }
                    else
                    {
                        var value = variable.Value.GetString()!;
                        if (value.Contains('\0'))
                        {
                            Report(ExecutionDiagnosticCodes.NulCharacter, $".env.{name}", $"The value of '{name}' contains a NUL character.");
                        }
                        else
                        {
                            variables.Add(name, value);
                        }
                    }
                }

                environment = variables;
            }
        }

        if (diagnostics.Count != before)
        {
            return null;
        }

        return new ExecutionCommand
        {
            Id = id!,
            Kind = kind,
            Description = description,
            Console = console,
            Executable = executable!,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            Environment = environment,
        };

        void Report(string code, string property, string message) =>
            diagnostics.Add(new ExecutionDiagnostic(code, $"$.commands[{index}]{property}", message));

        string? Text(string name, bool required)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                if (required)
                {
                    Report(ExecutionDiagnosticCodes.MissingProperty, $".{name}", $"'{name}' is required.");
                }

                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Report(ExecutionDiagnosticCodes.InvalidType, $".{name}", $"'{name}' must be a string, not {value.ValueKind}.");
                return null;
            }

            return value.GetString();
        }
    }

    /// <summary>
    /// The lexical checks are the same on every platform (the file is shared through version control), so drive
    /// prefixes, backslashes and names Windows cannot create are rejected everywhere. The physical check follows links.
    /// </summary>
    private static (string Code, string Message)? WorkingDirectoryProblem(string value, WorkspaceRoot root)
    {
        if (value.Length > 0 && (value[0] is '/' or '\\' || (value.Length >= 2 && value[1] == ':' && char.IsAsciiLetter(value[0]))))
        {
            return (ExecutionDiagnosticCodes.AbsoluteWorkingDirectory, $"'{value}' is absolute; the working directory must be relative to the workspace root.");
        }

        if (value.Contains('\\') || value.Contains('\0'))
        {
            return (ExecutionDiagnosticCodes.InvalidWorkingDirectory, "The working directory must be a path with '/' between directories, without '\\' or NUL characters.");
        }

        // With rooted paths and NUL excluded, the rules without name restrictions fail only for a ".." that climbs out.
        if (!WorkspacePath.TryParse(value, PathRules.Linux, out _, out _))
        {
            return (ExecutionDiagnosticCodes.WorkingDirectoryOutsideWorkspace, $"'{value}' escapes the workspace root.");
        }

        if (!WorkspacePath.TryParse(value, PathRules.Windows, out _, out _))
        {
            return (ExecutionDiagnosticCodes.InvalidWorkingDirectory, $"'{value}' contains a directory name that is not valid on Windows.");
        }

        var resolved = root.Resolve(value);
        if (!resolved.IsSuccess)
        {
            var code = resolved.Error.Code == ErrorCodes.OutsideWorkspace
                ? ExecutionDiagnosticCodes.WorkingDirectoryOutsideWorkspace
                : ExecutionDiagnosticCodes.InvalidWorkingDirectory;
            return (code, resolved.Error.Message);
        }

        return File.Exists(resolved.Value.Absolute.Value)
            ? (ExecutionDiagnosticCodes.InvalidWorkingDirectory, $"'{value}' is a file, not a directory.")
            : null;
    }

    private static bool IsKnown(JsonProperty property, string[] names)
    {
        foreach (var name in names)
        {
            if (property.NameEquals(name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIdentifier(string value)
    {
        if (value.Length is 0 or > MaxIdLength || !IsLowerAlphanumeric(value[0]))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!IsLowerAlphanumeric(c) && c is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowerAlphanumeric(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
}

/// <summary>The single table of kind wire names, used by the reader and (through the serializer) the writer.</summary>
internal sealed class ExecutionCommandKindConverter : JsonConverter<ExecutionCommandKind>
{
    /// <summary>Indexed by the enum value.</summary>
    internal static readonly string[] Names = ["build", "run", "test", "clean", "restore", "custom"];

    internal static bool TryParse(string name, out ExecutionCommandKind kind)
    {
        var index = Array.IndexOf(Names, name);
        kind = (ExecutionCommandKind)index;
        return index >= 0;
    }

    public override ExecutionCommandKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && TryParse(reader.GetString()!, out var kind)
            ? kind
            : throw new JsonException($"A command kind is one of: {string.Join(", ", Names)}.");

    public override void Write(Utf8JsonWriter writer, ExecutionCommandKind value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Names[(int)value]);
}

/// <summary>Writes <see cref="ExecutionConsole.IntegratedTerminal"/> as its file name; the writer omits the default.</summary>
internal sealed class ExecutionConsoleConverter : JsonConverter<ExecutionConsole>
{
    public override ExecutionConsole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && reader.GetString() == "integratedTerminal"
            ? ExecutionConsole.IntegratedTerminal
            : throw new JsonException("A console is integratedTerminal.");

    public override void Write(Utf8JsonWriter writer, ExecutionConsole value, JsonSerializerOptions options) =>
        writer.WriteStringValue("integratedTerminal");
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ExecutionConfiguration))]
internal sealed partial class ExecutionJsonContext : JsonSerializerContext;
