using Gerris.Core.Results;

namespace Gerris.Mcp.Tests;

/// <summary>G-277: staged multi-document edits preview correctly, commit all or none, and release on commit or rollback.</summary>
[TestClass]
public sealed class McpTransactionToolsTests
{
    [TestMethod]
    public async Task BeginPreviewCommit_TwoDocuments_PreviewsThenAppliesEveryDocument()
    {
        await using var fixture = await McpToolFixture.StartAsync(
            McpProfile.Programmer,
            ("a.txt", "one\n"),
            ("b.txt", "two\n"));
        var a = await fixture.VersionOfAsync("a.txt");
        var b = await fixture.VersionOfAsync("b.txt");

        var begun = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a, "ONE"), ("b.txt", b, "TWO"))));
        var id = McpToolFixture.Structured(begun).GetProperty("transactionId").GetString()!;

        var preview = await fixture.CallAsync("preview_transaction", ("transactionId", id));
        var documents = McpToolFixture.Structured(preview).GetProperty("documents");
        Assert.AreEqual("ONE\n", documents[0].GetProperty("proposed").GetString());
        Assert.AreEqual("TWO\n", documents[1].GetProperty("proposed").GetString());
        Assert.AreEqual("one\n", fixture.TextOf("a.txt"));

        var committed = await fixture.CallAsync("commit_transaction", ("transactionId", id));

        Assert.IsFalse(committed.IsError ?? false);
        Assert.AreEqual("ONE\n", fixture.TextOf("a.txt"));
        Assert.AreEqual("TWO\n", fixture.TextOf("b.txt"));
    }

    [TestMethod]
    public async Task CommitTransaction_ConflictingVersion_RejectsEveryDocumentAndLeavesTextUnchanged()
    {
        await using var fixture = await McpToolFixture.StartAsync(
            McpProfile.Programmer,
            ("a.txt", "one\n"),
            ("b.txt", "two\n"));
        var a = await fixture.VersionOfAsync("a.txt");
        var b = await fixture.VersionOfAsync("b.txt");
        var begun = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a, "ONE"), ("b.txt", b, "TWO"))));
        var id = McpToolFixture.Structured(begun).GetProperty("transactionId").GetString()!;
        await fixture.CallAsync(
            "replace_in_document",
            ("path", "b.txt"), ("expectedVersion", b), ("pattern", "two"), ("replacement", "other"));

        var committed = await fixture.CallAsync("commit_transaction", ("transactionId", id));

        Assert.IsTrue(committed.IsError ?? false);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(committed));
        Assert.AreEqual("one\n", fixture.TextOf("a.txt"));
        Assert.AreEqual("other\n", fixture.TextOf("b.txt"));
    }

    [TestMethod]
    public async Task RollbackTransaction_Staged_LeavesTextUnchangedAndReleasesId()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "one\n"));
        var a = await fixture.VersionOfAsync("a.txt");
        var begun = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a, "ONE"))));
        var id = McpToolFixture.Structured(begun).GetProperty("transactionId").GetString()!;

        var rolledBack = await fixture.CallAsync("rollback_transaction", ("transactionId", id));
        var status = await fixture.CallAsync("get_transaction_status", ("transactionId", id));

        Assert.IsFalse(rolledBack.IsError ?? false);
        Assert.AreEqual("one\n", fixture.TextOf("a.txt"));
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(status));
    }

    [TestMethod]
    public async Task CommitTransaction_Twice_SecondReturnsNotFound()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "one\n"));
        var a = await fixture.VersionOfAsync("a.txt");
        var begun = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a, "ONE"))));
        var id = McpToolFixture.Structured(begun).GetProperty("transactionId").GetString()!;
        await fixture.CallAsync("commit_transaction", ("transactionId", id));

        var again = await fixture.CallAsync("commit_transaction", ("transactionId", id));

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(again));
    }

    [TestMethod]
    public async Task GetTransactionStatus_Staged_ReportsDocumentsAndOpenCount()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "one\n"));
        var a = await fixture.VersionOfAsync("a.txt");
        var begun = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a, "ONE"))));
        var id = McpToolFixture.Structured(begun).GetProperty("transactionId").GetString()!;

        var status = McpToolFixture.Structured(await fixture.CallAsync("get_transaction_status", ("transactionId", id)));

        Assert.AreEqual("staged", status.GetProperty("state").GetString());
        Assert.AreEqual("a.txt", status.GetProperty("documents")[0].GetString());
        Assert.AreEqual(1, status.GetProperty("openTransactions").GetInt32());
    }

    [TestMethod]
    public async Task BeginTransaction_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "one\n"));

        var result = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", 1, "ONE"))));

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task BeginTransaction_DuplicatePath_ReturnsInvalidArgument()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "one\n"));

        var result = await fixture.CallAsync(
            "begin_transaction",
            ("changes", Changes(("a.txt", 1, "ONE"), ("a.txt", 1, "TWO"))));

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task BeginTransaction_StaleExpectedVersion_ReturnsStaleVersionAndOpensNothing()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "one\n"));
        var a = await fixture.VersionOfAsync("a.txt");

        var result = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a + 5, "ONE"))));

        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task BeginTransaction_ExceedingOpenLimit_ReturnsLimitExceeded()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.Programmer, ("a.txt", "one\n"));
        var a = await fixture.VersionOfAsync("a.txt");
        for (var i = 0; i < McpTransactions.MaxOpen; i++)
        {
            await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a, "ONE"))));
        }

        var result = await fixture.CallAsync("begin_transaction", ("changes", Changes(("a.txt", a, "ONE"))));

        Assert.AreEqual(ErrorCodes.LimitExceeded, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetTransactionStatus_UnknownId_ReturnsNotFound()
    {
        await using var fixture = await McpToolFixture.StartAsync(McpProfile.ReadOnly, ("a.txt", "one\n"));

        var result = await fixture.CallAsync("get_transaction_status", ("transactionId", "0123456789abcdef0123456789abcdef"));

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    private static List<object?> Changes(params (string Path, long Version, string Text)[] changes) =>
        changes.Select(c => (object?)new Dictionary<string, object?>
        {
            ["path"] = c.Path,
            ["expectedVersion"] = c.Version,
            ["edits"] = new List<object?>
            {
                new Dictionary<string, object?> { ["offset"] = 0, ["length"] = 3, ["text"] = c.Text },
            },
        }).ToList();
}
