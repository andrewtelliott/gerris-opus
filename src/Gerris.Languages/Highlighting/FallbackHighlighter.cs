using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Providers;
using Gerris.Languages.Syntax;
using TextMateSharp.Grammars;
using TextMateRegistry = TextMateSharp.Registry.Registry;

namespace Gerris.Languages.Highlighting;

/// <summary>Which engine colors a language, best first.</summary>
public enum HighlightEngine
{
    /// <summary>No coloring.</summary>
    Plain = 0,

    /// <summary>Line-by-line TextMate grammar (<see cref="FallbackHighlighter.TokenizeLine"/>).</summary>
    TextMate,

    /// <summary>The language's Tree-sitter grammar loads; its highlight queries color the text.</summary>
    TreeSitter,
}

/// <summary>A colored piece of one line: UTF-16 offsets relative to the line start.</summary>
public readonly record struct HighlightSpan(int Start, int Length, HighlightCategory Category);

/// <summary>
/// The engine chosen for one language. <see cref="Reason"/> is null when nothing was missing; otherwise it says what
/// was (an unknown language, a named Tree-sitter grammar that does not load, a TextMate grammar that does not work)
/// while <see cref="Engine"/> is the best engine that remains.
/// </summary>
public sealed class HighlightSelection
{
    internal HighlightSelection(string languageId, HighlightEngine engine, OperationError? reason, IGrammar? textMate = null)
    {
        LanguageId = languageId;
        Engine = engine;
        Reason = reason;
        TextMate = textMate;
    }

    public string LanguageId { get; }

    public HighlightEngine Engine { get; }

    public OperationError? Reason { get; }

    internal IGrammar? TextMate { get; }
}

/// <summary>
/// What a TextMate grammar carries from the end of one line into the next (an open string, a block comment).
/// Opaque and immutable for callers; keep one per line to resume tokenizing below an edit.
/// </summary>
public sealed class FallbackLineState
{
    internal FallbackLineState(IGrammar owner, IStateStack stack)
    {
        Owner = owner;
        Stack = stack;
    }

    internal IGrammar Owner { get; }

    internal IStateStack Stack { get; }
}

/// <summary>
/// Chooses how a language is colored and colors the languages Tree-sitter does not cover. Order: the definition's
/// Tree-sitter grammar when it loads; else the TextMate grammar bundled for the language id (TextMateSharp.Grammars
/// uses the same VS Code language ids as the shipped definitions, except those in <see cref="TextMateLanguageIds"/>);
/// else plain text. A missing or broken grammar is never an exception: the selection falls back and carries the reason.
/// TextMate data is loaded on first need and kept; a language that never falls back costs nothing. Thread-safe:
/// the TextMate interpreter is not, so all its work runs under one lock.
/// </summary>
public sealed class FallbackHighlighter(GrammarStore grammars, TimeSpan? lineTimeLimit = null)
{
    public const string UnknownLanguage = "unknown_language";
    public const string TextMateUnavailable = "textmate_unavailable";

    /// <summary>Definitions whose TextMate grammar is bundled under another VS Code language id (a scope mapping).</summary>
    private static readonly Dictionary<string, string> TextMateLanguageIds = new(StringComparer.Ordinal)
    {
        ["msbuild"] = "xml",
        ["slnx"] = "xml",
        ["xslt"] = "xsl",
        ["dotenv"] = "ini",
        ["gitignore"] = "ignore",
    };

    /// <summary>Longer lines (minified files) are left uncolored and do not change the line state.</summary>
    public const int MaxLineLength = 20_000;

    private static readonly TimeSpan DefaultLineTimeLimit = TimeSpan.FromMilliseconds(500);

    private readonly TimeSpan _lineTimeLimit = lineTimeLimit ?? DefaultLineTimeLimit;
    private readonly Lock _gate = new();
    private GerrisTextMateGrammars? _bundled;
    private TextMateRegistry? _registry;

