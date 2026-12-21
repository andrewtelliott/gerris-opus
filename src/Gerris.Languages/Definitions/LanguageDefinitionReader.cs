using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Languages.Definitions;

/// <summary>Why a definition (or one of its properties) was rejected. <see cref="Property"/> is a JSON path.</summary>
public sealed record DefinitionDiagnostic(string Source, string Property, string Message)
{
    public override string ToString() => $"{Source}: {Property}: {Message}";
}

/// <summary>
/// Reads and writes language definition files. Reading never throws for bad input: malformed JSON, unknown or
/// duplicate properties, missing required properties and invalid values each become a
/// <see cref="DefinitionDiagnostic"/>, and the definition is rejected as a whole.
/// </summary>
public static class LanguageDefinitionReader
{
    /// <summary>Definition files are small; anything larger is rejected unread.</summary>
    public const int MaxFileBytes = 256 * 1024;

    private const int MaxIdLength = 64;

    /// <summary>Parses and validates one definition. Returns null (with at least one diagnostic added) when rejected.</summary>
    public static LanguageDefinition? Read(string json, string source, DefinitionOrigin origin, ICollection<DefinitionDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(diagnostics);
        LanguageDefinition? definition;
        try
        {
            definition = JsonSerializer.Deserialize(json, LanguageJsonContext.Default.LanguageDefinition);
        }
        catch (JsonException exception)
        {
            diagnostics.Add(new DefinitionDiagnostic(source, exception.Path ?? "$", exception.Message));
            return null;
        }

        if (definition is null)
        {
            diagnostics.Add(new DefinitionDiagnostic(source, "$", "A language definition object is required."));
            return null;
        }

        definition = definition with { Origin = origin, Source = source, Declared = DeclaredProperties(json) };
        return Validate(definition, diagnostics) ? definition : null;
    }

    /// <summary>The top-level property names of a definition that already deserialized, so a missing key can be told from an empty one.</summary>
    private static IReadOnlySet<string> DeclaredProperties(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            names.Add(property.Name);
        }

