using System.Text;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>
/// Text with its selection written inline: <c>|</c> is the caret and <c>^</c> the anchor (omitted when nothing is
/// selected). <c>"a^bc|d"</c> is "abcd" with "bc" selected and the caret behind it.
/// </summary>
internal static class Marked
{
    public static (string Text, TextSelection Selection) Parse(string marked)
    {
        var text = new StringBuilder(marked.Length);
        var caret = -1;
        var anchor = -1;
        foreach (var unit in marked)
        {
            if (unit == '|')
            {
                caret = text.Length;
            }
            else if (unit == '^')
            {
                anchor = text.Length;
            }
            else
            {
                text.Append(unit);
            }
        }

        if (caret < 0)
        {
            throw new ArgumentException($"'{marked}' has no caret marker.", nameof(marked));
        }

        return (text.ToString(), new TextSelection(anchor < 0 ? caret : anchor, caret));
    }

    public static string Format(string text, TextSelection selection)
    {
        var marked = new StringBuilder(text);
        if (selection.IsEmpty)
        {
            return marked.Insert(selection.Caret, '|').ToString();
        }

        // The later marker first, so the earlier offset is still right.
        return selection.Caret > selection.Anchor
            ? marked.Insert(selection.Caret, '|').Insert(selection.Anchor, '^').ToString()
            : marked.Insert(selection.Anchor, '^').Insert(selection.Caret, '|').ToString();
    }

    /// <summary>A snapshot of <paramref name="text"/> stored as one piece.</summary>
    public static TextSnapshot Snapshot(string text) => TextBuffer.FromText(text).Snapshot;

    /// <summary>The same text stored one code unit per piece, so every surrogate pair, CR LF and cluster straddles piece borders.</summary>
    public static TextSnapshot FragmentedSnapshot(string text)
    {
        var buffer = new TextBuffer();
        for (var i = text.Length - 1; i >= 0; i--)
        {
            buffer.Insert(0, text.AsSpan(i, 1));
        }

        return buffer.Snapshot;
    }
}
