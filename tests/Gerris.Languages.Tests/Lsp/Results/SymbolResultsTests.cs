using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>G-129: document symbols keep their hierarchy; workspace symbols keep their location.</summary>
[TestClass]
public sealed class SymbolResultsTests
{
    private const string Range = """{"start":{"line":0,"character":0},"end":{"line":3,"character":1}}""";

    [TestMethod]
    public void Normalize_DocumentSymbolWithChildren_KeepsNesting()
    {
        var json = ResultTestJson.Parse($$"""
            [{"name":"Outer","kind":5,"range":{{Range}},"selectionRange":{{Range}},
              "children":[{"name":"Inner","kind":6,"range":{{Range}},"selectionRange":{{Range}}}]}]
            """);

        var node = SymbolResults.Normalize(json).Value!.Symbols[0];

        Assert.AreEqual("Outer", node.Name);
        Assert.AreEqual("Inner", node.Children[0].Name);
        Assert.IsNull(node.Document);
    }

    [TestMethod]
    public void Normalize_SymbolInformationWithRange_KeepsDocumentAndRange()
    {
        var json = ResultTestJson.Parse("""[{"name":"Sym","kind":12,"containerName":"Ns","location":{"uri":"untitled:W","range":""" + Range + "}}]");

        var node = SymbolResults.Normalize(json).Value!.Symbols[0];

        Assert.AreEqual("Ns", node.ContainerName);
        Assert.IsNotNull(node.Document);
        Assert.IsNotNull(node.Range);
        Assert.IsNull(node.SelectionRange);
    }

    [TestMethod]
    public void Normalize_WorkspaceSymbolUriOnly_KeepsDocumentWithNullRange()
    {
        var json = ResultTestJson.Parse("""[{"name":"Sym","kind":12,"location":{"uri":"untitled:W"}}]""");

        var result = SymbolResults.Normalize(json).Value!;

        Assert.AreEqual(0, result.DroppedItems);
        Assert.AreEqual("untitled:W", result.Symbols[0].Document!.Uri.ToString());
        Assert.IsNull(result.Symbols[0].Range);
    }

    [TestMethod]
    public void Normalize_MalformedChildDropsOnlyThatChild()
    {
        var json = ResultTestJson.Parse($$"""
            [{"name":"P","kind":5,"range":{{Range}},"selectionRange":{{Range}},
              "children":[{"name":"bad","kind":6},{"name":"good","kind":6,"range":{{Range}},"selectionRange":{{Range}}}]}]
            """);

        var result = SymbolResults.Normalize(json).Value!;

        Assert.AreEqual(1, result.Symbols[0].Children.Count);
        Assert.AreEqual("good", result.Symbols[0].Children[0].Name);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_ObjectTopLevel_ReturnsProviderFailure()
    {
        var result = SymbolResults.Normalize(ResultTestJson.Parse("""{"name":"x"}"""));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }
}
