using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Features;
using Gerris.Languages.Lsp.Results;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp.Features;

/// <summary>
/// G-120: a completion applies as one version-checked batch (main edit, additional edits, placeholders, caret); a stale
/// list is rejected; snippets convert to plain text with their tabstops.
/// </summary>
[TestClass]
public sealed class CompletionApplicationTests
{
    [TestMethod]
    public void Apply_TextEditRange_ReplacesRangeAndPlacesCaretAtEnd()
    {
        var document = FeatureSession.OpenDocument("pri");
        var item = FeatureSession.Item("""{"label":"print","textEdit":{"newText":"print","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":3}}}}""");

        var applied = CompletionApplication.Apply(document, Outcome(document, 3), item, CompletionInsertMode.Insert);

        Assert.IsTrue(applied.IsSuccess);
        Assert.AreEqual("print", document.Current.Snapshot.GetText());
        Assert.AreEqual(5, applied.Value.CaretOffset);
    }

    [TestMethod]
    [DataRow(0, "ZZXY")]
    [DataRow(1, "ZZ")]
    public void Apply_InsertAndReplaceModes_UseTheirOwnRange(int mode, string expected)
    {
        var document = FeatureSession.OpenDocument("abXY");
        var item = FeatureSession.Item("""{"label":"ZZ","textEdit":{"newText":"ZZ","insert":{"start":{"line":0,"character":0},"end":{"line":0,"character":2}},"replace":{"start":{"line":0,"character":0},"end":{"line":0,"character":4}}}}""");

        Assert.IsTrue(CompletionApplication.Apply(document, Outcome(document, 2), item, (CompletionInsertMode)mode).IsSuccess);

        Assert.AreEqual(expected, document.Current.Snapshot.GetText());
    }

    [TestMethod]
    public void Apply_WithoutTextEdit_ReplacesWordBeforeCaret()
    {
        var document = FeatureSession.OpenDocument("x.foo");
        var item = FeatureSession.Item("""{"label":"fooBar","insertText":"fooBar"}""");

        Assert.IsTrue(CompletionApplication.Apply(document, Outcome(document, 5), item, CompletionInsertMode.Insert).IsSuccess);

        Assert.AreEqual("x.fooBar", document.Current.Snapshot.GetText());
    }

    [TestMethod]
    public void Apply_AdditionalEditBeforeCaret_ShiftsCaretAndPlaceholders()
    {
        var document = FeatureSession.OpenDocument("foo");
        var item = FeatureSession.Item("""
            {"label":"bar","insertText":"bar(${1:x})","insertTextFormat":2,
             "additionalTextEdits":[{"newText":"using X;\n","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}}}]}
            """);

        var applied = CompletionApplication.Apply(document, Outcome(document, 3), item, CompletionInsertMode.Insert).Value;

        Assert.AreEqual("using X;\nbar(x)", document.Current.Snapshot.GetText());
        Assert.AreEqual(15, applied.CaretOffset);
        Assert.AreEqual(TextRange.FromStartLength(13, 1), applied.Placeholders[0]);
    }

    [TestMethod]
    public void Apply_CompletionWithAdditionalEdit_IsOneUndoStep()
    {
        var document = FeatureSession.OpenDocument("foo");
        var item = FeatureSession.Item("""
            {"label":"bar","insertText":"bar",
             "additionalTextEdits":[{"newText":"using X;\n","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}}}]}
            """);
        CompletionApplication.Apply(document, Outcome(document, 3), item, CompletionInsertMode.Insert);

        document.Undo();

        Assert.AreEqual("foo", document.Current.Snapshot.GetText());
        Assert.IsFalse(document.CanUndo);
    }

    [TestMethod]
    public void Apply_DocumentChangedAfterListWasComputed_ReturnsStaleVersionAndLeavesTextAlone()
    {
        var document = FeatureSession.OpenDocument("pri");
        var outcome = Outcome(document, 3);
        document.ApplyEdits(document.Version, [new TextEdit(TextRange.Caret(0), "x")]);
        var item = FeatureSession.Item("""{"label":"print","insertText":"print"}""");

        var result = CompletionApplication.Apply(document, outcome, item, CompletionInsertMode.Insert);

        Assert.AreEqual(ErrorCodes.StaleVersion, result.Error!.Code);
        Assert.AreEqual("xpri", document.Current.Snapshot.GetText());
    }

    [TestMethod]
    public void Plan_MalformedSnippet_ReturnsProviderFailure()
    {
        var document = FeatureSession.OpenDocument("p");
        var item = FeatureSession.Item("""{"label":"p","insertText":"a${1","insertTextFormat":2}""");

        var result = CompletionApplication.Plan(Outcome(document, 1), item, CompletionInsertMode.Insert, "\n");

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }

    [TestMethod]
    public void Apply_ServerLineBreaksInCrlfDocument_ConvertsToCrlfAndShiftsCaretAndPlaceholders()
    {
        var document = FeatureSession.OpenDocument("foo");
        document.Format = new DocumentFormat(TextEncodingKind.Utf8, NewlineKind.CrLf);
        var item = FeatureSession.Item("""
            {"label":"bar","insertText":"a\nb${1:x}","insertTextFormat":2,
             "additionalTextEdits":[{"newText":"using X;\r\n","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}}}]}
            """);

        var applied = CompletionApplication.Apply(document, Outcome(document, 3), item, CompletionInsertMode.Insert).Value;

        Assert.AreEqual("using X;\r\na\r\nbx", document.Current.Snapshot.GetText());
        Assert.AreEqual(TextRange.FromStartLength(14, 1), applied.Placeholders[0]);
        Assert.AreEqual(15, applied.CaretOffset);
    }

    [TestMethod]
    [DataRow("a$0b", "ab", 1, 0)]
    [DataRow("f(${2:b}, ${1:a})$0", "f(b, a)", 7, 5)]
    [DataRow("\\$5 \\}", "$5 }", 4, 0)]
    [DataRow("${1|one,two|}-$1", "one-", 4, 0)]
    public void SnippetText_Parse_YieldsPlainTextCaretAndOrderedTabstops(string input, string text, int caret, int firstStop)
    {
        var parsed = SnippetText.Parse(input).Value;

        Assert.AreEqual(text, parsed.Text);
        Assert.AreEqual(caret, parsed.Caret);
        if (parsed.Placeholders.Count > 0)
        {
            Assert.AreEqual(1, parsed.Placeholders[0].Index);
            Assert.AreEqual(firstStop, parsed.Placeholders[0].Start);
        }
    }

    [TestMethod]
    [DataRow("${1")]
    [DataRow("${1|a,b}")]
    [DataRow("${x:unterminated")]
    public void SnippetText_ParseMalformed_ReturnsProviderFailure(string input)
    {
        Assert.AreEqual(ErrorCodes.ProviderFailure, SnippetText.Parse(input).Error!.Code);
    }

    private static CompletionOutcome Outcome(Document document, int caret)
    {
        var (version, snapshot) = document.Current;
        return new CompletionOutcome(version, snapshot, caret, PositionEncoding.Utf16, new CompletionResult([], false, 0));
    }
}
