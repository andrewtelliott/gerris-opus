using System.Text;
using Gerris.Core.Results;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>G-225: porcelain v2 <c>-z</c> records become typed status entries; malformed output is an error result.</summary>
[TestClass]
public sealed class GitStatusParserTests
{
    private const string Oid = "93974d707b3a4c520e5786eb3f15b4b2121b0e10";
    private const string HashA = "5626abf0f72e58d7a153368ba57db4c673c0e171";
    private const string HashB = "814f4a422927b82f5f8a43f8fab6d3839e3983f2";
    private const string HashC = "83db48f84ec878fbfb30b46d16630e944e34f205";
    private const string Changed = $"N... 100644 100644 100644 {HashA} {HashB}";

    [TestMethod]
    public void Parse_EmptyOutput_IsCleanStatusWithoutBranch()
    {
        var status = GitStatusParser.Parse(string.Empty).Value;

        Assert.IsEmpty(status.Entries);
        Assert.AreEqual(new GitBranchStatus(null, null, null, null, null), status.Branch);
    }

    [TestMethod]
    public void Parse_BranchHeadersWithUpstream_ReportsOidHeadUpstreamAndCounts()
    {
        var status = GitStatusParser.Parse(Records(
            $"# branch.oid {Oid}",
            "# branch.head feature/x",
            "# branch.upstream origin/feature/x",
            "# branch.ab +12 -3")).Value;

        Assert.AreEqual(new GitBranchStatus(Oid, "feature/x", "origin/feature/x", 12, 3), status.Branch);
        Assert.IsEmpty(status.Entries);
    }

    [TestMethod]
    public void Parse_DetachedHead_HasNoHeadName()
    {
        var status = GitStatusParser.Parse(Records($"# branch.oid {Oid}", "# branch.head (detached)")).Value;

        Assert.AreEqual(new GitBranchStatus(Oid, null, null, null, null), status.Branch);
    }

    [TestMethod]
    public void Parse_InitialCommitAndGoneUpstream_HasNoOidAndNoCounts()
    {
        var status = GitStatusParser.Parse(Records("# branch.oid (initial)", "# branch.head main", "# branch.upstream origin/main")).Value;

        Assert.AreEqual(new GitBranchStatus(null, "main", "origin/main", null, null), status.Branch);
    }

    [TestMethod]
    public void Parse_UnknownHeader_IsIgnored()
    {
        var status = GitStatusParser.Parse(Records("# stash 3", "# branch.head main", "? a.txt")).Value;

        Assert.AreEqual("main", status.Branch.Head);
        CollectionAssert.AreEqual(new[] { new GitStatusEntry(GitStatusEntryKind.Untracked, "a.txt") }, status.Entries.ToArray());
    }

    [TestMethod]
    public void Parse_ChangedEntries_MapIndexAndWorktreeStates()
    {
        var status = GitStatusParser.Parse(Records(
            $"1 M. {Changed} staged.txt",
            $"1 .M {Changed} unstaged.txt",
            $"1 MM {Changed} both.txt",
            $"1 A. {Changed} added.txt",
            $"1 .D {Changed} gone.txt",
            $"1 D. {Changed} removed.txt",
            $"1 .A {Changed} intent.txt",
            $"1 T. {Changed} link")).Value;

        CollectionAssert.AreEqual(
            new[]
            {
                new GitStatusEntry(GitStatusEntryKind.Changed, "staged.txt", GitFileState.Modified, GitFileState.Unmodified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "unstaged.txt", GitFileState.Unmodified, GitFileState.Modified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "both.txt", GitFileState.Modified, GitFileState.Modified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "added.txt", GitFileState.Added, GitFileState.Unmodified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "gone.txt", GitFileState.Unmodified, GitFileState.Deleted),
                new GitStatusEntry(GitStatusEntryKind.Changed, "removed.txt", GitFileState.Deleted, GitFileState.Unmodified),
                new GitStatusEntry(GitStatusEntryKind.Changed, "intent.txt", GitFileState.Unmodified, GitFileState.Added),
                new GitStatusEntry(GitStatusEntryKind.Changed, "link", GitFileState.TypeChanged, GitFileState.Unmodified),
            },
            status.Entries.ToArray());
        CollectionAssert.AreEqual(
            new[] { true, false, true, true, false, true, false, true },
            status.Entries.Select(e => e.IsStaged).ToArray());
        CollectionAssert.AreEqual(
            new[] { false, true, true, false, true, false, true, false },
            status.Entries.Select(e => e.IsUnstaged).ToArray());
    }

