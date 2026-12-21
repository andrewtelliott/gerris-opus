using System.Text.RegularExpressions;
using Gerris.Core.Text;
using TreeSitter;

namespace Gerris.Languages.Syntax.Injection;

/// <summary>A span of a host document that another grammar parses, e.g. the body of a <c>&lt;script&gt;</c> element.</summary>
/// <param name="Grammar">The grammar for the span: <c>javascript</c>, <c>json</c>, <c>typescript</c>, <c>tsx</c>, <c>css</c> or <c>c-sharp</c>.</param>
/// <param name="Range">UTF-16 offsets into the host document; the span's text is the host text over this range.</param>
public readonly record struct EmbeddedRegion(string Grammar, TextRange Range);

/// <summary>
/// Finds the embedded regions of an HTML or Razor syntax tree. The result is a partition of parts of the document:
/// sorted by start, pairwise disjoint, non-empty and inside the document.
/// <para>
/// HTML: the raw-text content of <c>script_element</c> and <c>style_element</c> nodes, routed by their attributes
/// (see <see cref="ScriptGrammar"/>). A script or style of another type, or an unknown <c>lang</c>, gets no region.
/// Tag names end at whitespace, <c>/</c> or <c>&gt;</c>, so <c>&lt;script-x&gt;</c> is an ordinary element.
/// </para>
/// <para>
/// Razor: the C# of every <c>razor_*</c> node except <c>razor_comment</c>, with the leading <c>@</c> removed. Markup
/// (<c>element</c>, <c>script_element</c>, <c>style_element</c>) inside code is cut out of the C# span and visited as
/// markup. The Razor grammar leaves <c>script</c> and <c>style</c> contents unparsed (the element has no children), so
/// their extent and attributes are read from the host text of the element.
/// </para>
/// <para>
/// Razor blocks the grammar does not parse as code: <c>@code { }</c> and <c>@functions { }</c> give the C# inside their
/// braces (found by a scanner that skips C# strings, chars and comments; an unclosed block runs to the end of the
/// document). Directive lines (<c>@page</c>, <c>@using</c>, <c>@inherits</c>, <c>@inject</c>, <c>@model</c>,
/// <c>@layout</c>, <c>@attribute</c>, ...) give no region. Grammar regions inside those spans are clipped out.
/// </para>
/// </summary>
public static partial class EmbeddedRegionFinder
{
    private const string RazorGrammar = "razor";
    private const string CSharpGrammar = "c-sharp";

    /// <summary>The regions of <paramref name="tree"/>. The caller keeps ownership of the tree.</summary>
    /// <exception cref="ObjectDisposedException">The tree was disposed.</exception>
    public static IReadOnlyList<EmbeddedRegion> Find(SyntaxTree tree)
    {
        var source = tree.Text;
        var razor = tree.GrammarId == RazorGrammar;
        var regions = new List<EmbeddedRegion>();
        var claimed = new List<TextRange>();
        var cuts = new List<TextRange>();
        var pending = new Stack<Node>();
        pending.Push(tree.Root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (razor && IsRazorCode(node.Type))
            {
                CollectMarkupCuts(node, pending, cuts);
                AddCSharpPieces(node, source, cuts, regions);
            }
            else if (razor && node.Type == "razor_comment")
            {
                claimed.Add(TextRange.FromBounds(node.StartIndex, node.EndIndex));
            }
            else if (IsRawTextElement(node, source, out var isScript, out var tagEnd))
            {
                claimed.Add(TextRange.FromBounds(node.StartIndex, node.EndIndex));
                AddRawText(node, source, isScript, tagEnd, regions);
            }
            else
            {
                foreach (var child in node.Children)
                {
                    pending.Push(child);
                }
            }
        }

        if (razor)
        {
            ApplyRazorBlocksAndDirectives(source, claimed, regions);
        }

        regions.Sort(static (a, b) => a.Range.Start.CompareTo(b.Range.Start));
        return regions;
    }

