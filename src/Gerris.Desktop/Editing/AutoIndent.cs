using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The edit Enter makes: the selection becomes a line break followed by the new line's indentation.
/// <list type="bullet">
/// <item>The new line repeats the leading whitespace of the line the selection starts on (the only rule when the
/// language has no rules or there is no language).</item>
/// <item>One <see cref="IndentationSettings.Unit"/> is added when the text in front of the caret, ignoring trailing
/// blanks, ends with an <see cref="IndentationSettings.IncreaseAfter"/> token.</item>
/// <item>When that happened and the text behind the caret begins with a <see cref="IndentationSettings.DecreaseBefore"/>
/// token (Enter between <c>{</c> and <c>}</c>), that text goes to a line of its own at the original indentation and
/// the caret stands on the indented line between the two.</item>
/// </list>
/// Blanks right behind the caret are not carried to the new line, unless only blanks precede the caret: then they
/// are the rest of the line's leading whitespace and the text behind them keeps its column.
/// </summary>
internal static class AutoIndent
{
    /// <param name="text">The text <paramref name="selection"/> is in.</param>
    /// <param name="selection">What Enter replaces; both ends on valid caret positions.</param>
    /// <param name="newline">The document's line terminator.</param>
    /// <param name="rules">The language's indentation, or null for the leading-whitespace rule alone.</param>
    /// <returns>The edit and where the caret stands once it is applied.</returns>
    public static (TextEdit Edit, int Caret) Newline(TextSnapshot text, TextSelection selection, string newline, IndentationSettings? rules)
    {
        var start = selection.Start;
        var end = selection.End;
        var lineStart = text.GetLineStart(text.GetLineIndex(start));
        var indentEnd = SkipBlanks(text, lineStart, start);
        var restStart = SkipBlanks(text, end, text.Length);

        var indent = text.GetText(lineStart, indentEnd - lineStart);
        var opens = false;
        if (indentEnd == start)
        {
            indent += text.GetText(end, restStart - end);
        }
        else if (rules is not null)
        {
            var codeEnd = start;
            while (IsBlank(text[codeEnd - 1]))
            {
                codeEnd--;
            }

            opens = EndsWithAny(text, lineStart, codeEnd, rules.IncreaseAfter);
        }

        var inner = opens ? indent + rules!.Unit : indent;
        var inserted = opens && StartsWithAny(text, restStart, rules!.DecreaseBefore)
            ? string.Concat(newline, inner, newline, indent)
            : newline + inner;
        return (new TextEdit(TextRange.FromBounds(start, restStart), inserted), start + newline.Length + inner.Length);
    }

    private static bool IsBlank(char unit) => unit is ' ' or '\t';

    /// <summary>The first offset in [<paramref name="from"/>, <paramref name="limit"/>) that holds no space or tab, or <paramref name="limit"/>.</summary>
    private static int SkipBlanks(TextSnapshot text, int from, int limit)
    {
        while (from < limit && IsBlank(text[from]))
        {
            from++;
        }

        return from;
    }

    private static bool EndsWithAny(TextSnapshot text, int lineStart, int end, IReadOnlyList<string> tokens)
    {
        foreach (var token in tokens)
        {
            if (token.Length > 0 && token.Length <= end - lineStart && Matches(text, end - token.Length, token))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StartsWithAny(TextSnapshot text, int start, IReadOnlyList<string> tokens)
    {
        foreach (var token in tokens)
        {
            if (token.Length > 0 && token.Length <= text.Length - start && Matches(text, start, token))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Matches(TextSnapshot text, int offset, string token)
    {
        for (var i = 0; i < token.Length; i++)
        {
            if (text[offset + i] != token[i])
            {
                return false;
            }
        }

        return true;
    }
}
