using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Languages.Lsp;
using Gerris.Languages.Tests.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp;

/// <summary>The public result facade the Desktop UI and MCP parse server JSON through.</summary>
[TestClass]
public sealed class LanguageFeaturesTests
{
    [TestMethod]
    public void ParseDiagnostics_RangePastLineEnd_ClampsToItsLine()
    {
        var document = new Document(TextBuffer.FromText("one\ntwo\nthree"), DocumentFormat.Default);
        var json = ResultTestJson.Parse("""{"uri":"file:///main.rs","diagnostics":[{"range":{"start":{"line":0,"character":40},"end":{"line":0,"character":50}},"severity":1,"message":"stale"}]}""");

        var entries = LanguageFeatures.ParseDiagnostics(document, PositionEncoding.Utf16, json).Value;

        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(TextRange.FromBounds(3, 3), entries[0].Range, "both columns clamp to the end of 'one'");
        Assert.AreEqual(0, document.Snapshot.GetLineIndex(entries[0].Range.Start));
    }

    [TestMethod]
    public void ApplyCompletion_AdditionalTextEdits_AppliesOneChangeAndPlacesTheCaretAfterTheEntry()
    {
        var document = new Document(TextBuffer.FromText("fn main() {}\npr"), DocumentFormat.Default);
        var json = ResultTestJson.Parse("""{"items":[{"label":"println","insertText":"println!()","additionalTextEdits":[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}},"newText":"use std::io;\n"}]}]}""");
        var list = LanguageFeatures.ParseCompletion(document, 15, PositionEncoding.Utf16, json).Value;

        var applied = LanguageFeatures.ApplyCompletion(document, list, 0);

        Assert.IsTrue(applied.IsSuccess);
        var text = document.Snapshot.GetText();
        Assert.AreEqual("use std::io;\nfn main() {}\nprintln!()", text);
        Assert.AreEqual(text.Length, applied.Value.CaretOffset);
    }

    [TestMethod]
    public void ParseHover_PlainStringContents_ReturnsItsText()
    {
        var document = new Document(TextBuffer.FromText("one\ntwo"), DocumentFormat.Default);

        var info = LanguageFeatures.ParseHover(document, ResultTestJson.Parse("""{"contents":"two: a word"}""")).Value;

        Assert.IsNotNull(info);
        Assert.AreEqual("two: a word", info.Text);
    }

    [TestMethod]
    public void ParseSignatureHelp_ActiveParameterIndex_ReturnsItsLabelSpan()
    {
        var document = new Document(TextBuffer.FromText("f(a, "), DocumentFormat.Default);
        var json = ResultTestJson.Parse("""{"signatures":[{"label":"f(a, bc)","parameters":[{"label":[2,3]},{"label":[5,7]}]}],"activeSignature":0,"activeParameter":1}""");

        var info = LanguageFeatures.ParseSignatureHelp(document, json).Value;

        Assert.IsNotNull(info);
        Assert.AreEqual("f(a, bc)", info.Label);
        Assert.AreEqual(TextRange.FromBounds(5, 7), info.ActiveParameter);
    }
}