    /// <summary>
    /// The grammar for the content of a <c>script</c> with these attributes (<c>attributes</c> is the text between the
    /// tag name and <c>&gt;</c>). A <c>type</c> decides when present: empty, module and JavaScript media types are
    /// JavaScript, JSON media types are JSON, any other type is none. Without <c>type</c>, <c>lang</c> picks
    /// TypeScript, TSX or JavaScript, and an unknown <c>lang</c> is none.
    /// </summary>
    public static string? ScriptGrammar(ReadOnlySpan<char> attributes)
    {
        var type = Attribute(attributes, "type");
        if (type is not null)
        {
            return type.Trim().ToLowerInvariant() switch
            {
                "" or "module" or "text/javascript" or "application/javascript" or "text/ecmascript" or "application/ecmascript" => "javascript",
                "application/json" or "application/ld+json" or "importmap" or "speculationrules" => "json",
                _ => null,
            };
        }

        var lang = Attribute(attributes, "lang");
        if (lang is null)
        {
            return "javascript";
        }

        return lang.Trim().ToLowerInvariant() switch
        {
            "ts" or "typescript" => "typescript",
            "tsx" => "tsx",
            "js" or "jsx" or "javascript" => "javascript",
            _ => null,
        };
    }

    /// <summary>The grammar for the content of a <c>style</c>: CSS when <c>type</c> (or <c>lang</c>) is absent or CSS, otherwise none.</summary>
    public static string? StyleGrammar(ReadOnlySpan<char> attributes)
    {
        var kind = (Attribute(attributes, "type") ?? Attribute(attributes, "lang"))?.Trim().ToLowerInvariant();
        return kind is null or "" or "text/css" or "css" ? "css" : null;
    }

    [GeneratedRegex(@"@(?:code|functions)\s*\{")]
    private static partial Regex CodeBlockStart();

