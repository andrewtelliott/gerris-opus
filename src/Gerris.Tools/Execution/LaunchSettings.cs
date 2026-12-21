using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Tools.Execution;

/// <summary>A profile Gerris can launch (<c>commandName</c> <c>Project</c>), with its values resolved. Nothing is started by reading it.</summary>
/// <param name="Arguments">From <c>commandLineArgs</c>, split by <see cref="CommandLineArguments"/>.</param>
/// <param name="Environment">From <c>environmentVariables</c>, in file order.</param>
/// <param name="ApplicationUrls">From <c>applicationUrl</c> (split on ';'), each an http or https URL as written.</param>
public sealed record LaunchProfile(
    string Name,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> ApplicationUrls);

/// <summary>
/// A profile of another kind (<c>IISExpress</c>, <c>Docker</c>, <c>Executable</c>, ...). It is listed with its name and
/// command name so the user sees it, and it can never be launched.
/// </summary>
public sealed record UnsupportedLaunchProfile(string Name, string CommandName);

/// <summary>
/// What a launch settings file yielded: the launchable profiles, the unsupported ones, and one diagnostic per problem.
/// A profile with a problem is left out, so when <see cref="IsValid"/> is false the profile list is incomplete.
/// </summary>
public sealed record LaunchSettingsResult(
    IReadOnlyList<LaunchProfile> Profiles,
    IReadOnlyList<UnsupportedLaunchProfile> Unsupported,
    IReadOnlyList<ExecutionDiagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.Count == 0;
}

/// <summary>Stable identifiers of launch settings <see cref="ExecutionDiagnostic.Code"/> values that are specific to this file.</summary>
public static class LaunchSettingsDiagnosticCodes
{
    /// <summary><c>commandLineArgs</c> has a quotation mark that is never closed.</summary>
    public const string UnterminatedQuote = "unterminated_quote";

    /// <summary><c>applicationUrl</c> has an entry that is not an http or https URL.</summary>
    public const string InvalidUrl = "invalid_url";

    public const string EmptyProfileName = "empty_profile_name";
}

/// <summary>
/// Reads the launch profiles of a project: <c>Properties/launchSettings.json</c> beside the project file. Comments,
/// trailing commas and a UTF-8 byte order mark are accepted. Only <c>commandName</c> <c>Project</c> is launchable;
/// other profiles are returned as <see cref="UnsupportedLaunchProfile"/>. Other profile properties (for example
/// <c>launchBrowser</c>) and top-level sections (for example <c>iisSettings</c>) are not part of this model and are ignored.
/// Reading never throws for bad input.
/// </summary>
public static class LaunchSettingsReader
{
    /// <summary>The only <c>commandName</c> that is launchable.</summary>
    public const string ProjectCommandName = "Project";

    /// <summary>Settings files are small; a larger file is rejected unread.</summary>
    public const int MaxFileBytes = 256 * 1024;

    private const string FileName = "Properties/launchSettings.json";

