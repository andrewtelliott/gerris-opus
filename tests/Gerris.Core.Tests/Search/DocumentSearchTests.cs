using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Search;

/// <summary>G-060: literal document search with case options; exact UTF-16 offsets.</summary>
[TestClass]
public sealed class DocumentSearchTests
{
    [TestMethod]
    public void FindAll_MatchCaseOnAndOff_ReturnsExactOffsets()
    {
        var text = TextBuffer.FromText("foo Foo FOO foo").Snapshot;

        Assert.AreEqual("0,12", Starts(Find(text, new SearchQuery("foo", MatchCase: true))));
        Assert.AreEqual("0,4,8,12", Starts(Find(text, new SearchQuery("foo"))));
    }

    [TestMethod]
    public void FindAll_OverlappingCandidates_AreNonOverlapping()
    {
        Assert.AreEqual("0,2", Starts(Find(TextBuffer.FromText("aaaaa").Snapshot, new SearchQuery("aa"))));
    }

    [TestMethod]
    [DataRow("a😀b😀", "😀", true, "1,4", DisplayName = "emoji (surrogate pairs) in UTF-16 units")]
    [DataRow("x𐐨y 𐐀", "𐐀", false, "1,5", DisplayName = "non-BMP case pair (Deseret)")]
    [DataRow("Σίσυφος ς", "σ", false, "0,2,6,8", DisplayName = "Greek sigma forms fold together")]
    [DataRow("café cafe\u0301", "é", true, "3", DisplayName = "no normalization: precomposed only")]
    [DataRow("İstanbul istanbul", "i", false, "9", DisplayName = "culture-independent: dotted capital I is not i")]
    [DataRow("日本語のテキスト日本", "日本", true, "0,8", DisplayName = "CJK")]
    public void FindAll_Unicode_OffsetsAreExactCodeUnits(string content, string pattern, bool matchCase, string expected)
    {
        var text = TextBuffer.FromText(content).Snapshot;

        var result = Find(text, new SearchQuery(pattern, matchCase));

        Assert.AreEqual(expected, Starts(result));
        Assert.IsTrue(result.Matches.All(m => string.Equals(text.GetText(m.Range), pattern, matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    [DataRow(0, DisplayName = "empty")]
    [DataRow(1, DisplayName = "lone high surrogate")]
    [DataRow(2, DisplayName = "lone low surrogate")]
    public void FindAll_InvalidPattern_IsRejected(int kind)
    {
        // Built in code: lone surrogates do not survive test-data serialization.
        var pattern = kind switch { 0 => string.Empty, 1 => new string((char)0xD83D, 1), _ => "a" + (char)0xDE00 };

        var result = TextSearch.FindAll(TextBuffer.FromText("abc").Snapshot, new SearchQuery(pattern));

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void FindAll_MatchesSpanningFragmentedPieces_AreFound()
    {
        // Inserting each character at the front (last character first) yields one piece per character:
        // document order is the reverse of add-buffer order, so pieces never merge.
        var buffer = TextBuffer.FromText(string.Empty);
        foreach (var c in "the needle and another NEEDLE, needle".Reverse())
        {
            buffer.Replace(0, 0, c.ToString());
        }

        Assert.IsGreaterThan(10, buffer.PieceCount);

        Assert.AreEqual("4,23,31", Starts(Find(buffer.Snapshot, new SearchQuery("needle"))));
    }

    [TestMethod]
    public void FindAll_RandomFragmentedBuffers_MatchReferenceSearch()
    {
        var random = new Random(60);
        var alphabet = "abAB😀\r\n";
        for (var round = 0; round < 200; round++)
        {
            var buffer = TextBuffer.FromText(string.Empty);
            var reference = new System.Text.StringBuilder();
            for (var i = 0; i < 40; i++)
            {
                var chunk = RandomText(random, alphabet, random.Next(1, 6));
                var at = random.Next(reference.Length + 1);
                while (at > 0 && at < reference.Length && char.IsLowSurrogate(reference[at]))
                {
                    at--;
                }

                buffer.Replace(at, 0, chunk);
                reference.Insert(at, chunk);
            }

            var pattern = RandomText(random, "abAB😀", random.Next(1, 4));
            var matchCase = random.Next(2) == 0;

            var actual = Starts(Find(buffer.Snapshot, new SearchQuery(pattern, matchCase)));

            Assert.AreEqual(ReferenceStarts(reference.ToString(), pattern, matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase), actual, $"round {round}, pattern '{pattern}'");
        }
    }

    [TestMethod]
    public void FindAll_LineNumbers_FollowAllTerminatorKinds()
    {
        var text = TextBuffer.FromText("x\r\nx\nx\rx").Snapshot;

        CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Find(text, new SearchQuery("x")).Matches.Select(m => m.Line).ToArray());
    }

    [TestMethod]
    public void FindAll_BeyondMaxMatches_TruncatesAndSaysSo()
    {
        var text = TextBuffer.FromText(string.Concat(Enumerable.Repeat("ab ", 100))).Snapshot;

        var limited = Find(text, new SearchQuery("ab"), maxMatches: 10);
        var exact = Find(text, new SearchQuery("ab"), maxMatches: 100);

        Assert.AreEqual((10, true), (limited.Matches.Count, limited.Truncated));
        Assert.AreEqual((100, false), (exact.Matches.Count, exact.Truncated));
    }

    [TestMethod]
    public void FindAll_Cancelled_ReturnsCancelledError()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = TextSearch.FindAll(TextBuffer.FromText("abc").Snapshot, new SearchQuery("b"), cancellationToken: cancellation.Token);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
    }

    private static SearchResult Find(TextSnapshot text, SearchQuery query, int maxMatches = TextSearch.DefaultMaxMatches)
    {
        var result = TextSearch.FindAll(text, query, maxMatches);
        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        return result.Value;
    }

    private static string Starts(SearchResult result) => string.Join(',', result.Matches.Select(m => m.Range.Start));

    private static string ReferenceStarts(string text, string pattern, StringComparison comparison)
    {
        var starts = new List<int>();
        for (var at = text.IndexOf(pattern, comparison); at >= 0; at = text.IndexOf(pattern, at + pattern.Length, comparison))
        {
            starts.Add(at);
        }

        return string.Join(',', starts);
    }

    private static string RandomText(Random random, string alphabet, int units)
    {
        var builder = new System.Text.StringBuilder();
        while (builder.Length < units)
        {
            var i = random.Next(alphabet.Length);
            if (char.IsHighSurrogate(alphabet[i]))
            {
                builder.Append(alphabet, i, 2);
            }
            else if (!char.IsLowSurrogate(alphabet[i]))
            {
                builder.Append(alphabet[i]);
            }
        }

        return builder.ToString();
    }
}
