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

    private readonly RegistryOptions _bundled = new(ThemeName.Light);

    /// <summary>The TextMate scope of a language id: a Gerris-owned grammar first, then the bundled set.</summary>
    public string? ScopeFor(string languageId)
    {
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
