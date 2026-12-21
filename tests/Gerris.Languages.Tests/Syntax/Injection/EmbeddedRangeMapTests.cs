using System.Text;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;
using Gerris.Languages.Syntax.Injection;

namespace Gerris.Languages.Tests.Syntax.Injection;

/// <summary>G-109: host and projected offsets map through embedded segments; gaps and crossings are unmapped.</summary>
[TestClass]
public sealed class EmbeddedRangeMapTests
{
    private const string Emoji = "\U0001F600";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Create_UnsortedSegments_InvalidArgument()
    {
        var result = EmbeddedRangeMap.Create([TextRange.FromBounds(5, 8), TextRange.FromBounds(0, 3)]);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Create_OverlappingSegments_InvalidArgument()
    {
        var result = EmbeddedRangeMap.Create([TextRange.FromBounds(0, 5), TextRange.FromBounds(4, 8)]);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Create_EmptySegment_InvalidArgument()
    {
        var result = EmbeddedRangeMap.Create([TextRange.FromBounds(2, 2)]);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void TryToProjected_OffsetInGap_Unmapped()
    {
        var map = Map(TextRange.FromBounds(0, 3), TextRange.FromBounds(10, 14));

        Assert.IsFalse(map.TryToProjected(TextRange.Caret(5), out _));
        Assert.IsFalse(map.TryToProjected(TextRange.Caret(20), out _));
    }

    [TestMethod]
    public void TryToProjected_RangeCrossingGap_Unmapped()
    {
        var map = Map(TextRange.FromBounds(0, 3), TextRange.FromBounds(10, 14));

        Assert.IsFalse(map.TryToProjected(TextRange.FromBounds(2, 11), out _));
    }

    [TestMethod]
    public void TryToProjected_RangeCrossingAdjacentSegments_Unmapped()
    {
        var map = Map(TextRange.FromBounds(0, 3), TextRange.FromBounds(3, 6));

        Assert.IsFalse(map.TryToProjected(TextRange.FromBounds(2, 4), out _));
    }

    [TestMethod]
    public void TryToHost_ProjectedRangeCrossingSegments_Unmapped()
    {
        var map = Map(TextRange.FromBounds(0, 3), TextRange.FromBounds(10, 14));

        Assert.IsFalse(map.TryToHost(TextRange.FromBounds(2, 5), out _));
    }

    [TestMethod]
    public void TryToProjected_SecondSegment_ShiftsByPrecedingLengths()
    {
        var map = Map(TextRange.FromBounds(0, 3), TextRange.FromBounds(10, 14));

        Assert.IsTrue(map.TryToProjected(TextRange.FromBounds(11, 13), out var projected));
        Assert.AreEqual(TextRange.FromBounds(4, 6), projected);
    }

    [TestMethod]
    public async Task RoundTrip_MultilineRazorWithEmojiAndCrlf_ProjectedTextMatchesHostText()
    {
        var text = $"@model Page\r\n<p>{Emoji} @Model.Title</p>\r\n@{{\r\n    var s = \"{Emoji}\";\r\n}}\r\n<script>var e = 1;</script>\r\n";
        var regions = await FindRegionsAsync("razor", text);
        var map = CreateMap(regions.Select(r => r.Range));
        var projected = Project(text, regions.Select(r => r.Range));

        foreach (var region in regions)
        {
            Assert.IsTrue(map.TryToProjected(region.Range, out var p), $"{region.Range} did not map");
            Assert.AreEqual(Slice(text, region.Range), Slice(projected, p));
            Assert.IsTrue(map.TryToHost(p, out var back));
            Assert.AreEqual(region.Range, back);
        }
    }

    [TestMethod]
    public void RoundTrip_RandomSegmentsWithFixedSeed_MatchesBruteForceOracle()
    {
        var random = new Random(20250515);
        var pieces = new[] { "a", "bc", "\r\n", Emoji, " " };
        var host = new StringBuilder();
        for (var i = 0; i < 400; i++)
        {
            host.Append(pieces[random.Next(pieces.Length)]);
        }

        var text = host.ToString();
        var segments = new List<TextRange>();
        var position = 0;
        while (position < text.Length)
        {
            position += random.Next(0, 6);
            var length = Math.Min(random.Next(1, 15), text.Length - position);
            if (length <= 0 || position >= text.Length)
            {
                break;
            }

            segments.Add(TextRange.FromBounds(position, position + length));
            position += length;
        }

        var map = CreateMap(segments);
        var projected = Project(text, segments);
        Assert.AreEqual(map.ProjectedLength, projected.Length);

        for (var i = 0; i < 2000; i++)
        {
            var start = random.Next(0, text.Length);
            var end = Math.Min(text.Length, start + random.Next(1, 12));
            var range = TextRange.FromBounds(start, end);
            var inside = segments.Any(s => s.Start <= range.Start && range.End <= s.End);

            var mapped = map.TryToProjected(range, out var p);

            Assert.AreEqual(inside, mapped, $"{range} mapped={mapped}");
            if (!mapped)
            {
                continue;
            }

            Assert.AreEqual(Slice(text, range), Slice(projected, p));
            Assert.IsTrue(map.TryToHost(p, out var back));
            Assert.AreEqual(range, back);
        }
    }

    private static EmbeddedRangeMap Map(params TextRange[] segments) => CreateMap(segments);

    private static EmbeddedRangeMap CreateMap(IEnumerable<TextRange> segments)
    {
        var result = EmbeddedRangeMap.Create(segments.ToArray());
        Assert.IsTrue(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static string Project(string text, IEnumerable<TextRange> segments) =>
        string.Concat(segments.Select(s => Slice(text, s)));

    private static string Slice(string text, TextRange range) => text.Substring(range.Start, range.Length);

    private async Task<IReadOnlyList<EmbeddedRegion>> FindRegionsAsync(string grammar, string text)
    {
        var snapshot = TextBuffer.FromText(text).Snapshot;
        var parsed = await new SyntaxParser(new GrammarStore()).ParseAsync(grammar, snapshot, TestContext.CancellationToken);
        using var tree = parsed.Value;
        return EmbeddedRegionFinder.Find(tree);
    }
}
