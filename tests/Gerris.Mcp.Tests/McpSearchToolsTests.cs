using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Mcp.Tests;

/// <summary>G-254: search_document, search_workspace and find_files return the desktop search's results, bounded and paged.</summary>
[TestClass]
public sealed class McpSearchToolsTests
{
    [TestMethod]
    public async Task SearchDocument_LiteralPattern_ReturnsOffsetsAndLines()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "one two\nthree two\n"));

        var result = await fixture.CallAsync("search_document", ("path", "a.txt"), ("pattern", "two"));

        var matches = McpToolFixture.Structured(result).GetProperty("matches");
        Assert.AreEqual(2, matches.GetArrayLength());
        Assert.AreEqual(4, matches[0].GetProperty("start").GetInt32());
        Assert.AreEqual(0, matches[0].GetProperty("line").GetInt32());
        Assert.AreEqual(1, matches[1].GetProperty("line").GetInt32());
        Assert.IsFalse(McpToolFixture.Structured(result).GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SearchDocument_RegexAndMatchCase_FollowsTheFlags()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "Cat cat c7\n"));

        var regex = await fixture.CallAsync("search_document", ("path", "a.txt"), ("pattern", @"c\d"), ("isRegex", true));
        var caseSensitive = await fixture.CallAsync("search_document", ("path", "a.txt"), ("pattern", "Cat"), ("matchCase", true));

        Assert.AreEqual(1, McpToolFixture.Structured(regex).GetProperty("matches").GetArrayLength());
        Assert.AreEqual(1, McpToolFixture.Structured(caseSensitive).GetProperty("matches").GetArrayLength());
    }

    [TestMethod]
    public async Task SearchDocument_MaxMatches_TruncatesAndSaysSo()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "x x x x\n"));

        var result = await fixture.CallAsync("search_document", ("path", "a.txt"), ("pattern", "x"), ("maxMatches", 2));

        Assert.AreEqual(2, McpToolFixture.Structured(result).GetProperty("matches").GetArrayLength());
        Assert.IsTrue(McpToolFixture.Structured(result).GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SearchDocument_InvalidRegex_ReturnsInvalidArgument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "text\n"));

        var result = await fixture.CallAsync("search_document", ("path", "a.txt"), ("pattern", "("), ("isRegex", true));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchDocument_MaxMatchesAboveLimit_ReturnsInvalidArgument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "text\n"));

        var result = await fixture.CallAsync("search_document", ("path", "a.txt"), ("pattern", "t"), ("maxMatches", 1001));

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchDocument_MissingPath_ReturnsNotFound()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "text\n"));

        var result = await fixture.CallAsync("search_document", ("path", "missing.txt"), ("pattern", "t"));

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchDocument_PathEscapingWorkspace_IsDenied()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "text\n"));

        var result = await fixture.CallAsync("search_document", ("path", "../outside.txt"), ("pattern", "t"));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchWorkspace_Paging_ReturnsEveryFileOnceAcrossPages()
    {
        await using var fixture = await McpToolFixture.StartAsync(
            McpProfile.ReadOnly,
            ("a.txt", "needle\n"),
            ("b.txt", "needle\n"),
            ("c.txt", "none\n"));

        var paths = new List<string>();
        string? cursor = null;
        for (var page = 0; page < 5; page++)
        {
            var arguments = new List<(string, object?)> { ("pattern", "needle"), ("maxFiles", 1) };
            if (cursor is not null)
            {
                arguments.Add(("cursor", cursor));
            }

            var result = await fixture.CallAsync("search_workspace", arguments.ToArray());
            if (result.IsError ?? false)
            {
                Assert.Fail(McpTestHost.CodeOf(result));
            }
            var structured = McpToolFixture.Structured(result);
            paths.AddRange(structured.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()!));
            cursor = structured.GetProperty("nextCursor").GetString();
            if (cursor is null)
            {
                break;
            }
        }

        CollectionAssert.AreEqual(new[] { "a.txt", "b.txt" }, paths);
    }

    [TestMethod]
    public async Task SearchWorkspace_MaxFilesAboveLimit_ReturnsInvalidArgument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "needle\n"));

        var result = await fixture.CallAsync("search_workspace", ("pattern", "needle"), ("maxFiles", 51));

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchWorkspace_CursorFromAnotherWorkspace_ReturnsInvalidArgument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "needle\n"));

        var result = await fixture.CallAsync("search_workspace", ("pattern", "needle"), ("cursor", "not-a-cursor"));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchWorkspace_ManyMatchesInOneFile_KeepsResponseUnderPageLimit()
    {
        var text = string.Concat(Enumerable.Repeat("needle and more text on this line\n", 4000));
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("big.txt", text));

        var result = await fixture.CallAsync("search_workspace", ("pattern", "needle"));

        Assert.IsFalse(result.IsError ?? false);
        var structured = McpToolFixture.Structured(result);
        Assert.IsTrue(structured.GetRawText().Length < McpPaging.MaxPageBytes);
        Assert.IsTrue(structured.GetProperty("files")[0].GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SearchWorkspace_CancelledToken_ThrowsOperationCanceled()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "needle\n"));
        var arguments = new Dictionary<string, JsonElement>
        {
            ["workspaceId"] = JsonSerializer.SerializeToElement(fixture.WorkspaceId),
            ["pattern"] = JsonSerializer.SerializeToElement("needle"),
        };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            McpToolTable.CreateRegistry().Call(fixture.Session, "search_workspace", arguments, cts.Token).AsTask());
    }

    [TestMethod]
    public async Task FindFiles_Substring_ReturnsMatchingNamesWithKind()
    {
        await using var fixture = await McpToolFixture.StartAsync(
            McpProfile.ReadOnly,
            ("notes.md", "x"),
            ("sub/other.md", "x"),
            ("readme.txt", "x"));

        var result = await fixture.CallAsync("find_files", ("text", "notes"));

        var files = McpToolFixture.Structured(result).GetProperty("files");
        Assert.AreEqual(1, files.GetArrayLength());
        Assert.AreEqual("notes.md", files[0].GetProperty("path").GetString());
        Assert.AreEqual("prefix", files[0].GetProperty("kind").GetString());
    }

    [TestMethod]
    public async Task FindFiles_MaxResultsAboveLimit_ReturnsInvalidArgument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "x"));

        var result = await fixture.CallAsync("find_files", ("text", "a"), ("maxResults", 201));

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }
}
