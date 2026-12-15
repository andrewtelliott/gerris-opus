using System.Text;
using System.Text.RegularExpressions;
using Gerris.Core.Documents;
using Gerris.Core.Search;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Search;

/// <summary>G-064: replacement previews compute exact ranges and texts without changing the document.</summary>
[TestClass]
public sealed class ReplacePreviewTests
{
    [TestMethod]
    public void PreviewReplace_Literal_ReplacesEveryMatchVerbatimWithoutMutation()
    {
        var document = new Document(TextBuffer.FromText("foo Foo foo"), DocumentFormat.Default);
        var version = document.Version;

        var preview = Preview(document.Snapshot, new SearchQuery("foo"), "$1 bar");

        Assert.AreEqual("0+3 foo→$1 bar; 4+3 Foo→$1 bar; 8+3 foo→$1 bar", Describe(preview));
        Assert.AreEqual("foo Foo foo", document.Snapshot.GetText());
        Assert.AreEqual(version, document.Version);
    }

    [TestMethod]
    [DataRow(@"(\w+)=(\d+)", "$2:$1", "a=1, bb=22", "0+3 a=1→1:a; 5+5 bb=22→22:bb", DisplayName = "numbered groups")]
    [DataRow(@"(?<key>\w+)=\d+", "${key}!", "a=1, bb=22", "0+3 a=1→a!; 5+5 bb=22→bb!", DisplayName = "named group")]
    [DataRow(@"\d+", "[$0]$$", "x1y22", "1+1 1→[1]$; 3+2 22→[22]$", DisplayName = "whole match and literal dollar")]
    [DataRow("^", "> ", "a\nb", "0+0 →> ; 2+0 →> ", DisplayName = "zero-length matches become inserts")]
    public void PreviewReplace_RegexSubstitutions_ProduceExpectedRangesAndText(string pattern, string replacement, string text, string expected)
    {
        Assert.AreEqual(expected, Describe(Preview(TextBuffer.FromText(text).Snapshot, new SearchQuery(pattern, MatchCase: true, IsRegex: true), replacement)));
    }

    [TestMethod]
    public void PreviewReplace_EditsAppliedToCopy_EqualRegexReplaceOnRandomInputs()
    {
        var random = new Random(64);
        // Line-mode patterns are checked against Regex.Replace applied to each line's content (terminators kept
        // byte-exact); multiline patterns (source contains \n, \r or \W) against Regex.Replace over the whole text.
        var patterns = new[]
        {
            (@"(a+)(b?)", "$2<$1>", false), (@"\b(\w)(\w*)", "${2}$1", false), ("^(.*)$", "[$1]", false), (@"\s+", " ", false), ("x*", "-", false), (@"\s+$", "", false),
            (@"\r?\n", "|", true), (@"a\n", "A", true), (@"(\w)\W+", "$1_", true), (@" *\r", "", true),
        };
        for (var round = 0; round < 600; round++)
        {
            var input = new string([.. Enumerable.Range(0, random.Next(0, 40)).Select(_ => "ab x\n\r"[random.Next(6)])]);
            var (pattern, replacement, multiline) = patterns[random.Next(patterns.Length)];
            var snapshot = TextBuffer.FromText(input).Snapshot;

            var preview = Preview(snapshot, new SearchQuery(pattern, MatchCase: true, IsRegex: true), replacement);
            var copy = new Document(TextBuffer.Fork(snapshot), DocumentFormat.Default);
            Assert.IsTrue(copy.ApplyEdits(copy.Version, preview.ToEdits()).IsSuccess, $"round {round}");

            var expected = multiline
                ? Regex.Replace(input, pattern, replacement, RegexOptions.Multiline | RegexOptions.CultureInvariant)
                : ReplacePerLine(input, pattern, replacement);
            Assert.AreEqual(expected, copy.Snapshot.GetText(), $"round {round}: /{pattern}/ → '{replacement}' on '{input.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)}'");
        }
    }

    [TestMethod]
    public void PreviewReplace_LineBreakPatternAfterLoneCarriageReturns_ReplacesEveryLineFeed()
    {
        // Round 1 of the random cross-check above. RegexOptions.NonBacktracking (.NET 10.0.16) lost the line feeds at
        // 4, 5 and 21: the ones found by a scan that starts on a CR with no LF after it.
        var snapshot = TextBuffer.FromText("\r  x\n\n\r\n\n abx\n \r\n\r bx\nbax\rxa\rbbx \nx").Snapshot;

        var preview = Preview(snapshot, new SearchQuery(@"\r?\n", MatchCase: true, IsRegex: true), "|");
        var copy = new Document(TextBuffer.Fork(snapshot), DocumentFormat.Default);
        Assert.IsTrue(copy.ApplyEdits(copy.Version, preview.ToEdits()).IsSuccess);

        Assert.AreEqual("4+1@1,5+1@2,6+2@3,8+1@4,13+1@5,15+2@6,21+1@8,33+1@11", string.Join(',', preview.Items.Select(i => $"{i.Range.Start}+{i.Range.Length}@{i.Line}")));
        Assert.AreEqual("\r  x|||| abx| |\r bx|bax\rxa\rbbx |x", copy.Snapshot.GetText());
    }

