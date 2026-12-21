using System.Text;
using System.Text.Json;

namespace Gerris.Languages.Lsp.Results;

/// <summary>The kind of one markup segment in a hover or documentation value.</summary>
internal enum MarkupKind
{
    /// <summary>Plain text. In markdown output it is escaped in full; it is never reinterpreted as markdown.</summary>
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
    /// Renders segments in order, separated by a blank line. In markdown output, plain text is escaped in full, and
    /// markdown text is escaped outside its code: a fenced block (CommonMark 3.17 fence rules) and an inline code span
    /// are copied unchanged, and <c>&lt;</c> and <c>&gt;</c> elsewhere are escaped so raw HTML is shown rather than
    /// interpreted. A plain-only value is not escaped. Output is cut at <see cref="LspLimits.MarkupChars"/> without
    /// splitting a surrogate pair.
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
                truncated = !Append(builder, "\n\n");
            }

            if (truncated)
            {
                break;
            }

            var segment = segments[i];
            truncated = segment.Kind == MarkupKind.Code
                ? !AppendCode(builder, segment)
                : !Append(builder, Prepare(segment, markdown));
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

    private static string Prepare(MarkupSegment segment, bool markdown) => segment.Kind switch
    {
        MarkupKind.PlainText => markdown ? EscapePlain(segment.Text) : segment.Text,
        _ => EscapeMarkdown(segment.Text),
    };

    private static bool Append(StringBuilder builder, string value)
    {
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
        return Append(builder, fence + language + "\n") &&
               Append(builder, segment.Text) &&
               Append(builder, "\n" + fence);
    }

    /// <summary>Escapes every ASCII punctuation character so plain text is shown literally in markdown.</summary>
    private static string EscapePlain(string text)
    {
        var builder = new StringBuilder(text.Length + 8);
        foreach (char c in text)
        {
            if (c == '<')
            {
                builder.Append("&lt;");
            }
            else if (c == '>')
            {
                builder.Append("&gt;");
            }
            else
            {
                if (IsAsciiPunctuation(c))
                {
                    builder.Append('\\');
                }

                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Escapes markdown text line by line. Fenced code blocks are copied unchanged, from the opening fence through its
    /// closing fence, or to the end of the text when unclosed. Inline code spans stay within one line, and are copied
    /// unchanged. Outside code, <c>&lt;</c> and <c>&gt;</c> become entities, and a backslash before them is kept literal.
    /// </summary>
    private static string EscapeMarkdown(string text)
    {
        var builder = new StringBuilder(text.Length + 16);
        char fenceChar = '\0';
        int fenceLength = 0;
        string[] lines = text.Split('\n');
        for (int n = 0; n < lines.Length; n++)
        {
            if (n > 0)
            {
                builder.Append('\n');
            }

            string raw = lines[n];
            string bare = raw.TrimEnd('\r');
            if (fenceLength > 0)
            {
                builder.Append(raw);
                if (IsClosingFence(bare, fenceChar, fenceLength))
                {
                    fenceLength = 0;
                }
            }
            else if (TryOpeningFence(bare, out char openChar, out int openLength))
            {
                fenceChar = openChar;
                fenceLength = openLength;
                builder.Append(raw);
            }
            else
            {
                AppendInline(builder, bare);
                builder.Append(raw, bare.Length, raw.Length - bare.Length);
            }
        }

        return builder.ToString();
    }

    private static void AppendInline(StringBuilder builder, string line)
    {
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length)
            {
                char next = line[i + 1];
                if (next == '`')
                {
                    builder.Append("\\`");
                    i += 2;
                }
                else if (next is '<' or '>')
                {
                    // Keep the backslash literal: "\\" renders as one backslash, and the bracket is escaped next.
                    builder.Append("\\\\");
                    i++;
                }
                else
                {
                    builder.Append(c);
                    i++;
                }
            }
            else if (c == '`')
            {
                int run = RunLength(line, i, '`');
                int close = FindRun(line, i + run, '`', run);
                if (close >= 0)
                {
                    builder.Append(line, i, close + run - i);
                    i = close + run;
                }
                else
                {
                    builder.Append(line, i, run);
                    i += run;
                }
            }
            else if (c is '<' or '>')
            {
                builder.Append(c == '<' ? "&lt;" : "&gt;");
                i++;
            }
            else
            {
                builder.Append(c);
                i++;
            }
        }
    }

    /// <summary>Opening fence: at most 3 spaces, then 3 or more backticks or tildes; a backtick info string has no backtick.</summary>
    private static bool TryOpeningFence(string line, out char fenceChar, out int fenceLength)
    {
        fenceChar = '\0';
        fenceLength = 0;
        if (!TryFence(line, out char c, out int length, out int info))
        {
            return false;
        }

        if (c == '`' && line.AsSpan(info).Contains('`'))
        {
            return false;
        }

        fenceChar = c;
        fenceLength = length;
        return true;
    }

    /// <summary>Closing fence: same character, at least the opener's length, and nothing after it but spaces or tabs.</summary>
    private static bool IsClosingFence(string line, char fenceChar, int openLength) =>
        TryFence(line, out char c, out int length, out int info) &&
        c == fenceChar &&
        length >= openLength &&
        line.AsSpan(info).IndexOfAnyExcept(' ', '\t') < 0;

    private static bool TryFence(string line, out char fenceChar, out int length, out int infoStart)
    {
        fenceChar = '\0';
        length = 0;
        infoStart = 0;
        int i = 0;
        while (i < line.Length && line[i] == ' ')
        {
            i++;
        }

        if (i > 3 || i == line.Length || line[i] is not ('`' or '~'))
        {
            return false;
        }

        char c = line[i];
        int start = i;
        while (i < line.Length && line[i] == c)
        {
            i++;
        }

        if (i - start < 3)
        {
            return false;
        }

        fenceChar = c;
        length = i - start;
        infoStart = i;
        return true;
    }

    private static int RunLength(string text, int start, char c)
    {
        int end = start;
        while (end < text.Length && text[end] == c)
        {
            end++;
        }

        return end - start;
    }

    /// <summary>Index of the next run of exactly <paramref name="length"/> <paramref name="c"/> characters, or -1.</summary>
    private static int FindRun(string text, int start, char c, int length)
    {
        int i = start;
        while (i < text.Length)
        {
            if (text[i] != c)
            {
                i++;
                continue;
            }

            int run = RunLength(text, i, c);
            if (run == length)
            {
                return i;
            }

            i += run;
        }

        return -1;
    }

    private static bool IsAsciiPunctuation(char c) =>
        c is (>= '!' and <= '/') or (>= ':' and <= '@') or (>= '[' and <= '`') or (>= '{' and <= '~');
}
