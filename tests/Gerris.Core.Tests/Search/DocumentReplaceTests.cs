using System.Text.RegularExpressions;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Search;

/// <summary>G-065: replace through edit batches: one undo step; stale previews rejected.</summary>
[TestClass]
public sealed class DocumentReplaceTests
{
    [TestMethod]
    public void ReplaceAll_ManyMatches_IsOneVersionAndOneUndoStep()
    {
        var document = NewDocument("var a = 1;\nvar b = 2;\nvar c = 3;\n");
        var changes = 0;
        document.Changed += _ => changes++;

        var result = DocumentReplace.ReplaceAll(document, new SearchQuery("var", MatchCase: true), "let");

        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        Assert.AreEqual("let a = 1;\nlet b = 2;\nlet c = 3;\n", document.Snapshot.GetText());
        Assert.AreEqual((2L, 1), (document.Version.Value, changes));
        Assert.IsTrue(document.IsDirty);

        Assert.IsTrue(document.Undo().IsSuccess);
        Assert.AreEqual("var a = 1;\nvar b = 2;\nvar c = 3;\n", document.Snapshot.GetText(), "One undo reverts the whole replace-all.");
        Assert.IsFalse(document.CanUndo);
        Assert.IsFalse(document.IsDirty);
        document.Redo();
        Assert.AreEqual("let a = 1;\nlet b = 2;\nlet c = 3;\n", document.Snapshot.GetText());
    }

    [TestMethod]
    [DataRow("aaa", "a", false, "", DisplayName = "literal back-to-back matches")]
    [DataRow("x\t\t\ty\t\t", @"\t", true, "xy", DisplayName = "regex over runs of tabs")]
    public void ReplaceAll_EmptyReplacementOverBackToBackMatches_IsOneUndoStep(string text, string pattern, bool isRegex, string expected)
    {
        var document = NewDocument(text);

        Assert.IsTrue(DocumentReplace.ReplaceAll(document, new SearchQuery(pattern, MatchCase: true, IsRegex: isRegex), string.Empty).IsSuccess);
        Assert.AreEqual(expected, document.Snapshot.GetText());

        var undone = document.Undo();
        Assert.IsTrue(undone.IsSuccess, undone.Error?.ToString());
        Assert.AreEqual(text, document.Snapshot.GetText(), "One undo restores every deleted match.");
        Assert.IsFalse(document.IsDirty);
        Assert.IsFalse(document.CanUndo);
        Assert.IsTrue(document.Redo().IsSuccess);
        Assert.AreEqual(expected, document.Snapshot.GetText());
        Assert.IsTrue(document.IsDirty);
    }

    [TestMethod]
    public void ReplaceAll_TrimTrailingWhitespaceRegexInCrLfDocument_KeepsLineEndingsAndUndoesInOneStep()
    {
        const string Text = "one  \r\ntwo\t \r\n\r\nthree\r\n";
        var document = NewDocument(Text);

        Assert.IsTrue(DocumentReplace.ReplaceAll(document, new SearchQuery(@"\s+$", IsRegex: true), string.Empty).IsSuccess);

        Assert.AreEqual("one\r\ntwo\r\n\r\nthree\r\n", document.Snapshot.GetText(), "Only spaces and tabs go; every CRLF stays.");
        Assert.IsTrue(document.Undo().IsSuccess);
        Assert.AreEqual(Text, document.Snapshot.GetText());
    }

    [TestMethod]
    public void Apply_PreviewMadeStaleByLaterEdit_IsRejectedAndKeepsTheEdit()
    {
        var document = NewDocument("one two one");
        var preview = DocumentReplace.Preview(document, new SearchQuery("one"), "1").Value;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "zero ")]);

        var result = DocumentReplace.Apply(document, preview);

        Assert.AreEqual(ErrorCodes.StaleVersion, result.Error!.Code);
        Assert.AreEqual("zero one two one", document.Snapshot.GetText());
        Assert.AreEqual(2, document.Version.Value);
    }

    [TestMethod]
    public void Apply_FreshPreview_AppliesExactlyThePreviewedItems()
    {
        var document = NewDocument("key1=10\nkey2=20\n");
        var preview = DocumentReplace.Preview(document, new SearchQuery(@"(\w+)=(\d+)", MatchCase: true, IsRegex: true), "$2=$1").Value;
        Assert.HasCount(2, preview.Preview.Items);

        Assert.IsTrue(DocumentReplace.Apply(document, preview).IsSuccess);

        Assert.AreEqual(Regex.Replace("key1=10\nkey2=20\n", @"(\w+)=(\d+)", "$2=$1"), document.Snapshot.GetText());
    }

    [TestMethod]
    public void ReplaceAll_NoMatches_SucceedsWithoutNewVersion()
    {
        var document = NewDocument("nothing to see");

        Assert.IsTrue(DocumentReplace.ReplaceAll(document, new SearchQuery("xyz"), "abc").IsSuccess);

        Assert.AreEqual(1, document.Version.Value);
        Assert.IsFalse(document.CanUndo);
    }

    [TestMethod]
    public void ReplaceAll_InvalidPattern_ChangesNothing()
    {
        var document = NewDocument("abc");

        Assert.AreEqual(ErrorCodes.InvalidArgument, DocumentReplace.ReplaceAll(document, new SearchQuery("(", IsRegex: true), "x").Error!.Code);
        Assert.AreEqual("abc", document.Snapshot.GetText());
        Assert.AreEqual(0, document.RetainedSnapshots);
    }

    private static Document NewDocument(string text) => new(TextBuffer.FromText(text), DocumentFormat.Default);
}