    /// <summary>Selects the engine for a language id; an id the registry does not know is plain text with a reason.</summary>
    public HighlightSelection Select(LanguageRegistry languages, string languageId, ProviderWorkspace? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(languages);
        ArgumentNullException.ThrowIfNull(languageId);
        return languages.Find(languageId) is { } language
            ? Select(language, workspace)
            : new HighlightSelection(languageId, HighlightEngine.Plain, new OperationError(
                ErrorCodes.NotFound,
                $"Language '{languageId}' is not registered.",
                new Dictionary<string, string> { ["reason"] = UnknownLanguage, ["language"] = languageId }));
    }

    /// <summary>
    /// Selects the engine for a language. The Tree-sitter grammar is loaded to prove it works and released again
    /// (the parser takes its own lease); a TextMate grammar is proven by tokenizing an empty line.
    /// </summary>
    public HighlightSelection Select(LanguageDefinition language, ProviderWorkspace? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(language);
        OperationError? reason = null;
        if (language.Grammar is { } grammarId)
        {
            var lease = grammars.Acquire(grammarId);
            if (lease.IsSuccess)
            {
                lease.Value.Dispose();
                return new HighlightSelection(language.Id, HighlightEngine.TreeSitter, null);
            }

            reason = lease.Error;
        }

        var grammarFile = DefinitionGrammarFile(language);
        if (grammarFile is not null && language.Origin == DefinitionOrigin.Workspace && workspace?.IsTrusted != true)
        {
            // A grammar a workspace ships is configuration from the workspace: honoured only once the workspace is trusted.
            return new HighlightSelection(language.Id, HighlightEngine.Plain, new OperationError(
                ErrorCodes.PermissionDenied,
                $"The TextMate grammar for '{language.Id}' comes from an untrusted workspace.",
                new Dictionary<string, string> { ["reason"] = ProviderExecutableResolver.WorkspaceUntrusted, ["language"] = language.Id }));
        }

        var textMate = LoadTextMate(TextMateLanguageIds.GetValueOrDefault(language.Id, language.Id), grammarFile, out var failure);
        if (textMate is not null)
        {
            return new HighlightSelection(language.Id, HighlightEngine.TextMate, reason, textMate);
        }

        if (reason is not null && failure is not null)
        {
            reason = reason with { Message = $"{reason.Message} {failure.Message}" };
        }

        return new HighlightSelection(language.Id, HighlightEngine.Plain, reason ?? failure);
    }

    /// <summary>
    /// Colors one line with the selection's TextMate grammar, appending its spans to <paramref name="spans"/> in
    /// order (adjacent pieces of one category are merged; plain text gets no span). Returns the state to pass with
    /// the next line; pass null for the first line of a document.
    /// A selection without a TextMate grammar (plain text, Tree-sitter) adds nothing and returns
    /// <paramref name="state"/>; so does a line over <see cref="MaxLineLength"/> or one the grammar fails on.
    /// </summary>
    /// <param name="selection">From <see cref="Select(LanguageDefinition)"/> of this highlighter.</param>
    /// <param name="line">The line's text without its line break.</param>
    /// <param name="state">The state returned for the previous line; one made by another grammar is ignored.</param>
    /// <param name="spans">Receives the spans; not cleared.</param>
    /// <param name="complete">
    /// False when the line ran out of its time limit (a slow or descheduled thread): it adds no spans and returns null,
    /// which is not the start of a document. Store nothing from it and do not tokenize the next line from it.
    /// </param>
    public FallbackLineState? TokenizeLine(HighlightSelection selection, ReadOnlyMemory<char> line, FallbackLineState? state, List<HighlightSpan> spans, out bool complete)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(spans);
        complete = true;
        if (selection.TextMate is not { } grammar || line.Length > MaxLineLength)
        {
            return state;
        }

