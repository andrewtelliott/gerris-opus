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
/// </para>
/// <para>
/// Razor: the C# code of every <c>razor_*</c> node except <c>razor_comment</c>, with the leading <c>@</c> removed. An
/// <c>element</c> inside code is markup, not C#, so it is cut out of the C# span; the element is then visited like
/// any other markup, which yields its script and style regions. The Razor grammar leaves <c>script</c> and
/// <c>style</c> contents unparsed (the element has no children), so their extent and attributes are read from the
/// host text of the element.
/// </para>
/// </summary>
public static class EmbeddedRegionFinder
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
            else if (IsRawTextElement(node, source, out var isScript, out var tagEnd))
            {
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

        var cursor = start;
        foreach (var cut in cuts)
        {
            AddPiece(cursor, cut.Start, CSharpGrammar, regions);
            cursor = Math.Max(cursor, cut.End);
        }

        AddPiece(cursor, end, CSharpGrammar, regions);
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
                var nameEnd = node.StartIndex + 1;
                while (nameEnd < node.EndIndex && char.IsLetterOrDigit(source[nameEnd]))
                {
                    nameEnd++;
                }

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

    /// <summary>Adds the content of a raw-text element: from its start tag to the <c>&lt;/script</c> or <c>&lt;/style</c> that closes it.</summary>
    private static void AddRawText(Node element, string source, bool isScript, int tagEnd, List<EmbeddedRegion> regions)
    {
        var nameEnd = element.StartIndex + 1;
        while (nameEnd < tagEnd && char.IsLetterOrDigit(source[nameEnd]))
        {
            nameEnd++;
        }

        var attributes = source.AsSpan(nameEnd, tagEnd - 1 - nameEnd);
        var grammar = isScript ? ScriptGrammar(attributes) : StyleGrammar(attributes);
        if (grammar is null)
        {
            return;
        }

        var content = source.AsSpan(tagEnd, element.EndIndex - tagEnd);
        var close = content.IndexOf(isScript ? "</script" : "</style", StringComparison.OrdinalIgnoreCase);
        var end = close < 0 ? element.EndIndex : tagEnd + close;
        AddPiece(tagEnd, end, grammar, regions);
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
