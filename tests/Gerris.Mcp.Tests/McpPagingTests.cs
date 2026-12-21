using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

public sealed record PagedItem(int Id, string Text);

[JsonSerializable(typeof(McpPage<PagedItem>))]
[JsonSerializable(typeof(McpTextPage))]
[JsonSerializable(typeof(PagedItem))]
internal sealed partial class McpPagingTestJson : JsonSerializerContext { }

[TestClass]
public sealed class McpPagingTests
{
    [TestMethod]
    public void Items_LargeList_TruncatesWithNextCursorAndFitsCap()
    {
        var items = Enumerable.Range(0, 5000).Select(i => new PagedItem(i, new string('x', 200))).ToArray();

        var first = McpPaging.Items(items, "v1", null, McpPagingTestJson.Default.PagedItem);

        Assert.IsTrue(first.IsSuccess);
        Assert.IsNotNull(first.Value.NextCursor);
        Assert.IsTrue(first.Value.Items.Count > 0 && first.Value.Items.Count < items.Length);
        AssertWithinCap(first.Value);
    }

    [TestMethod]
    public void Items_FollowingCursors_ReturnsEveryItemInOrder()
    {
        var items = Enumerable.Range(0, 5000).Select(i => new PagedItem(i, new string('x', 200))).ToArray();
        var received = new List<int>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = McpPaging.Items(items, "v1", cursor, McpPagingTestJson.Default.PagedItem);
            Assert.IsTrue(page.IsSuccess);
            received.AddRange(page.Value.Items.Select(item => item.Id));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.IsGreaterThan(1, pages);
        CollectionAssert.AreEqual(Enumerable.Range(0, items.Length).ToArray(), received);
    }

    [TestMethod]
    public void Items_LazySource_SerializesOnlyItemsOnThePage()
    {
        var source = new CountingItems(1_000_000);

        var page = McpPaging.Items(source, "v1", null, McpPagingTestJson.Default.PagedItem);

        Assert.IsTrue(page.IsSuccess);
        Assert.IsGreaterThan(0, page.Value.Items.Count);
        Assert.IsLessThanOrEqualTo(page.Value.Items.Count + 1, source.Reads);
    }

