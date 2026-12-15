namespace Gerris.Languages.Highlighting;

/// <summary>
/// What a highlighted piece of text is, independent of the engine that found it (Tree-sitter queries, TextMate
/// grammars) and of any color: the syntax palette maps each category to a color per theme. Text no span covers is
/// <see cref="Plain"/>.
/// </summary>
public enum HighlightCategory
{
    /// <summary>Uncolored text; the default.</summary>
    Plain = 0,
    Comment,
    Keyword,
    String,

    /// <summary>An escape sequence inside a string or regular expression.</summary>
    Escape,
    Number,

    /// <summary>Named and built-in constants (<c>true</c>, <c>null</c>, enum members).</summary>
    Constant,

    /// <summary>Types, classes and namespaces.</summary>
    Type,
    Function,
    Variable,

    /// <summary>Members and keys: object properties, CSS property names.</summary>
    Property,
    Operator,
    Punctuation,

    /// <summary>Markup element names (HTML/XML tags; YAML keys by TextMate convention).</summary>
    Tag,

    /// <summary>Markup attribute names.</summary>
    Attribute,

    /// <summary>Headings and section titles (Markdown headings, INI sections).</summary>
    Heading,
    Emphasis,
    Strong,
    Link,
}
