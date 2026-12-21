using System.IO;
using TextMateSharp.Grammars;
using TextMateSharp.Internal.Grammars.Reader;
using TextMateSharp.Internal.Types;
using TextMateSharp.Registry;
using TextMateSharp.Themes;

namespace Gerris.Languages.Highlighting;

/// <summary>
/// The TextMate grammar source: the bundled TextMateSharp grammars, plus the Gerris-owned grammars for TOML and
/// Visual Studio solution files, which ship as embedded resources. Every other scope is served by the bundled set.
/// </summary>
internal sealed class GerrisTextMateGrammars : IRegistryOptions
{
    private const string ResourcePrefix = "Gerris.Languages.Grammars.";

    private static readonly (string LanguageId, string ScopeName, string Resource)[] Owned =
    [
        ("toml", "source.toml", ResourcePrefix + "toml.tmLanguage.json"),
        ("solution", "source.sln", ResourcePrefix + "solution.tmLanguage.json"),
    ];

    /// <summary>Largest user grammar file read (external input, so bounded).</summary>
    public const long MaxUserGrammarBytes = 1024 * 1024;

    private readonly RegistryOptions _bundled = new(ThemeName.Light);
    private readonly Dictionary<string, (string Scope, IRawGrammar Grammar)> _user = new(StringComparer.Ordinal);

    /// <summary>
    /// Adds the grammar of a language id from a <c>.tmLanguage.json</c> file, scoped by the file's own <c>scopeName</c>.
    /// Returns that scope. Throws <see cref="InvalidDataException"/> for a file over <see cref="MaxUserGrammarBytes"/>
    /// or without a string <c>scopeName</c>; a file that is not JSON throws <see cref="System.Text.Json.JsonException"/>.
    /// </summary>
    public string AddUserGrammar(string languageId, string path)
    {
        if (new FileInfo(path).Length > MaxUserGrammarBytes)
        {
            throw new InvalidDataException($"The grammar file is larger than {MaxUserGrammarBytes} bytes.");
        }

        var bytes = File.ReadAllBytes(path);
        using var document = System.Text.Json.JsonDocument.Parse(bytes);
        if (!document.RootElement.TryGetProperty("scopeName", out var name) || name.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            throw new InvalidDataException("The grammar has no string scopeName.");
        }

        var scope = name.GetString()!;
        using var reader = new StreamReader(new MemoryStream(bytes));
        _user[languageId] = (scope, GrammarReader.ReadGrammarSync(reader));
        return scope;
    }

    /// <summary>Removes the user grammar of a language id, if any; the id then falls back to the bundled set.</summary>
    public void RemoveUserGrammar(string languageId) => _user.Remove(languageId);

    /// <summary>The TextMate scope of a language id: a user grammar, then a Gerris-owned grammar, then the bundled set.</summary>
    public string? ScopeFor(string languageId)
    {
        if (_user.TryGetValue(languageId, out var user))
        {
            return user.Scope;
        }

        foreach (var (id, scope, _) in Owned)
        {
            if (string.Equals(id, languageId, StringComparison.Ordinal))
            {
                return scope;
            }
        }

        return _bundled.GetScopeByLanguageId(languageId);
    }

    /// <inheritdoc />
    public IRawGrammar GetGrammar(string scopeName)
    {
        foreach (var user in _user.Values)
        {
            if (string.Equals(user.Scope, scopeName, StringComparison.Ordinal))
            {
                return user.Grammar;
            }
        }

        foreach (var (_, scope, resource) in Owned)
        {
            if (string.Equals(scope, scopeName, StringComparison.Ordinal))
            {
                using var stream = typeof(GerrisTextMateGrammars).Assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidOperationException("Missing embedded grammar resource " + resource + ".");
                using var reader = new StreamReader(stream);
                return GrammarReader.ReadGrammarSync(reader);
            }
        }

        return _bundled.GetGrammar(scopeName);
    }

    /// <inheritdoc />
    public IRawTheme GetTheme(string scopeName) => _bundled.GetTheme(scopeName);

    /// <inheritdoc />
    public ICollection<string> GetInjections(string scopeName) => _bundled.GetInjections(scopeName);

    /// <inheritdoc />
    public IRawTheme GetDefaultTheme() => _bundled.GetDefaultTheme();
}
