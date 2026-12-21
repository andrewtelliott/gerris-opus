using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>G-119: completion results normalize to insert text, edits and snippet flags, with malformed items dropped.</summary>
[TestClass]
public sealed class CompletionResultsTests
{
    [TestMethod]
    public void Normalize_ItemFields_KeepPreselectDeprecatedCommitCharactersTagsAndData()
    {
        var json = ResultTestJson.Parse("""[{"label":"a","preselect":true,"deprecated":true,"commitCharacters":[".",","],"tags":[1],"data":{"id":7}}]""");

        var item = CompletionResults.Normalize(json).Value.Items[0];

        Assert.IsTrue(item.Preselect);
        Assert.IsTrue(item.Deprecated);
        CollectionAssert.AreEqual(new[] { ".", "," }, item.CommitCharacters.ToArray());
        CollectionAssert.AreEqual(new[] { 1 }, item.Tags.ToArray());
        Assert.AreEqual(7, item.Data!.Value.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public void Normalize_OptionalItemFieldsAbsent_DefaultToFalseEmptyAndNullData()
    {
        var json = ResultTestJson.Parse("""[{"label":"a","data":null}]""");

        var item = CompletionResults.Normalize(json).Value.Items[0];

        Assert.IsFalse(item.Preselect);
        Assert.IsFalse(item.Deprecated);
        Assert.AreEqual(0, item.CommitCharacters.Count);
        Assert.AreEqual(0, item.Tags.Count);
        Assert.IsNull(item.Data);
    }

    [TestMethod]
    public void Normalize_CommitCharactersNotArray_DropsItem()
    {
        var json = ResultTestJson.Parse("""[{"label":"bad","commitCharacters":"."},{"label":"ok"}]""");

        var result = CompletionResults.Normalize(json).Value;

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual("ok", result.Items[0].Label);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_CommitCharactersOverLimit_DropsItem()
    {
        string over = string.Join(",", Enumerable.Repeat("\"x\"", LspLimits.CommitCharacters + 1));
        var json = ResultTestJson.Parse($$"""[{"label":"big","commitCharacters":[{{over}}]}]""");

        var result = CompletionResults.Normalize(json).Value;

        Assert.AreEqual(0, result.Items.Count);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_TagWithNonNumber_DropsItem()
    {
        var json = ResultTestJson.Parse("""[{"label":"bad","tags":["x"]}]""");

        var result = CompletionResults.Normalize(json).Value;

        Assert.AreEqual(0, result.Items.Count);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_ArrayForm_IsIncompleteFalseAndInsertsLabel()
    {
        var json = ResultTestJson.Parse("""[{"label":"print"}]""");

        var result = CompletionResults.Normalize(json).Value;

        Assert.IsFalse(result.IsIncomplete);
        Assert.AreEqual("print", result.Items[0].InsertText);
        Assert.IsFalse(result.Items[0].IsSnippet);
    }

    [TestMethod]
    public void Normalize_ListWithIsIncomplete_ReportsIncomplete()
    {
        var json = ResultTestJson.Parse("""{"isIncomplete":true,"items":[{"label":"a"}]}""");

        var result = CompletionResults.Normalize(json).Value;

        Assert.IsTrue(result.IsIncomplete);
    }

    [TestMethod]
    public void Normalize_TextEditPresent_InsertsEditNewText()
    {
        var json = ResultTestJson.Parse("""
            [{"label":"foo","insertText":"ignored",
              "textEdit":{"newText":"foo()","range":{"start":{"line":1,"character":2},"end":{"line":1,"character":5}}}}]
            """);

        var item = CompletionResults.Normalize(json).Value.Items[0];

        Assert.AreEqual("foo()", item.InsertText);
        Assert.AreEqual(new LspRange(new LspPosition(1, 2), new LspPosition(1, 5)), item.TextEdit!.Edit.Range);
    }

    [TestMethod]
    public void Normalize_InsertReplaceEdit_KeepsInsertAndReplaceRanges()
    {
        var json = ResultTestJson.Parse("""
            [{"label":"x","textEdit":{"newText":"x",
              "insert":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}},
              "replace":{"start":{"line":0,"character":0},"end":{"line":0,"character":3}}}}]
            """);

        var edit = CompletionResults.Normalize(json).Value.Items[0].TextEdit!.Edit;

        Assert.AreEqual(new LspRange(new LspPosition(0, 0), new LspPosition(0, 3)), edit.ReplaceRange);
    }

    [TestMethod]
    public void Normalize_ItemDefaultsEditRange_AppliesToItemWithoutTextEdit()
    {
        var json = ResultTestJson.Parse("""
            {"items":[{"label":"bar","textEditText":"bar()"}],
             "itemDefaults":{"editRange":{"start":{"line":2,"character":0},"end":{"line":2,"character":2}},"insertTextFormat":2}}
            """);

        var item = CompletionResults.Normalize(json).Value.Items[0];

        Assert.AreEqual("bar()", item.InsertText);
        Assert.IsTrue(item.IsSnippet);
        Assert.AreEqual(new LspRange(new LspPosition(2, 0), new LspPosition(2, 2)), item.TextEdit!.Edit.Range);
    }

    [TestMethod]
    public void Normalize_SnippetFormat_SetsIsSnippet()
    {
        var json = ResultTestJson.Parse("""[{"label":"for","insertText":"for $1 {}","insertTextFormat":2}]""");

        Assert.IsTrue(CompletionResults.Normalize(json).Value.Items[0].IsSnippet);
    }

    [TestMethod]
    public void Normalize_UnknownInsertTextFormat_DropsItem()
    {
        var json = ResultTestJson.Parse("""[{"label":"ok"},{"label":"bad","insertTextFormat":3}]""");

        var result = CompletionResults.Normalize(json).Value;

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_ItemWithoutLabel_DropsOnlyThatItem()
    {
        var json = ResultTestJson.Parse("""[{"detail":"no label"},{"label":"kept"}]""");

        var result = CompletionResults.Normalize(json).Value;

        Assert.AreEqual("kept", result.Items[0].Label);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_ItemsNotArray_ReturnsProviderFailure()
    {
        var json = ResultTestJson.Parse("""{"items":"nope"}""");

        var result = CompletionResults.Normalize(json);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }

    [TestMethod]
    public void Normalize_Null_ReturnsEmptyList()
    {
        var result = CompletionResults.Normalize(ResultTestJson.Parse("null")).Value;

        Assert.AreEqual(0, result.Items.Count);
    }
}