        var previous = state is not null && ReferenceEquals(state.Owner, grammar) ? state : null;
        ITokenizeLineResult? result;
        lock (_gate)
        {
            try
            {
                result = grammar.TokenizeLine(new LineText(line), previous?.Stack, _lineTimeLimit);
            }
            catch (Exception)
            {
                // A grammar or regex fault costs this line its colors, never the editor.
                return state;
            }
        }

        if (result is null)
        {
            return state;
        }

        if (result is TextMateSharp.Internal.Grammars.TokenizeLineResult { StoppedEarly: true })
        {
            // Out of time mid-line: a half-colored line and a half-way state would both be wrong for every caller.
            complete = false;
            return null;
        }

        AppendSpans(result.Tokens, line.Length, spans);
        return previous is not null && ReferenceEquals(previous.Stack, result.RuleStack)
            ? previous
            : new FallbackLineState(grammar, result.RuleStack);
    }

    /// <summary>The TextMate grammar a definition ships next to its file (<c>demo.json</c> → <c>demo.tmLanguage.json</c>), or null.</summary>
    private static string? DefinitionGrammarFile(LanguageDefinition language)
    {
        if (language.Source is not { } source || !Path.IsPathRooted(source))
        {
            return null;
        }

        var path = Path.ChangeExtension(source, ".tmLanguage.json");
        return File.Exists(path) ? path : null;
    }

    /// <summary>Null without a failure: no TextMate grammar is bundled for the language.</summary>
    private IGrammar? LoadTextMate(string languageId, string? grammarFile, out OperationError? failure)
    {
        failure = null;
        lock (_gate)
        {
            try
            {
                if (_registry is null)
                {
                    // The theme is required by the interpreter and otherwise unused: categories come from scopes.
                    var bundled = new GerrisTextMateGrammars();
                    _registry = new TextMateRegistry(bundled);
                    _bundled = bundled;
                }

                if (grammarFile is not null)
                {
                    _bundled!.AddUserGrammar(languageId, grammarFile);
                }
                else
                {
                    // Drops a grammar an earlier selection (possibly from a trusted workspace) left for this id.
                    _bundled!.RemoveUserGrammar(languageId);
                }

                var scope = _bundled!.ScopeFor(languageId);
                if (scope is null)
                {
                    return null;
                }

                // Compiles the root rules, so a missing or broken regex library (native) shows here, not per line.
                var grammar = _registry.LoadGrammar(scope);
                if (grammar?.TokenizeLine(new LineText(ReadOnlyMemory<char>.Empty), null, _lineTimeLimit) is not null)
                {
                    return grammar;
                }

                failure = Unusable(languageId, $"grammar '{scope}' has no usable rules");
            }
            catch (Exception exception)
            {
                failure = Unusable(languageId, OperationError.FromException(exception).Message);
            }

            return null;
        }
    }

    private static OperationError Unusable(string languageId, string cause) =>
        new(ErrorCodes.ProviderFailure, $"The TextMate grammar for '{languageId}' cannot be used: {cause}.",
            new Dictionary<string, string> { ["reason"] = TextMateUnavailable, ["language"] = languageId });

    private static void AppendSpans(IToken[] tokens, int lineLength, List<HighlightSpan> spans)
    {
        var first = spans.Count;
        foreach (var token in tokens)
        {
            // The interpreter tokenizes the line plus a line feed, so the last token can end one past the line.
            var start = Math.Max(token.StartIndex, 0);
            var end = Math.Min(token.EndIndex, lineLength);
            if (end <= start)
            {
                continue;
            }

            var category = TextMateScopes.Categorize(token.Scopes);
            if (category == HighlightCategory.Plain)
            {
                continue;
            }

            if (spans.Count > first && spans[^1] is var last && last.Category == category && last.Start + last.Length == start)
            {
                spans[^1] = last with { Length = end - last.Start };
            }
            else
            {
                spans.Add(new HighlightSpan(start, end - start, category));
            }
        }
    }
}

