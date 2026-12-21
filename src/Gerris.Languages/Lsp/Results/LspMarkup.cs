using System.Text;
using System.Text.Json;

namespace Gerris.Languages.Lsp.Results;

/// <summary>The kind of one markup segment in a hover or documentation value.</summary>
internal enum MarkupKind
{
    /// <summary>Plain text. In markdown output it is escaped; it is never reinterpreted as markdown.</summary>
    PlainText,

    /// <summary>Markdown text (LSP 3.17 <c>MarkupKind.markdown</c>, or a bare MarkedString).</summary>
    Markdown,

    /// <summary>A code block for a MarkedString <c>{language, value}</c>. Its text is not escaped.</summary>
    Code,
}

/// <summary>One piece of a hover or documentation value before rendering. <see cref="Language"/> is used for code.</summary>
internal readonly record struct MarkupSegment(MarkupKind Kind, string Text, string Language);

/// <summary>
/// A rendered hover or documentation value. <see cref="IsMarkdown"/> is true when any segment is markdown or code.
/// <see cref="Truncated"/> is true when the output was cut at <see cref="LspLimits.MarkupChars"/>.
/// </summary>
internal sealed record LspMarkup(string Text, bool IsMarkdown, bool Truncated)
{
    /// <summary>
    /// Renders segments in order, separated by a blank line. In markdown output, plain and markdown text has
    /// <c>&lt;</c> and <c>&gt;</c> escaped so raw HTML is shown rather than interpreted. Output is cut at
    /// <see cref="LspLimits.MarkupChars"/> without splitting a surrogate pair.
    /// </summary>
    public static LspMarkup Render(IReadOnlyList<MarkupSegment> segments)
    {
        bool markdown = false;
        foreach (var segment in segments)
        {
            markdown |= segment.Kind != MarkupKind.PlainText;
        }

        var builder = new StringBuilder();
        bool truncated = false;
        for (int i = 0; i < segments.Count && !truncated; i++)
        {
            if (i > 0)
            {
                truncated = !Append(builder, "\n\n", escape: false);
            }

            if (truncated)
            {
                break;
            }

            var segment = segments[i];
            truncated = segment.Kind == MarkupKind.Code
                ? !AppendCode(builder, segment)
                : !Append(builder, segment.Text, escape: markdown);
        }

        return new LspMarkup(builder.ToString(), markdown, truncated);
    }

    /// <summary>
    /// Reads documentation (LSP 3.17 <c>string | MarkupContent</c>). A bare string is plain text. MarkupContent kind
    /// <c>plaintext</c> is plain text and <c>markdown</c> is markdown.
    /// </summary>
    public static bool TryDocumentation(JsonElement element, out MarkupSegment segment)
    {
        if (LspJson.TryString(element, out var text))
        {
            segment = new MarkupSegment(MarkupKind.PlainText, text, string.Empty);
            return true;
        }

        return TryMarkupContent(element, out segment);
    }

    /// <summary>Reads a MarkupContent object: <c>kind</c> is <c>plaintext</c> or <c>markdown</c>, and <c>value</c> is text.</summary>
    public static bool TryMarkupContent(JsonElement element, out MarkupSegment segment)
    {
        segment = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !LspJson.TryRequired(element, "kind", LspJson.TryString, out string kind) ||
            !LspJson.TryRequired(element, "value", LspJson.TryString, out string value))
        {
            return false;
        }

        MarkupKind markupKind;
        if (kind == "plaintext")
        {
            markupKind = MarkupKind.PlainText;
        }
        else if (kind == "markdown")
        {
            markupKind = MarkupKind.Markdown;
        }
        else
        {
            return false;
        }

        segment = new MarkupSegment(markupKind, value, string.Empty);
        return true;
    }

    /// <summary>
    /// Reads a hover MarkedString (LSP 3.17 <c>MarkedString | MarkupContent</c>). A bare string is markdown. An object
    /// with <c>language</c> and <c>value</c> is a code block. Any other object is MarkupContent.
    /// </summary>
    public static bool TryMarkedString(JsonElement element, out MarkupSegment segment)
    {
        if (LspJson.TryString(element, out var text))
        {
            segment = new MarkupSegment(MarkupKind.Markdown, text, string.Empty);
            return true;
        }

        segment = default;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!LspJson.TryGet(element, "language", out _))
        {
            return TryMarkupContent(element, out segment);
        }

        if (!LspJson.TryRequired(element, "language", LspJson.TryString, out string language) ||
            !LspJson.TryRequired(element, "value", LspJson.TryString, out string value))
        {
            return false;
        }

        segment = new MarkupSegment(MarkupKind.Code, value, language);
        return true;
    }

    private static bool Append(StringBuilder builder, string text, bool escape)
    {
        string value = escape ? Escape(text) : text;
        int room = LspLimits.MarkupChars - builder.Length;
        if (value.Length <= room)
        {
            builder.Append(value);
            return true;
        }

        int cut = room;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        builder.Append(value, 0, cut);
        return false;
    }

    private static bool AppendCode(StringBuilder builder, MarkupSegment segment)
    {
        // The fence must be longer than any backtick run in the code, so the code cannot close it.
        int longest = 0;
        int run = 0;
        foreach (char c in segment.Text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        string fence = new string('`', Math.Max(3, longest + 1));
        string language = new string(segment.Language.Where(c => c is not ('\r' or '\n' or '`')).ToArray());
        return Append(builder, fence + language + "\n", escape: false) &&
               Append(builder, segment.Text, escape: false) &&
               Append(builder, "\n" + fence, escape: false);
    }

    private static string Escape(string text) =>
        text.Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