    [GeneratedRegex(@"^[ \t]*@(?:page|using|inherits|inject|model|layout|attribute|namespace|implements|typeparam|rendermode)(?>[ \t]+)(?!\()[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex DirectiveLine();

    private static bool IsRazorCode(string type) => type.StartsWith("razor_", StringComparison.Ordinal) && type != "razor_comment";

    private static bool IsMarkup(string type) => type is "element" or "script_element" or "style_element";

    /// <summary>
    /// Collects the top-most markup nodes below a Razor code node. Each is cut out of the C# span and pushed for a
    /// visit of its own; the walk does not descend into it here.
    /// </summary>
    private static void CollectMarkupCuts(Node code, Stack<Node> pending, List<TextRange> cuts)
    {
        cuts.Clear();
        var inner = new Stack<Node>();
        foreach (var child in code.Children)
        {
            inner.Push(child);
        }

        while (inner.Count > 0)
        {
            var node = inner.Pop();
            if (IsMarkup(node.Type))
            {
                cuts.Add(TextRange.FromBounds(node.StartIndex, node.EndIndex));
                pending.Push(node);
                continue;
            }

            foreach (var child in node.Children)
            {
                inner.Push(child);
            }
        }

        cuts.Sort(static (a, b) => a.Start.CompareTo(b.Start));
    }

    /// <summary>Adds the parts of a Razor code node that are not cut out by markup, without its leading <c>@</c>.</summary>
    private static void AddCSharpPieces(Node code, string source, List<TextRange> cuts, List<EmbeddedRegion> regions)
    {
        var start = code.StartIndex;
        var end = code.EndIndex;
        if (start < end && source[start] == '@')
        {
            start++;
        }

        if (AttributeValue(source, start, end) is { } value)
        {
            start = value.Start;
            end = value.End;
        }

        var cursor = start;
        foreach (var cut in cuts)
        {
            AddPiece(cursor, cut.Start, CSharpGrammar, regions);
            cursor = Math.Max(cursor, cut.End);
        }

        AddPiece(cursor, end, CSharpGrammar, regions);
    }

    /// <summary>
    /// The quoted value of a Razor attribute expression such as <c>onclick="Handler"</c> (the text after <c>@</c> is
    /// <paramref name="start"/> to <paramref name="end"/>): the C# is the text between the quotes. Null when the
    /// expression is not in that form.
    /// </summary>
    private static TextRange? AttributeValue(string source, int start, int end)
    {
        var equals = source.AsSpan(start, end - start).IndexOf('=');
        if (equals <= 0 || end - (start + equals) < 3)
        {
            return null;
        }

        var eq = start + equals;
        for (var i = start; i < eq; i++)
        {
            if (!char.IsLetterOrDigit(source[i]) && source[i] is not ('_' or ':' or '-' or '.'))
            {
                return null;
            }
        }

        if (source[eq + 1] != '"' || source[end - 1] != '"')
        {
            return null;
        }

        return TextRange.FromBounds(eq + 2, end - 1);
    }

    /// <summary>
    /// Adds the C# inside each <c>@code</c>/<c>@functions</c> block and removes the grammar's regions and the directive
    /// lines' text that lie in these blocks and directive lines. Matches inside comments, raw-text elements or a grammar
    /// C# region are not blocks: a Razor string or comment may contain the text.
    /// </summary>
    private static void ApplyRazorBlocksAndDirectives(string source, List<TextRange> claimed, List<EmbeddedRegion> regions)
    {
        var cuts = new List<TextRange>();
        var bodies = new List<TextRange>();
        var consumed = 0;
        foreach (Match match in CodeBlockStart().Matches(source))
        {
            var at = match.Index;
            if (at < consumed || Covers(claimed, at) || Covers(regions, at))
            {
                continue;
            }

            var open = match.Index + match.Length - 1;
            var close = MatchBrace(source, open);
            var block = TextRange.FromBounds(at, Math.Min(close + 1, source.Length));
            cuts.Add(block);
            if (open + 1 < close)
            {
                bodies.Add(TextRange.FromBounds(open + 1, close));
            }

            consumed = block.End;
        }

        foreach (Match match in DirectiveLine().Matches(source))
        {
            if (!Covers(claimed, match.Index))
            {
                cuts.Add(TextRange.FromBounds(match.Index, match.Index + match.Length));
            }
        }

        if (cuts.Count == 0)
        {
            return;
        }

        cuts.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var kept = Subtract(regions, cuts);
        regions.Clear();
        regions.AddRange(kept);
        foreach (var body in bodies)
        {
            regions.Add(new EmbeddedRegion(CSharpGrammar, body));
        }
    }

    /// <summary>The parts of <paramref name="regions"/> outside the sorted <paramref name="cuts"/>; the cuts may overlap.</summary>
    private static List<EmbeddedRegion> Subtract(List<EmbeddedRegion> regions, List<TextRange> cuts)
    {
        var result = new List<EmbeddedRegion>(regions.Count);
        foreach (var region in regions)
        {
            var start = region.Range.Start;
            foreach (var cut in cuts)
            {
                if (cut.End <= start || cut.Start >= region.Range.End)
                {
                    continue;
                }

                if (cut.Start > start)
                {
                    result.Add(new EmbeddedRegion(region.Grammar, TextRange.FromBounds(start, cut.Start)));
                }

                start = Math.Max(start, cut.End);
            }

            if (start < region.Range.End)
            {
                result.Add(new EmbeddedRegion(region.Grammar, TextRange.FromBounds(start, region.Range.End)));
            }
        }

        return result;
    }

    private static bool Covers(List<TextRange> ranges, int offset)
    {
        foreach (var range in ranges)
        {
            if (range.Contains(offset))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Covers(List<EmbeddedRegion> regions, int offset)
    {
        foreach (var region in regions)
        {
            if (region.Range.Contains(offset))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The index of the '}' that closes the '{' at <paramref name="open"/>, skipping C# strings, chars and comments.
    /// Returns the source length when the block is unclosed.
    /// </summary>
    private static int MatchBrace(string source, int open)
    {
        var depth = 0;
        var i = open;
        while (i < source.Length)
        {
            switch (source[i])
            {
                case '{':
                    depth++;
                    i++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    i++;
                    break;
                case '"':
                    i = SkipString(source, i);
                    break;
                case '\'':
                    i = SkipChar(source, i);
                    break;
                case '/' when i + 1 < source.Length && source[i + 1] == '/':
                    {
                        var newline = source.IndexOf('\n', i);
                        if (newline < 0)
                        {
                            return source.Length;
                        }

                        i = newline;
                        break;
                    }
                case '/' when i + 1 < source.Length && source[i + 1] == '*':
                    {
                        var close = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        if (close < 0)
                        {
                            return source.Length;
                        }

                        i = close + 2;
                        break;
                    }
                default:
                    i++;
                    break;
            }
        }

        return source.Length;
    }

    /// <summary>
    /// The index after the string literal whose opening '"' is at <paramref name="start"/>. A '@' prefix makes it
    /// verbatim (<c>""</c> escapes a quote), a '$' prefix interpolated (its <c>{ }</c> holes are C# code), and three
    /// quotes a raw literal. Holes in raw literals are not scanned.
    /// </summary>
    private static int SkipString(string source, int start)
    {
        var verbatim = false;
        var interpolated = false;
        for (var p = start - 1; p >= 0 && p >= start - 2 && source[p] is ('@' or '$'); p--)
        {
            verbatim |= source[p] == '@';
            interpolated |= source[p] == '$';
        }

        if (start + 2 < source.Length && source[start + 1] == '"' && source[start + 2] == '"')
        {
            return SkipRaw(source, start);
        }

        var i = start + 1;
        while (i < source.Length)
        {
            var c = source[i];
            if (c == '\\' && !verbatim)
            {
                i += 2;
                continue;
            }

            if (c == '"')
            {
                if (verbatim && i + 1 < source.Length && source[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            if (interpolated && c == '{')
            {
                if (i + 1 < source.Length && source[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                i = MatchBrace(source, i) + 1;
                continue;
            }

            i++;
        }

        return source.Length;
    }

    /// <summary>The index after the raw string literal (<c>"""…"""</c>) whose first quote is at <paramref name="start"/>.</summary>
    private static int SkipRaw(string source, int start)
    {
        var quotes = 0;
        while (start + quotes < source.Length && source[start + quotes] == '"')
        {
            quotes++;
        }

        var close = source.IndexOf(new string('"', quotes), start + quotes, StringComparison.Ordinal);
        return close < 0 ? source.Length : close + quotes;
    }

    /// <summary>The index after the char literal whose opening quote is at <paramref name="start"/>; stops at a newline when unclosed.</summary>
    private static int SkipChar(string source, int start)
    {
        var i = start + 1;
        while (i < source.Length && source[i] != '\'' && source[i] != '\n')
        {
            i += source[i] == '\\' ? 2 : 1;
        }

        return i < source.Length && source[i] == '\'' ? i + 1 : i;
    }

    /// <summary>
    /// True for a <c>script_element</c>, <c>style_element</c>, or an <c>element</c> whose tag is <c>script</c> or
    /// <c>style</c>, which only Razor produces. <paramref name="tagEnd"/> is the offset after its start tag's <c>&gt;</c>.
    /// </summary>
    private static bool IsRawTextElement(Node node, string source, out bool isScript, out int tagEnd)
    {
        isScript = false;
        tagEnd = -1;
        switch (node.Type)
        {
            case "script_element":
                isScript = true;
                break;
            case "style_element":
                break;
            case "element":
                var nameEnd = TagNameEnd(source, node.StartIndex + 1, node.EndIndex);
                var name = source.AsSpan(node.StartIndex + 1, nameEnd - node.StartIndex - 1);
                if (name.Equals("script", StringComparison.OrdinalIgnoreCase))
                {
                    isScript = true;
                }
                else if (!name.Equals("style", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                break;
            default:
                return false;
        }

        tagEnd = StartTagEnd(source, node.StartIndex, node.EndIndex);
        return tagEnd >= 0;
    }

    /// <summary>Adds the content of a raw-text element: from its start tag to the closing <c>&lt;/script</c> or <c>&lt;/style</c>.</summary>
    private static void AddRawText(Node element, string source, bool isScript, int tagEnd, List<EmbeddedRegion> regions)
    {
        var nameEnd = TagNameEnd(source, element.StartIndex + 1, tagEnd);
        var attributes = source.AsSpan(nameEnd, tagEnd - 1 - nameEnd);
        var grammar = isScript ? ScriptGrammar(attributes) : StyleGrammar(attributes);
        if (grammar is null)
        {
            return;
        }

        var end = ClosingTag(source, tagEnd, element.EndIndex, isScript ? "</script" : "</style");
        AddPiece(tagEnd, end, grammar, regions);
    }

    /// <summary>
    /// The offset of the first <paramref name="tag"/> (<c>&lt;/script</c>) in <c>[from, end)</c> that is followed by
    /// whitespace, <c>/</c>, <c>&gt;</c> or the end; <paramref name="end"/> when there is none.
    /// </summary>
    private static int ClosingTag(string source, int from, int end, string tag)
    {
        var i = from;
        while (true)
        {
            var at = source.IndexOf(tag, i, end - i, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return end;
            }

            var after = at + tag.Length;
            if (after >= end || source[after] is '>' or '/' || char.IsWhiteSpace(source[after]))
            {
                return at;
            }

            i = at + 1;
        }
    }

    /// <summary>The end of the tag name that starts at <paramref name="start"/>: the first whitespace, <c>/</c> or <c>&gt;</c> before <paramref name="end"/>.</summary>
    private static int TagNameEnd(string source, int start, int end)
    {
        var i = start;
        while (i < end && !char.IsWhiteSpace(source[i]) && source[i] is not ('/' or '>'))
        {
            i++;
        }

        return i;
    }

    private static void AddPiece(int start, int end, string grammar, List<EmbeddedRegion> regions)
    {
        if (start < end)
        {
            regions.Add(new EmbeddedRegion(grammar, TextRange.FromBounds(start, end)));
        }
    }

    /// <summary>The offset after the <c>&gt;</c> that ends the start tag at <paramref name="start"/>, skipping quoted values; -1 if there is none.</summary>
    private static int StartTagEnd(string source, int start, int end)
    {
        char quote = '\0';
        for (var i = start; i < end; i++)
        {
            var c = source[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return i + 1;
            }
        }

        return -1;
    }

    /// <summary>The value of attribute <paramref name="name"/> in a tag's attribute text (case-insensitive name); "" when it has no value, null when absent.</summary>
    private static string? Attribute(ReadOnlySpan<char> attributes, string name)
    {
        var i = 0;
        while (i < attributes.Length)
        {
            while (i < attributes.Length && (char.IsWhiteSpace(attributes[i]) || attributes[i] == '/'))
            {
                i++;
            }

            var nameStart = i;
            while (i < attributes.Length && !char.IsWhiteSpace(attributes[i]) && attributes[i] is not ('=' or '/'))
            {
                i++;
            }

            var attributeName = attributes[nameStart..i];
            while (i < attributes.Length && char.IsWhiteSpace(attributes[i]))
            {
                i++;
            }

            string? value = null;
            if (i < attributes.Length && attributes[i] == '=')
            {
                i++;
                while (i < attributes.Length && char.IsWhiteSpace(attributes[i]))
                {
                    i++;
                }

                if (i < attributes.Length && attributes[i] is '"' or '\'')
                {
                    var quote = attributes[i];
                    var valueStart = ++i;
                    var close = attributes[valueStart..].IndexOf(quote);
                    var valueEnd = close < 0 ? attributes.Length : valueStart + close;
                    value = attributes[valueStart..valueEnd].ToString();
                    i = close < 0 ? attributes.Length : valueEnd + 1;
                }
                else
                {
                    var valueStart = i;
                    while (i < attributes.Length && !char.IsWhiteSpace(attributes[i]))
                    {
                        i++;
                    }

                    value = attributes[valueStart..i].ToString();
                }
            }

            if (attributeName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value ?? "";
            }
        }

        return null;
    }
}