/// <summary>
/// Maps TextMate scope names (<c>string.quoted.double.yaml</c>) to palette categories the way themes resolve them:
/// the innermost scope of a token that has a rule wins, and within one scope the longest matching dotted prefix.
/// </summary>
internal static class TextMateScopes
{
    private static readonly Dictionary<string, HighlightCategory> ByPrefix = new(StringComparer.Ordinal)
    {
        ["comment"] = HighlightCategory.Comment,
        ["punctuation.definition.comment"] = HighlightCategory.Comment,
        ["string"] = HighlightCategory.String,
        ["punctuation.definition.string"] = HighlightCategory.String,
        ["string.other.link"] = HighlightCategory.Link,
        ["constant"] = HighlightCategory.Constant,
        ["constant.numeric"] = HighlightCategory.Number,
        ["constant.character.escape"] = HighlightCategory.Escape,
        ["support.constant"] = HighlightCategory.Constant,
        ["variable.other.constant"] = HighlightCategory.Constant,
        ["keyword"] = HighlightCategory.Keyword,
        ["keyword.operator"] = HighlightCategory.Operator,
        ["keyword.operator.new"] = HighlightCategory.Keyword,
        ["keyword.operator.expression"] = HighlightCategory.Keyword,
        ["keyword.operator.wordlike"] = HighlightCategory.Keyword,
        ["storage"] = HighlightCategory.Keyword,
        ["variable.language"] = HighlightCategory.Keyword,
        ["entity.name.type"] = HighlightCategory.Type,
        ["entity.name.class"] = HighlightCategory.Type,
        ["entity.name.namespace"] = HighlightCategory.Type,
        ["entity.other.inherited-class"] = HighlightCategory.Type,
        ["support.type"] = HighlightCategory.Type,
        ["support.class"] = HighlightCategory.Type,
        ["entity.name.function"] = HighlightCategory.Function,
        ["support.function"] = HighlightCategory.Function,
        ["variable"] = HighlightCategory.Variable,
        ["support.variable"] = HighlightCategory.Variable,
        ["variable.other.property"] = HighlightCategory.Property,
        ["variable.other.member"] = HighlightCategory.Property,
        ["support.type.property-name"] = HighlightCategory.Property,
        ["punctuation"] = HighlightCategory.Punctuation,
        ["entity.name.tag"] = HighlightCategory.Tag,
        ["entity.other.attribute-name"] = HighlightCategory.Attribute,
        ["entity.name.section"] = HighlightCategory.Heading,
        ["markup.heading"] = HighlightCategory.Heading,
        ["punctuation.definition.heading"] = HighlightCategory.Heading,
        ["markup.italic"] = HighlightCategory.Emphasis,
        ["punctuation.definition.italic"] = HighlightCategory.Emphasis,
        ["markup.bold"] = HighlightCategory.Strong,
        ["punctuation.definition.bold"] = HighlightCategory.Strong,
        ["markup.underline.link"] = HighlightCategory.Link,
        ["markup.inline.raw"] = HighlightCategory.String,
        ["punctuation.definition.raw"] = HighlightCategory.String,

        // Embedded code restarts from plain text instead of inheriting the string or markup around it.
        ["meta.embedded"] = HighlightCategory.Plain,
    };

    /// <summary>The category of a token from its scope stack (outermost first, as TextMate reports it).</summary>
    public static HighlightCategory Categorize(List<string> scopes)
    {
        var byPrefix = ByPrefix.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            for (var prefix = scopes[i].AsSpan(); ;)
            {
                if (byPrefix.TryGetValue(prefix, out var category))
                {
                    return category;
                }

                var dot = prefix.LastIndexOf('.');
                if (dot < 0)
                {
                    break;
                }

                prefix = prefix[..dot];
            }
        }

        return HighlightCategory.Plain;
    }
}