        return names;
    }

    /// <summary>Serializes a definition in the file format accepted by <see cref="Read"/>.</summary>
    public static string Write(LanguageDefinition definition) =>
        JsonSerializer.Serialize(definition, LanguageJsonContext.Default.LanguageDefinition);

    /// <summary>
    /// Reads every <c>*.json</c> file directly inside <paramref name="directory"/> in ordinal file-name order.
    /// Unreadable directories and files are reported as diagnostics.
    /// </summary>
    public static IReadOnlyList<LanguageDefinition> LoadDirectory(string directory, DefinitionOrigin origin, ICollection<DefinitionDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, "*.json");
        }
        catch (DirectoryNotFoundException) when (origin != DefinitionOrigin.BuiltIn)
        {
            // Users and workspaces define languages only when they want to; without a folder there is nothing to report.
            return [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new DefinitionDiagnostic(directory, "$", OperationError.FromException(exception).Message));
            return [];
        }

        Array.Sort(files, StringComparer.Ordinal);
        var definitions = new List<LanguageDefinition>(files.Length);
        foreach (var file in files)
        {
            string json;
            try
            {
                var length = new FileInfo(file).Length;
                if (length > MaxFileBytes)
                {
                    diagnostics.Add(new DefinitionDiagnostic(file, "$", $"Definition file is {length} bytes; the limit is {MaxFileBytes}."));
                    continue;
                }

                json = File.ReadAllText(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                diagnostics.Add(new DefinitionDiagnostic(file, "$", OperationError.FromException(exception).Message));
                continue;
            }

            if (Read(json, file, origin, diagnostics) is { } definition)
            {
                definitions.Add(definition);
            }
        }

        return definitions;
    }

    /// <summary>Checks every value; all problems are reported, not just the first.</summary>
    internal static bool Validate(LanguageDefinition definition, ICollection<DefinitionDiagnostic> diagnostics)
    {
        var source = definition.Source ?? definition.Id;
        var valid = true;

        if (!IsIdentifier(definition.Id, "-_+#."))
        {
            Report("id", $"'{definition.Id}' is not a language id: use 1-{MaxIdLength} characters from a-z, 0-9, '-', '_', '+', '#', '.', starting with a letter or digit.");
        }

        if (definition.Name is { } name && string.IsNullOrWhiteSpace(name))
        {
            Report("name", "The name must not be blank.");
        }

        CheckList(definition.Extensions, "extensions", unique: true, e =>
            e.Length >= 2 && e[0] == '.' && e[^1] != '.' && !e.Contains("..", StringComparison.Ordinal) && IsFileNamePart(e)
                ? null
                : "is not a file extension: it must start with '.', and must not contain separators, wildcards, whitespace or empty parts.");
        CheckList(definition.FileNames, "fileNames", unique: true, f =>
            f.Length > 0 && f is not ("." or "..") && IsFileNamePart(f)
                ? null
                : "is not a file name: it must not be empty or contain separators, wildcards or whitespace.");

        if (definition.Grammar is { } grammar && !IsIdentifier(grammar, "-_"))
        {
            Report("grammar", $"'{grammar}' is not a grammar id: use a-z, 0-9, '-' and '_', starting with a letter or digit.");
        }

        if (definition.Queries is { } queries)
        {
            CheckQuery(queries.Highlights, "queries.highlights");
            CheckQuery(queries.Injections, "queries.injections");
        }

        if (definition.Comments.Line is { } line)
        {
            CheckToken(line, "comments.line");
        }

        if (definition.Comments.Block is { } block)
        {
            CheckToken(block.Start, "comments.block.start");
            CheckToken(block.End, "comments.block.end");
        }

        var indentation = definition.Indentation;
        if (indentation.Size is < 1 or > IndentationSettings.MaxSize)
        {
            Report("indentation.size", $"{indentation.Size} is out of range: the size must be 1-{IndentationSettings.MaxSize}.");
        }

        CheckList(indentation.IncreaseAfter, "indentation.increaseAfter", unique: true, TokenProblem);
        CheckList(indentation.DecreaseBefore, "indentation.decreaseBefore", unique: true, TokenProblem);
        CheckProvider(definition.LanguageServer, "languageServer");
        if (definition.DebugAdapter is { } debugAdapter)
        {
            if (!IsIdentifier(debugAdapter.Type, "-_."))
            {
                Report("debugAdapter.type", $"'{debugAdapter.Type}' is not a debugger type: use 1-{MaxIdLength} characters from a-z, 0-9, '-', '_', '.', starting with a letter or digit.");
            }

            CheckProvider(debugAdapter.Provider, "debugAdapter");
        }
        return valid;

        void Report(string property, string message)
        {
            valid = false;
            diagnostics.Add(new DefinitionDiagnostic(source, property, message));
        }

        void CheckList(IReadOnlyList<string> values, string property, bool unique, Func<string, string?> problem)
        {
            var seen = unique ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
            for (var i = 0; i < values.Count; i++)
            {
                // Collection elements are not covered by the serializer's nullability checks.
                if ((string?)values[i] is not { } value)
                {
                    Report($"{property}[{i}]", "A string is required.");
                }
                else if (problem(value) is { } message)
                {
                    Report($"{property}[{i}]", $"'{value}' {message}");
                }
                else if (seen?.Add(value) == false)
                {
                    Report($"{property}[{i}]", $"'{value}' is listed more than once.");
                }
            }
        }

        void CheckToken(string value, string property)
        {
            if (TokenProblem(value) is { } message)
            {
                Report(property, $"'{value}' {message}");
            }
        }

        void CheckQuery(string? reference, string property)
        {
            // The strictest portable rules: relative, no root escape, no characters Windows rejects.
            if (reference is not null && (!WorkspacePath.TryParse(reference, PathRules.Windows, out var path, out _) || path.IsRoot || reference.Contains('\\')))
            {
                Report(property, $"'{reference}' is not a query file reference: use a '/'-separated path relative to the definition file, without '..'.");
            }
        }

        void CheckProvider(ProviderCommand? provider, string property)
        {
            if (provider is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(provider.Command) || provider.Command.Any(char.IsControl))
            {
                Report($"{property}.command", "The command must be a program name or path without control characters.");
            }

            CheckList(provider.Arguments, $"{property}.args", unique: false, a => a.Contains('\0') ? "contains a NUL character." : null);
            foreach (var (key, value) in provider.Environment)
            {
                if (key.Length == 0 || key.Contains('=') || key.Contains('\0'))
                {
                    Report($"{property}.env", $"'{key}' is not an environment variable name.");
                }
                else if ((string?)value is null || value.Contains('\0'))
                {
                    Report($"{property}.env.{key}", "A string without NUL characters is required.");
                }
            }
        }
    }

    private static string? TokenProblem(string token) =>
        token.Length == 0 || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            ? "is not a marker: it must not be empty or contain whitespace."
            : null;

    private static bool IsIdentifier(string value, string punctuation)
    {
        if (value.Length is 0 or > MaxIdLength || !IsLowerAlphanumeric(value[0]))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!IsLowerAlphanumeric(c) && !punctuation.Contains(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowerAlphanumeric(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);

    private static bool IsFileNamePart(string value)
    {
        foreach (var c in value)
        {
            if (c is '/' or '\\' or '*' or '?' || char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }
}