    [TestMethod]
    [DataRow("a  \r\nb\t\r\n\r\n c \r\n", "a\r\nb\r\n\r\n c\r\n", DisplayName = "CRLF document")]
    [DataRow("a  \rb\t\r\r c ", "a\rb\r\r c", DisplayName = "lone-CR document")]
    [DataRow("a  \nb\t\r\nc \rd  ", "a\nb\r\nc\rd", DisplayName = "mixed terminators")]
    public void PreviewReplace_TrailingWhitespace_KeepsEveryLineTerminatorByteExact(string text, string expected)
    {
        var snapshot = TextBuffer.FromText(text).Snapshot;

        var preview = Preview(snapshot, new SearchQuery(@"\s+$", IsRegex: true), string.Empty);
        var copy = new Document(TextBuffer.Fork(snapshot), DocumentFormat.Default);
        Assert.IsTrue(copy.ApplyEdits(copy.Version, preview.ToEdits()).IsSuccess);

        Assert.AreEqual(expected, copy.Snapshot.GetText());
        Assert.IsTrue(preview.Items.All(i => !i.OriginalText.Contains('\r') && !i.OriginalText.Contains('\n')), "No replaced range may include a terminator.");
    }

    /// <summary>Reference for line-mode patterns: each line's content (CRLF, LF or CR terminated) replaced on its own.</summary>
    private static string ReplacePerLine(string input, string pattern, string replacement)
    {
        var result = new StringBuilder();
        var start = 0;
        while (true)
        {
            var end = input.IndexOfAny(['\r', '\n'], start);
            result.Append(Regex.Replace(end < 0 ? input[start..] : input[start..end], pattern, replacement, RegexOptions.CultureInvariant));
            if (end < 0)
            {
                return result.ToString();
            }

            var breakLength = input[end] == '\r' && end + 1 < input.Length && input[end + 1] == '\n' ? 2 : 1;
            result.Append(input, end, breakLength);
            start = end + breakLength;
        }
    }

    [TestMethod]
    public void PreviewReplace_DotOverEmoji_ReplacesWholeCharacters()
    {
        var preview = Preview(TextBuffer.FromText("a😀").Snapshot, new SearchQuery(".", IsRegex: true), "_");

        Assert.AreEqual("0+1 a→_; 1+2 😀→_", Describe(preview));
    }

    [TestMethod]
    public void PreviewReplace_EmptyMatchBetweenSurrogateHalves_IsNotAnInsertionPoint()
    {
        // x* matches the empty string at every UTF-16 offset, including offset 2 between the halves of the emoji.
        var preview = Preview(TextBuffer.FromText("a😀").Snapshot, new SearchQuery("x*", IsRegex: true), "-");

        Assert.AreEqual("0+0 →-; 1+0 →-; 3+0 →-", Describe(preview));
    }

    [TestMethod]
    public void PreviewReplace_BeyondLimit_TruncatesAndSaysSo()
    {
        var snapshot = TextBuffer.FromText(string.Concat(Enumerable.Repeat("ab ", 50))).Snapshot;

        var literal = SearchPattern.Create(new SearchQuery("ab")).Value.PreviewReplace(snapshot, "x", maxMatches: 10).Value;
        var regex = SearchPattern.Create(new SearchQuery("a(b)", IsRegex: true)).Value.PreviewReplace(snapshot, "$1", maxMatches: 10).Value;

        Assert.AreEqual((10, true), (literal.Items.Count, literal.Truncated));
        Assert.AreEqual((10, true), (regex.Items.Count, regex.Truncated));
    }

    private static ReplacementPreview Preview(TextSnapshot text, SearchQuery query, string replacement)
    {
        var pattern = SearchPattern.Create(query);
        Assert.IsTrue(pattern.IsSuccess, pattern.Error?.ToString());
        var preview = pattern.Value.PreviewReplace(text, replacement);
        Assert.IsTrue(preview.IsSuccess, preview.Error?.ToString());
        return preview.Value;
    }

    private static string Describe(ReplacementPreview preview) =>
        string.Join("; ", preview.Items.Select(i => $"{i.Range.Start}+{i.Range.Length} {i.OriginalText}→{i.NewText}"));
}