    [TestMethod]
    public void Parse_PathsWithSpacesAndUnicode_AreKeptVerbatim()
    {
        var status = GitStatusParser.Parse(Records(
            $"1 .M {Changed} dir with space/two  spaces.txt",
            $"1 A. {Changed} 日本語 メモ.txt",
            "? notes/new file.txt",
            "? 🦀.txt",
            "!  leading space.log")).Value;

        CollectionAssert.AreEqual(
            new[] { "dir with space/two  spaces.txt", "日本語 メモ.txt", "notes/new file.txt", "🦀.txt", " leading space.log" },
            status.Entries.Select(e => e.Path).ToArray());
        CollectionAssert.AreEqual(
            new[]
            {
                GitStatusEntryKind.Changed, GitStatusEntryKind.Changed, GitStatusEntryKind.Untracked, GitStatusEntryKind.Untracked,
                GitStatusEntryKind.Ignored,
            },
            status.Entries.Select(e => e.Kind).ToArray());
        Assert.IsFalse(status.Entries[2].IsStaged || status.Entries[2].IsUnstaged || status.Entries[4].IsStaged);
    }

    [TestMethod]
    public void Parse_Utf8Bytes_DecodesMultiByteNames()
    {
        var bytes = Encoding.UTF8.GetBytes(Records("# branch.head main", "? 日本語/🦀 crab.txt"));

        var status = GitStatusParser.Parse(bytes).Value;

        Assert.AreEqual("日本語/🦀 crab.txt", status.Entries.Single().Path);
    }

    [TestMethod]
    public void Parse_RenameAcrossDirectories_TakesOriginalPathFromNextField()
    {
        var status = GitStatusParser.Parse(Records(
            $"2 R. N... 100644 100644 100644 {HashC} {HashC} R100 new dir/renamed name.txt",
            "old dir/name.txt",
            $"2 RM N... 100644 100644 100644 {HashA} {HashB} R87 b.txt",
            "a.txt",
            $"2 C. N... 100644 100644 100644 {HashA} {HashA} C75 copy.txt",
            "1 looks like a record.txt",
            "? after.txt")).Value;

        CollectionAssert.AreEqual(
            new[]
            {
                new GitStatusEntry(
                    GitStatusEntryKind.RenamedOrCopied, "new dir/renamed name.txt", GitFileState.Renamed, GitFileState.Unmodified,
                    "old dir/name.txt", 100),
                new GitStatusEntry(GitStatusEntryKind.RenamedOrCopied, "b.txt", GitFileState.Renamed, GitFileState.Modified, "a.txt", 87),
                new GitStatusEntry(
                    GitStatusEntryKind.RenamedOrCopied, "copy.txt", GitFileState.Copied, GitFileState.Unmodified,
                    "1 looks like a record.txt", 75),
                new GitStatusEntry(GitStatusEntryKind.Untracked, "after.txt"),
            },
            status.Entries.ToArray());
        Assert.IsTrue(status.Entries[0].IsStaged);
        Assert.IsFalse(status.Entries[0].IsUnstaged);
        Assert.IsTrue(status.Entries[1].IsUnstaged);
    }

