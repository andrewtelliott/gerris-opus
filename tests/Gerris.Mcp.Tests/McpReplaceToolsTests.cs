using Gerris.Core.Results;

namespace Gerris.Mcp.Tests;

/// <summary>G-255: previews never change text; replacements are version-checked and go through the shared edit path.</summary>
[TestClass]
public sealed class McpReplaceToolsTests
{
    [TestMethod]
    public async Task PreviewReplacement_Document_ListsItemsAndLeavesTextUnchanged()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "cat dog cat\n"));

        var result = await fixture.CallAsync("preview_replacement", ("path", "a.txt"), ("pattern", "cat"), ("replacement", "bird"));

        var items = McpToolFixture.Structured(result).GetProperty("items");
        Assert.AreEqual(2, items.GetArrayLength());
        Assert.AreEqual("bird", items[0].GetProperty("replacement").GetString());
        Assert.AreEqual("cat dog cat\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task PreviewReplacement_Workspace_ListsFilesAndLeavesTextUnchanged()
    {
        await using var fixture = await McpToolFixture.StartAsync(
            McpProfile.Programmer,
            ("a.txt", "cat\n"),
            ("b.txt", "cat cat\n"));

        var result = await fixture.CallAsync("preview_replacement", ("pattern", "cat"), ("replacement", "dog"));

        var preview = McpToolFixture.Structured(result);
        Assert.AreEqual(3, preview.GetProperty("totalReplacements").GetInt32());
        Assert.AreEqual(2, preview.GetProperty("files").GetArrayLength());
        Assert.AreEqual("cat\n", fixture.TextOf("a.txt"));
        Assert.AreEqual("cat cat\n", fixture.TextOf("b.txt"));
    }

    [TestMethod]
    public async Task ReplaceInDocument_CurrentVersion_ChangesTextAndReturnsNewVersion()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "cat dog\n"));
        var version = await fixture.VersionOfAsync("a.txt");

        var result = await fixture.CallAsync(
            "replace_in_document",
            ("path", "a.txt"), ("expectedVersion", version), ("pattern", "cat"), ("replacement", "bird"));

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(version + 1, McpToolFixture.Structured(result).GetProperty("version").GetInt64());
        Assert.AreEqual("bird dog\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task ReplaceInDocument_NoMatches_LeavesTextAndVersionUnchanged()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "dog\n"));
        var version = await fixture.VersionOfAsync("a.txt");

        var result = await fixture.CallAsync(
            "replace_in_document",
            ("path", "a.txt"), ("expectedVersion", version), ("pattern", "cat"), ("replacement", "bird"));

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(version, McpToolFixture.Structured(result).GetProperty("version").GetInt64());
        Assert.AreEqual("dog\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task ReplaceInWorkspace_NoMatches_ChangesNothing()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "dog\n"));

        var result = await fixture.CallAsync(
            "replace_in_workspace",
            ("pattern", "cat"), ("replacement", "bird"), ("expected", new List<object?>()));

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(0, McpToolFixture.Structured(result).GetProperty("totalReplacements").GetInt32());
        Assert.AreEqual("dog\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task ReplaceInDocument_StaleExpectedVersion_ReturnsStaleVersionAndLeavesTextUnchanged()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "cat dog\n"));
        var version = await fixture.VersionOfAsync("a.txt");

        var result = await fixture.CallAsync(
            "replace_in_document",
            ("path", "a.txt"), ("expectedVersion", version + 5), ("pattern", "cat"), ("replacement", "bird"));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        Assert.AreEqual("cat dog\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task ReplaceInDocument_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "cat\n"));
        var version = await fixture.VersionOfAsync("a.txt");

        var result = await fixture.CallAsync(
            "replace_in_document",
            ("path", "a.txt"), ("expectedVersion", version), ("pattern", "cat"), ("replacement", "dog"));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.AreEqual("cat\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task ReplaceInWorkspace_PreviewedFilesUnchanged_ReplacesEveryFile()
    {
        await using var fixture = await McpToolFixture.StartAsync(
            McpProfile.Programmer,
            ("a.txt", "cat\n"),
            ("b.txt", "cat cat\n"));
        var preview = McpToolFixture.Structured(
            await fixture.CallAsync("preview_replacement", ("pattern", "cat"), ("replacement", "dog")));
        var expected = preview.GetProperty("files").EnumerateArray()
            .Select(f => (object?)new Dictionary<string, object?>
            {
                ["path"] = f.GetProperty("path").GetString(),
                ["version"] = f.GetProperty("version").GetInt64(),
            })
            .ToList();

        var result = await fixture.CallAsync(
            "replace_in_workspace",
            ("pattern", "cat"), ("replacement", "dog"), ("expected", expected));

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(3, McpToolFixture.Structured(result).GetProperty("totalReplacements").GetInt32());
        Assert.AreEqual("dog\n", fixture.TextOf("a.txt"));
        Assert.AreEqual("dog dog\n", fixture.TextOf("b.txt"));
    }

    [TestMethod]
    public async Task ReplaceInWorkspace_FileChangedSincePreview_RejectsAllAndLeavesEveryFileUnchanged()
    {
        await using var fixture = await McpToolFixture.StartAsync(
            McpProfile.Programmer,
            ("a.txt", "cat\n"),
            ("b.txt", "cat\n"));
        var preview = McpToolFixture.Structured(
            await fixture.CallAsync("preview_replacement", ("pattern", "cat"), ("replacement", "dog")));
        var expected = preview.GetProperty("files").EnumerateArray()
            .Select(f => (object?)new Dictionary<string, object?>
            {
                ["path"] = f.GetProperty("path").GetString(),
                ["version"] = f.GetProperty("version").GetInt64(),
            })
            .ToList();
        var bVersion = await fixture.VersionOfAsync("b.txt");
        await fixture.CallAsync(
            "replace_in_document",
            ("path", "b.txt"), ("expectedVersion", bVersion), ("pattern", "cat"), ("replacement", "bird"));

        var result = await fixture.CallAsync(
            "replace_in_workspace",
            ("pattern", "cat"), ("replacement", "dog"), ("expected", expected));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        Assert.AreEqual("cat\n", fixture.TextOf("a.txt"));
        Assert.AreEqual("bird\n", fixture.TextOf("b.txt"));
    }

    [TestMethod]
    public async Task ReplaceInWorkspace_DotSlashExpectedPath_ReplacesTheDocument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "cat\n"));
        var version = await fixture.VersionOfAsync("a.txt");

        var result = await fixture.CallAsync(
            "replace_in_workspace",
            ("pattern", "cat"), ("replacement", "dog"),
            ("expected", new List<object?> { new Dictionary<string, object?> { ["path"] = "./a.txt", ["version"] = version } }));

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual("dog\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task ReplaceInWorkspace_NullExpectedElement_ReturnsInvalidArgument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "cat\n"));

        var result = await fixture.CallAsync(
            "replace_in_workspace",
            ("pattern", "cat"), ("replacement", "dog"),
            ("expected", new List<object?> { null }));

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        Assert.AreEqual("cat\n", fixture.TextOf("a.txt"));
    }

    [TestMethod]
    public async Task ReplaceInWorkspace_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "cat\n"));

        var result = await fixture.CallAsync(
            "replace_in_workspace",
            ("pattern", "cat"), ("replacement", "dog"),
            ("expected", new List<object?> { new Dictionary<string, object?> { ["path"] = "a.txt", ["version"] = 1L } }));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.AreEqual("cat\n", fixture.TextOf("a.txt"));
    }
}
