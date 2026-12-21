using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>Markup rendering escapes markdown text outside code, and escapes plain text in full.</summary>
[TestClass]
public sealed class LspMarkupTests
{
    [TestMethod]
    public void Render_MarkdownProseWithAngleBrackets_EscapesThem()
    {
        Assert.AreEqual("List&lt;int&gt; x", Markdown("List<int> x"));
    }

    [TestMethod]
    public void Render_InlineCodeSpan_IsKeptRaw()
    {
        Assert.AreEqual("use `List<int>` now", Markdown("use `List<int>` now"));
    }

    [TestMethod]
    public void Render_DoubleBacktickSpanContainingSingleBacktick_IsKeptRaw()
    {
        Assert.AreEqual("a ``x`y<z`` b", Markdown("a ``x`y<z`` b"));
    }

    [TestMethod]
    public void Render_UnmatchedBacktick_IsLiteralAndTextIsEscaped()
    {
        Assert.AreEqual("a `&lt;b", Markdown("a `<b"));
    }

    [TestMethod]
    public void Render_BacktickFence_IsKeptRaw()
    {
        const string text = "```csharp\nList<int> x\n```";

        Assert.AreEqual(text, Markdown(text));
    }

    [TestMethod]
    public void Render_TildeFence_IsKeptRaw()
    {
        const string text = "~~~\n<b>\n~~~";

        Assert.AreEqual(text, Markdown(text));
    }

    [TestMethod]
    public void Render_LongerFence_IsNotClosedByShorterRun()
    {
        Assert.AreEqual("````\n```\n<a>\n````\n&lt;b&gt;", Markdown("````\n```\n<a>\n````\n<b>"));
    }

    [TestMethod]
    public void Render_UnclosedFence_RunsToEndUnescaped()
    {
        const string text = "```\n<a>\nmore <b>";

        Assert.AreEqual(text, Markdown(text));
    }

    [TestMethod]
    public void Render_FenceClosedByOtherCharacter_IsNotClosed()
    {
        Assert.AreEqual("```\n<a>\n~~~\n<b>\n```\n&lt;c&gt;", Markdown("```\n<a>\n~~~\n<b>\n```\n<c>"));
    }

    [TestMethod]
    public void Render_FenceCloserWithInfoString_IsNotClosed()
    {
        Assert.AreEqual("```\n<a>\n```js\n<b>\n```\n&lt;c&gt;", Markdown("```\n<a>\n```js\n<b>\n```\n<c>"));
    }

    [TestMethod]
    public void Render_BacktickInInfoString_IsNotAFence()
    {
        Assert.AreEqual("``` a`b\n&lt;x&gt;", Markdown("``` a`b\n<x>"));
    }

    [TestMethod]
    public void Render_EscapedBacktick_DoesNotOpenCode()
    {
        Assert.AreEqual(@"a \`&lt;b&gt;` c", Markdown(@"a \`<b>` c"));
    }

    [TestMethod]
    public void Render_BackslashBeforeAngleBracket_StaysLiteral()
    {
        Assert.AreEqual(@"a\\&lt;b", Markdown(@"a\<b"));
    }

    [TestMethod]
    public void Render_PlainTextInMarkdownOutput_EscapesPunctuationInFull()
    {
        var segments = new[]
        {
            new MarkupSegment(MarkupKind.PlainText, "1 * <x>`", string.Empty),
            new MarkupSegment(MarkupKind.Markdown, "**b**", string.Empty),
        };

        var markup = LspMarkup.Render(segments);

        Assert.IsTrue(markup.IsMarkdown);
        Assert.AreEqual("1 \\* &lt;x&gt;\\`\n\n**b**", markup.Text);
    }

    [TestMethod]
    public void Render_PlainOnly_IsNotEscaped()
    {
        var markup = LspMarkup.Render([new MarkupSegment(MarkupKind.PlainText, "a <b> * `c`", string.Empty)]);

        Assert.IsFalse(markup.IsMarkdown);
        Assert.AreEqual("a <b> * `c`", markup.Text);
    }

    [TestMethod]
    public void Render_CodeSegment_IsNotEscaped()
    {
        var markup = LspMarkup.Render([new MarkupSegment(MarkupKind.Code, "List<int>", "csharp")]);

        Assert.AreEqual("```csharp\nList<int>\n```", markup.Text);
    }

    private static string Markdown(string text) =>
        LspMarkup.Render([new MarkupSegment(MarkupKind.Markdown, text, string.Empty)]).Text;
}
