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
        var patterns = new[] { (@"(a+)(b?)", "$2<$1>"), (@"\b(\w)(\w*)", "${2}$1"), ("^(.*)$", "[$1]"), (@"\s+", " "), ("x*", "-") };
        for (var round = 0; round < 300; round++)
        {
            var input = new string([.. Enumerable.Range(0, random.Next(0, 40)).Select(_ => "ab x\n\r"[random.Next(6)])]);
            var (pattern, replacement) = patterns[random.Next(patterns.Length)];
            var snapshot = TextBuffer.FromText(input).Snapshot;

            var preview = Preview(snapshot, new SearchQuery(pattern, MatchCase: true, IsRegex: true), replacement);
            var copy = new Document(TextBuffer.Fork(snapshot), DocumentFormat.Default);
            Assert.IsTrue(copy.ApplyEdits(copy.Version, preview.ToEdits()).IsSuccess, $"round {round}");

            Assert.AreEqual(Regex.Replace(input, pattern, replacement, RegexOptions.Multiline | RegexOptions.CultureInvariant), copy.Snapshot.GetText(), $"round {round}: /{pattern}/ → '{replacement}' on '{input}'");
        }
    }

    [TestMethod]
    public void PreviewReplace_DotOverEmoji_ReplacesWholeCharacters()
    {
        var preview = Preview(TextBuffer.FromText("a😀").Snapshot, new SearchQuery(".", IsRegex: true), "_");

        Assert.AreEqual("0+1 a→_; 1+2 😀→_", Describe(preview));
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
