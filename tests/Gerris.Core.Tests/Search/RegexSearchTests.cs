using System.Diagnostics;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Search;

/// <summary>G-061: regex search reports invalid patterns, bounds pathological ones, honors cancellation.</summary>
[TestClass]
public sealed class RegexSearchTests
{
    [TestMethod]
    public void FindAll_RegexWithClassesAndCase_ReturnsExactRanges()
    {
        var text = TextBuffer.FromText("item1 Item22 ITEM333 items").Snapshot;

        var sensitive = Find(text, new SearchQuery(@"item\d+", MatchCase: true, IsRegex: true));
        var insensitive = Find(text, new SearchQuery(@"item\d+", IsRegex: true));

        Assert.AreEqual("0+5", Ranges(sensitive));
        Assert.AreEqual("0+5,6+6,13+7", Ranges(insensitive));
    }

    [TestMethod]
    public void FindAll_AnchorsAreMultilineAndZeroLengthMatchesAreReported()
    {
        var text = TextBuffer.FromText("alpha\nbeta\ngamma").Snapshot;

        Assert.AreEqual("0+1,6+1,11+1", Ranges(Find(text, new SearchQuery("^.", IsRegex: true))));
        Assert.AreEqual("0+0,6+0,11+0", Ranges(Find(text, new SearchQuery("^", IsRegex: true))));
    }

    [TestMethod]
    [DataRow("the end\r\nend\r\nno", "end$", "4+3@0,9+3@1", DisplayName = "$ before CRLF")]
    [DataRow("the end\rend\rno", "end$", "4+3@0,8+3@1", DisplayName = "$ before a lone CR")]
    [DataRow("a\rb\rc", "^.", "0+1@0,2+1@1,4+1@2", DisplayName = "^ after a lone CR")]
    [DataRow("a\r\nb\r\n", "^", "0+0@0,3+0@1,6+0@2", DisplayName = "^ on every CRLF line, including the final empty one")]
    [DataRow("a\r\n\r\nb", "^$", "3+0@1", DisplayName = "empty line between CRLFs")]
    [DataRow("ab\r\ncd\rx", ".+", "0+2@0,4+2@1,7+1@2", DisplayName = "dot never matches a terminator")]
    [DataRow("a \n b", @"\s+", "1+1@0,3+1@1", DisplayName = "whitespace runs stop at the line end")]
    [DataRow("x\\n\r\ny", @"\\n$", "1+2@0", DisplayName = "an escaped backslash before n is not a newline escape")]
    public void FindAll_LineModePattern_AnchorsAtEveryKindOfLineBreakAndStaysWithinLines(string text, string pattern, string expected)
    {
        var result = Find(TextBuffer.FromText(text).Snapshot, new SearchQuery(pattern, MatchCase: true, IsRegex: true));

        Assert.AreEqual(expected, string.Join(',', result.Matches.Select(m => $"{m.Range.Start}+{m.Range.Length}@{m.Line}")));
    }

    [TestMethod]
    [DataRow("a\r\nb\nc", @"\r?\n", "1+2@0,4+1@1", DisplayName = @"\r?\n matches each terminator")]
    [DataRow("one\nthe\r\nthree", @"e\r?\nt", "2+3@0,6+4@1", DisplayName = "match spanning two lines")]
    [DataRow("a\rb", @"a\rb", "0+3@0", DisplayName = @"\r escape")]
    [DataRow("x;\ny", @"x\W+y", "0+4@0", DisplayName = @"\W may cross a line break")]
    [DataRow("a\nb", "a\nb", "0+3@0", DisplayName = "literal line feed in the pattern")]
    public void FindAll_MultilinePattern_StillMatchesAcrossLines(string text, string pattern, string expected)
    {
        var result = Find(TextBuffer.FromText(text).Snapshot, new SearchQuery(pattern, MatchCase: true, IsRegex: true));

        Assert.AreEqual(expected, string.Join(',', result.Matches.Select(m => $"{m.Range.Start}+{m.Range.Length}@{m.Line}")));
    }

    [TestMethod]
    [DataRow("(", DisplayName = "unbalanced group")]
    [DataRow("[a-", DisplayName = "unterminated class")]
    [DataRow("a{2,1}", DisplayName = "reversed quantifier")]
    [DataRow(@"\k<missing>", DisplayName = "unknown group reference")]
    public void Create_InvalidPattern_IsReportedNotThrown(string pattern)
    {
        var result = SearchPattern.Create(new SearchQuery(pattern, IsRegex: true));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        StringAssert.StartsWith(result.Error.Message, "Invalid regular expression:");
    }

    [TestMethod]
    public void FindAll_CatastrophicPatternOnLinearEngine_CompletesQuickly()
    {
        var text = TextBuffer.FromText(new string('a', 100_000) + "b").Snapshot;
        var pattern = SearchPattern.Create(new SearchQuery("^(a+)+$", IsRegex: true)).Value;
        Assert.IsTrue(pattern.IsLinearTime);

        var stopwatch = Stopwatch.StartNew();
        var result = pattern.FindAll(text);

        Assert.IsTrue(result.IsSuccess);
        Assert.IsEmpty(result.Value.Matches);
        Assert.IsLessThan(TimeSpan.FromSeconds(2), stopwatch.Elapsed, "Exponential backtracking must not happen.");
    }

    [TestMethod]
    public void FindAll_PathologicalBacktrackingPattern_IsBoundedByTimeout()
    {
        // The backreference forces the backtracking engine; nested quantifiers make it exponential.
        var text = TextBuffer.FromText(new string('a', 40) + "!").Snapshot;
        var pattern = SearchPattern.Create(new SearchQuery(@"^(a+)+\1$", IsRegex: true), regexTimeout: TimeSpan.FromMilliseconds(200)).Value;
        Assert.IsFalse(pattern.IsLinearTime);

        var stopwatch = Stopwatch.StartNew();
        var result = pattern.FindAll(text);

        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
        Assert.IsLessThan(TimeSpan.FromSeconds(3), stopwatch.Elapsed);
    }

    [TestMethod]
    public void FindAll_Cancelled_ReturnsCancelledBeforeOrBetweenMatches()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var text = TextBuffer.FromText(string.Concat(Enumerable.Repeat("x ", 1000))).Snapshot;

        var result = TextSearch.FindAll(text, new SearchQuery("x", IsRegex: true), cancellationToken: cancellation.Token);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
    }

    [TestMethod]
    public void FindAll_DotOnEmoji_MatchesWholeSurrogatePairsOnly()
    {
        var text = TextBuffer.FromText("a😀b").Snapshot;

        var result = Find(text, new SearchQuery(".", IsRegex: true));

        Assert.AreEqual("0+1,1+2,3+1", Ranges(result));
    }

    [TestMethod]
    public void FindAll_RegexAcrossFragmentedPieces_SeesContiguousText()
    {
        var buffer = TextBuffer.FromText(string.Empty);
        foreach (var c in "key = value; other = thing".Reverse())
        {
            buffer.Replace(0, 0, c.ToString());
        }

        Assert.AreEqual("0+11,13+13", Ranges(Find(buffer.Snapshot, new SearchQuery(@"\w+ = \w+", IsRegex: true))));
    }

    private static SearchResult Find(TextSnapshot text, SearchQuery query)
    {
        var result = TextSearch.FindAll(text, query);
        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        return result.Value;
    }

    private static string Ranges(SearchResult result) => string.Join(',', result.Matches.Select(m => $"{m.Range.Start}+{m.Range.Length}"));
}