    [TestMethod]
    [DataRow("%%%")]
    [DataRow("")]
    [DataRow("Zm9v")]
    public void Items_MalformedCursor_ReturnsInvalidArgument(string cursor)
    {
        var result = McpPaging.Items(new[] { new PagedItem(1, "a") }, "v1", cursor, McpPagingTestJson.Default.PagedItem);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Items_CursorFromAnotherVersion_ReturnsStaleVersion()
    {
        var items = Enumerable.Range(0, 5000).Select(i => new PagedItem(i, new string('x', 200))).ToArray();
        var first = McpPaging.Items(items, "v1", null, McpPagingTestJson.Default.PagedItem);

        var stale = McpPaging.Items(items, "v2", first.Value.NextCursor, McpPagingTestJson.Default.PagedItem);

        Assert.IsFalse(stale.IsSuccess);
        Assert.AreEqual(ErrorCodes.StaleVersion, stale.Error!.Code);
    }

    [TestMethod]
    public void Items_SingleItemLargerThanCap_ReturnsLimitExceeded()
    {
        var result = McpPaging.Items(new[] { new PagedItem(1, new string('x', 100_000)) }, "v1", null, McpPagingTestJson.Default.PagedItem);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
    }

    [TestMethod]
    public void Text_ShortText_ReturnsWholeTextWithoutCursor()
    {
        var result = McpPaging.Text("hello", "v1", null);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("hello", result.Value.Text);
        Assert.IsNull(result.Value.NextCursor);
    }

    [TestMethod]
    public void Text_LargeTextWithEscapesAndAstralCharacters_PagesConcatenateToOriginal()
    {
        var text = string.Concat(Enumerable.Repeat("\U0001F600\"a\u00e9\n", 40_000));
        var pieces = new StringBuilder();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = McpPaging.Text(text, "v1", cursor);
            Assert.IsTrue(page.IsSuccess);
            AssertWithinCap(page.Value);
            Assert.IsFalse(char.IsHighSurrogate(page.Value.Text[^1]), "A page must not end inside a surrogate pair.");
            pieces.Append(page.Value.Text);
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.IsGreaterThan(1, pages);
        Assert.AreEqual(text, pieces.ToString());
    }

    [TestMethod]
    public void Text_SurrogatePairAtBudgetBoundary_IsMovedToNextPage()
    {
        // 65 279 ASCII bytes fill the payload budget to within 1 byte, so the 4-byte emoji must go to the next page.
        var text = new string('a', 65_279) + "\U0001F600" + "b";

        var first = McpPaging.Text(text, "v1", null);
        var second = McpPaging.Text(text, "v1", first.Value.NextCursor);

        Assert.IsTrue(first.IsSuccess);
        Assert.AreEqual(65_279, first.Value.Text.Length);
        Assert.AreEqual(text, first.Value.Text + second.Value.Text);
        Assert.IsNull(second.Value.NextCursor);
    }

    [TestMethod]
    public void Text_UnpairedSurrogates_PagesTerminateAsReplacementCharacters()
    {
        // Lone high and low surrogates, each next to characters that cannot complete a pair.
        var text = string.Concat(Enumerable.Repeat("a\uD800b\uDC00\uDBFF", 30_000));
        var expected = string.Concat(Enumerable.Repeat("a\uFFFDb\uFFFD\uFFFD", 30_000));
        var pieces = new StringBuilder();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = McpPaging.Text(text, "v1", cursor);
            Assert.IsTrue(page.IsSuccess);
            AssertWithinCap(page.Value);
            Assert.IsTrue(page.Value.Text.Length > 0, "Every page must make progress.");
            pieces.Append(page.Value.Text);
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 1_000);

        Assert.IsNull(cursor, "Paging must terminate.");
        Assert.AreEqual(expected, pieces.ToString());
    }

    [TestMethod]
    public void Text_CursorFromAnotherVersion_ReturnsStaleVersion()
    {
        var text = new string('a', 100_000);
        var first = McpPaging.Text(text, "v1", null);

        var stale = McpPaging.Text(text, "v2", first.Value.NextCursor);

        Assert.IsFalse(stale.IsSuccess);
        Assert.AreEqual(ErrorCodes.StaleVersion, stale.Error!.Code);
    }

    [TestMethod]
    public void Text_ItemsCursorUsedForText_ReturnsInvalidArgument()
    {
        var items = Enumerable.Range(0, 5000).Select(i => new PagedItem(i, new string('x', 200))).ToArray();
        var itemsPage = McpPaging.Items(items, "v1", null, McpPagingTestJson.Default.PagedItem);

        var result = McpPaging.Text(new string('a', 100_000), "v1", itemsPage.Value.NextCursor);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    private static void AssertWithinCap(McpPage<PagedItem> page)
    {
        var response = McpResults.Success(page, McpPagingTestJson.Default.McpPagePagedItem);
        Assert.IsLessThanOrEqualTo(McpPaging.MaxPageBytes, Encoding.UTF8.GetByteCount(TextOf(response)));
    }

    private static void AssertWithinCap(McpTextPage page)
    {
        var response = McpResults.Success(page, McpPagingTestJson.Default.McpTextPage);
        Assert.IsLessThanOrEqualTo(McpPaging.MaxPageBytes, Encoding.UTF8.GetByteCount(TextOf(response)));
    }

    private static string TextOf(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    private sealed class CountingItems(int count) : IReadOnlyList<PagedItem>
    {
        public int Reads { get; private set; }

        public int Count => count;

        public PagedItem this[int index]
        {
            get
            {
                Reads++;
                return new PagedItem(index, new string('x', 1000));
            }
        }

        public IEnumerator<PagedItem> GetEnumerator()
        {
            for (var index = 0; index < count; index++)
            {
                yield return this[index];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