    private static readonly byte[] Utf8ByteOrderMark = [0xEF, 0xBB, 0xBF];

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
    };

    /// <summary>
    /// Reads the file beside <paramref name="project"/> (a workspace-relative project path). A missing file means no
    /// profiles and is valid. The file is read through the workspace root, so a link out of the workspace is not followed.
    /// </summary>
    public static LaunchSettingsResult Load(WorkspaceRoot root, WorkspacePath project)
    {
        ArgumentNullException.ThrowIfNull(root);
        var directory = project.Parent;
        var relative = directory.IsRoot ? FileName : $"{directory.Value}/{FileName}";
        var file = root.Resolve(relative);
        if (!file.IsSuccess)
        {
            return Failed(ExecutionDiagnosticCodes.Unreadable, file.Error.Message);
        }

        if (!file.Value.Exists)
        {
            return new LaunchSettingsResult([], [], []);
        }

        byte[] bytes;
        var path = file.Value.Absolute.Value;
        try
        {
            var length = new FileInfo(path).Length;
            if (length > MaxFileBytes)
            {
                return Failed(ExecutionDiagnosticCodes.TooLarge, $"The launch settings file is {length} bytes; the limit is {MaxFileBytes}.");
            }

            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failed(ExecutionDiagnosticCodes.Unreadable, OperationError.FromException(exception).Message);
        }

        return Read(bytes);
    }

    /// <summary>Parses the UTF-8 bytes of a launch settings file.</summary>
    public static LaunchSettingsResult Read(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Span.StartsWith(Utf8ByteOrderMark.AsSpan()))
        {
            utf8 = utf8[Utf8ByteOrderMark.Length..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8, DocumentOptions);
        }
        catch (JsonException exception)
        {
            return Failed(ExecutionDiagnosticCodes.InvalidJson, exception.Message);
        }

        using (document)
        {
            var diagnostics = new List<ExecutionDiagnostic>();
            var profiles = new List<LaunchProfile>();
            var unsupported = new List<UnsupportedLaunchProfile>();
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, "$", $"The launch settings must be a JSON object, not {root.ValueKind}."));
            }
            else if (root.TryGetProperty("profiles", out var list))
            {
                if (list.ValueKind != JsonValueKind.Object)
                {
                    diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, "$.profiles", $"'profiles' must be an object, not {list.ValueKind}."));
                }
                else
                {
                    foreach (var property in list.EnumerateObject())
                    {
                        ReadProfile(property, diagnostics, profiles, unsupported);
                    }
                }
            }

            return new LaunchSettingsResult(profiles, unsupported, diagnostics);
        }
    }

    private static void ReadProfile(JsonProperty property, List<ExecutionDiagnostic> diagnostics, List<LaunchProfile> profiles, List<UnsupportedLaunchProfile> unsupported)
    {
        var name = property.Name;
        var at = $"$.profiles.{name}";
        var before = diagnostics.Count;
        if (name.Trim().Length == 0)
        {
            diagnostics.Add(new ExecutionDiagnostic(LaunchSettingsDiagnosticCodes.EmptyProfileName, "$.profiles", "A profile needs a name."));
        }

        var element = property.Value;
        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, at, $"A profile must be an object, not {element.ValueKind}."));
            return;
        }

        if (!element.TryGetProperty("commandName", out var commandName))
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.MissingProperty, $"{at}.commandName", "'commandName' is required."));
            return;
        }

        if (commandName.ValueKind != JsonValueKind.String)
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, $"{at}.commandName", $"'commandName' must be a string, not {commandName.ValueKind}."));
            return;
        }

        var kind = commandName.GetString()!;
        if (kind != ProjectCommandName)
        {
            unsupported.Add(new UnsupportedLaunchProfile(name, kind));
            return;
        }

        var arguments = ReadArguments(element, at, diagnostics);
        var environment = ReadEnvironment(element, at, diagnostics);
        var urls = ReadUrls(element, at, diagnostics);
        if (diagnostics.Count == before)
        {
            profiles.Add(new LaunchProfile(name, arguments, environment, urls));
        }
    }

    private static IReadOnlyList<string> ReadArguments(JsonElement element, string at, List<ExecutionDiagnostic> diagnostics)
    {
        if (!element.TryGetProperty("commandLineArgs", out var value))
        {
            return [];
        }

        var path = $"{at}.commandLineArgs";
        if (value.ValueKind != JsonValueKind.String)
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, path, $"'commandLineArgs' must be a string, not {value.ValueKind}."));
            return [];
        }

        var text = value.GetString()!;
        if (text.Contains('\0'))
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.NulCharacter, path, "'commandLineArgs' contains a NUL character."));
            return [];
        }

        var split = CommandLineArguments.Split(text);
        if (!split.IsSuccess)
        {
            diagnostics.Add(new ExecutionDiagnostic(LaunchSettingsDiagnosticCodes.UnterminatedQuote, path, split.Error!.Message));
            return [];
        }

        return split.Value;
    }

    private static IReadOnlyDictionary<string, string> ReadEnvironment(JsonElement element, string at, List<ExecutionDiagnostic> diagnostics)
    {
        var variables = new OrderedDictionary<string, string>();
        if (!element.TryGetProperty("environmentVariables", out var environment))
        {
            return variables;
        }

        if (environment.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new ExecutionDiagnostic(
                ExecutionDiagnosticCodes.InvalidType, $"{at}.environmentVariables", $"'environmentVariables' must be an object, not {environment.ValueKind}."));
            return variables;
        }

        foreach (var variable in environment.EnumerateObject())
        {
            var name = variable.Name;
            var path = $"{at}.environmentVariables.{name}";
            if (name.Length == 0 || name.Contains('=') || name.Contains('\0'))
            {
                diagnostics.Add(new ExecutionDiagnostic(
                    ExecutionDiagnosticCodes.InvalidEnvironmentName, path, $"'{name}' is not an environment variable name: it must not be empty or contain '=' or NUL."));
            }
            else if (variable.Value.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, path, $"The value of '{name}' must be a string, not {variable.Value.ValueKind}."));
            }
            else if (variable.Value.GetString()!.Contains('\0'))
            {
                diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.NulCharacter, path, $"The value of '{name}' contains a NUL character."));
            }
            else
            {
                variables.Add(name, variable.Value.GetString()!);
            }
        }

        return variables;
    }

    private static IReadOnlyList<string> ReadUrls(JsonElement element, string at, List<ExecutionDiagnostic> diagnostics)
    {
        if (!element.TryGetProperty("applicationUrl", out var value))
        {
            return [];
        }

        var path = $"{at}.applicationUrl";
        if (value.ValueKind != JsonValueKind.String)
        {
            diagnostics.Add(new ExecutionDiagnostic(ExecutionDiagnosticCodes.InvalidType, path, $"'applicationUrl' must be a string, not {value.ValueKind}."));
            return [];
        }

        var urls = new List<string>();
        foreach (var part in value.GetString()!.Split(';'))
        {
            var url = part.Trim();
            if (url.Length == 0)
            {
                continue;
            }

            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                urls.Add(url);
            }
            else
            {
                diagnostics.Add(new ExecutionDiagnostic(LaunchSettingsDiagnosticCodes.InvalidUrl, path, $"'{url}' is not an http or https URL."));
            }
        }

        return urls;
    }

    private static LaunchSettingsResult Failed(string code, string message) =>
        new([], [], [new ExecutionDiagnostic(code, "$", message)]);
}