    [TestMethod]
    [DataRow("UU", GitFileState.Unmerged, GitFileState.Unmerged)]
    [DataRow("AA", GitFileState.Added, GitFileState.Added)]
    [DataRow("DD", GitFileState.Deleted, GitFileState.Deleted)]
    [DataRow("AU", GitFileState.Added, GitFileState.Unmerged)]
    [DataRow("UA", GitFileState.Unmerged, GitFileState.Added)]
    [DataRow("DU", GitFileState.Deleted, GitFileState.Unmerged)]
    [DataRow("UD", GitFileState.Unmerged, GitFileState.Deleted)]
    public void Parse_UnmergedEntry_ReportsBothConflictSides(string xy, GitFileState ours, GitFileState theirs)
    {
        var status = GitStatusParser.Parse(Records(
            $"u {xy} N... 100644 100644 100644 100644 {HashA} {HashB} {HashC} src/conflicted file.cs")).Value;

        var entry = status.Entries.Single();
        Assert.AreEqual(new GitStatusEntry(GitStatusEntryKind.Unmerged, "src/conflicted file.cs", ours, theirs), entry);
        Assert.IsFalse(entry.IsStaged || entry.IsUnstaged, "A conflict is neither staged nor an ordinary unstaged change.");
    }

    [TestMethod]
    [DataRow("? a.txt", "unterminated_record", DisplayName = "no terminating NUL")]
    [DataRow("? a.txt|? b", "unterminated_record", DisplayName = "truncated after a complete record")]
    [DataRow("? a.txt||", "unknown_record", DisplayName = "empty record")]
    [DataRow("X foo|", "unknown_record", DisplayName = "unknown record type")]
    [DataRow("1|", "unknown_record", DisplayName = "type without fields")]
    [DataRow("## main|", "unknown_record", DisplayName = "porcelain v1 header")]
    [DataRow($"1 M. {Changed}|", "invalid_entry", DisplayName = "changed entry without path")]
    [DataRow($"1 M. {Changed} |", "invalid_entry", DisplayName = "changed entry with empty path")]
    [DataRow($"1 MQ {Changed} a.txt|", "invalid_entry", DisplayName = "unknown state letter")]
    [DataRow($"1 M {Changed} a.txt|", "invalid_entry", DisplayName = "one-letter XY")]
    [DataRow($"2 R. {Changed} R100|old.txt|", "invalid_entry", DisplayName = "rename without path")]
    [DataRow($"2 R. {Changed} X100 new.txt|old.txt|", "invalid_entry", DisplayName = "rename score with unknown letter")]
    [DataRow($"2 R. {Changed} R new.txt|old.txt|", "invalid_entry", DisplayName = "rename score without number")]
    [DataRow($"2 R. {Changed} R1x new.txt|old.txt|", "invalid_entry", DisplayName = "rename score not numeric")]
    [DataRow($"2 R. {Changed} R101 new.txt|old.txt|", "invalid_entry", DisplayName = "rename score above 100")]
    [DataRow($"2 R. {Changed} R100 new.txt|", "missing_original_path", DisplayName = "rename without original path")]
    [DataRow($"2 R. {Changed} R100 new.txt||", "missing_original_path", DisplayName = "rename with empty original path")]
    [DataRow($"u UU N... 100644 100644 100644 100644 {HashA} {HashB} a.txt|", "invalid_entry", DisplayName = "unmerged entry missing a hash")]
    [DataRow("# branch.ab +1|", "invalid_header", DisplayName = "ahead without behind")]
    [DataRow("# branch.ab 1 -2|", "invalid_header", DisplayName = "ahead without sign")]
    [DataRow("# branch.ab +1 -x|", "invalid_header", DisplayName = "behind not numeric")]
    [DataRow("# branch.ab +99999999999 -0|", "invalid_header", DisplayName = "ahead overflows")]
    public void Parse_MalformedOutput_ReturnsProviderFailureWithReason(string output, string reason)
    {
        // '|' stands for NUL: control characters in data rows break test identifiers and reports.
        var result = GitStatusParser.Parse(output.Replace('|', '\0'));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual(reason, result.Error!.Details!["reason"]);
    }

    [TestMethod]
    public void Parse_MalformedHugeRecord_ReportsBoundedPreview()
    {
        var result = GitStatusParser.Parse("X " + new string('a', 10_000) + "\0");

        Assert.IsFalse(result.IsSuccess);
        Assert.IsLessThan(100, result.Error!.Details!["record"].Length);
    }

    private static string Records(params string[] records) => string.Concat(records.Select(r => r + "\0"));
}
