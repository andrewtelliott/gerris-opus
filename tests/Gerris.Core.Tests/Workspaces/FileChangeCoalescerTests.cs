using Gerris.Core.Paths;
using Gerris.Core.Workspaces;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-056: deterministic merge and classification rules for raw watcher events.</summary>
[TestClass]
public sealed class FileChangeCoalescerTests
{
    private static readonly DateTime Boundary = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    [DataRow("C,W,W", "new", "Created a", DisplayName = "create + writes = one creation")]
    [DataRow("W,C", "new", "Created a", DisplayName = "macOS order changed-then-created for a new file = creation")]
    [DataRow("W,W,W", "written", "Changed a", DisplayName = "writes = one change")]
    [DataRow("W,C,W,C", "written", "Changed a", DisplayName = "stale created flags on an old written file = change")]
    [DataRow("W,C", "untouched", "", DisplayName = "stale event, content unchanged = nothing")]
    [DataRow("C,W,D", "gone", "", DisplayName = "created then deleted = nothing")]
    [DataRow("D,C", "new", "Changed a", DisplayName = "deleted then recreated = replaced")]
    [DataRow("W,D", "gone", "Deleted a", DisplayName = "written then deleted = deleted")]
    [DataRow("D", "gone", "Deleted a", DisplayName = "deleted")]
    public void Drain_SinglePathSequences_YieldOneLogicalChange(string events, string diskState, string expected)
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        foreach (var e in events.Split(','))
        {
            coalescer.Add(new FileChange(e switch { "C" => FileChangeKind.Created, "W" => FileChangeKind.Changed, _ => FileChangeKind.Deleted }, P("a")));
        }

        Assert.AreEqual(expected, Describe(coalescer.Drain(Disk(("a", diskState)), Boundary)));
        Assert.IsTrue(coalescer.IsEmpty);
    }

    [TestMethod]
    public void Drain_RenameChainOfOldFile_CollapsesToOneRenameWithoutChange()
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        coalescer.Add(new FileChange(FileChangeKind.Changed, P("a"))); // stale macOS flags before a rename
        coalescer.Add(new FileChange(FileChangeKind.Created, P("a")));
        coalescer.Add(Rename("a", "b"));
        coalescer.Add(Rename("b", "c"));

        Assert.AreEqual("Renamed a->c", Describe(coalescer.Drain(Disk(("c", "untouched")), Boundary)));
    }

    [TestMethod]
    public void Drain_RenamedFileWrittenInBatch_ReportsRenameThenChange()
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        coalescer.Add(Rename("a", "b"));
        coalescer.Add(new FileChange(FileChangeKind.Changed, P("b")));

        Assert.AreEqual("Renamed a->b; Changed b", Describe(coalescer.Drain(Disk(("b", "written")), Boundary)));
    }

    [TestMethod]
    [DataRow("C,W", DisplayName = "reliable kinds (Linux/Windows)")]
    [DataRow("W,C", DisplayName = "macOS kinds")]
    public void Drain_WriteTempThenRename_IsACreationAtTheFinalPath(string tempEvents)
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        foreach (var e in tempEvents.Split(','))
        {
            coalescer.Add(new FileChange(e == "C" ? FileChangeKind.Created : FileChangeKind.Changed, P("tmp")));
        }

        coalescer.Add(Rename("tmp", "final"));

        Assert.AreEqual("Created final", Describe(coalescer.Drain(Disk(("final", "new")), Boundary)));
    }

    [TestMethod]
    public void Drain_RenamedThenDeleted_IsDeletionOfOriginalPath()
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        coalescer.Add(Rename("a", "b"));
        coalescer.Add(new FileChange(FileChangeKind.Deleted, P("b")));

        Assert.AreEqual("Deleted a", Describe(coalescer.Drain(Disk(), Boundary)));
    }

    [TestMethod]
    public void Drain_RenamedBackToOrigin_IsNothingOrOnlyAChange()
    {
        var plain = new FileChangeCoalescer(PathRules.Linux);
        plain.Add(Rename("a", "b"));
        plain.Add(Rename("b", "a"));
        Assert.AreEqual(string.Empty, Describe(plain.Drain(Disk(("a", "untouched")), Boundary)));

        var written = new FileChangeCoalescer(PathRules.Linux);
        written.Add(new FileChange(FileChangeKind.Changed, P("a")));
        written.Add(Rename("a", "b"));
        written.Add(Rename("b", "a"));
        Assert.AreEqual("Changed a", Describe(written.Drain(Disk(("a", "written")), Boundary)));
    }

    [TestMethod]
    public void Drain_RenameOntoKnownExistingFile_ReportsRenameAndChange()
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        coalescer.Add(new FileChange(FileChangeKind.Changed, P("target")));
        coalescer.Add(Rename("other", "target"));

        Assert.AreEqual("Renamed other->target; Changed target", Describe(coalescer.Drain(Disk(("target", "untouched")), Boundary)));
    }

    [TestMethod]
    public void Drain_CaseInsensitiveRules_MergeDifferentSpellings()
    {
        var coalescer = new FileChangeCoalescer(PathRules.MacOS);
        coalescer.Add(new FileChange(FileChangeKind.Created, P("Readme.md")));
        coalescer.Add(new FileChange(FileChangeKind.Changed, P("README.md")));

        Assert.AreEqual("Created Readme.md", Describe(coalescer.Drain(Disk(("Readme.md", "new")), Boundary)));
    }

    [TestMethod]
    public void Drain_Overflow_ReplacesBatchWithSingleRescan()
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        coalescer.Add(new FileChange(FileChangeKind.Created, P("a")));
        coalescer.Add(new FileChange(FileChangeKind.Rescan, WorkspacePath.Root));
        coalescer.Add(new FileChange(FileChangeKind.Changed, P("b")));

        Assert.AreEqual("Rescan ", Describe(coalescer.Drain(Disk(), Boundary)));
        Assert.AreEqual(string.Empty, Describe(coalescer.Drain(Disk(), Boundary)));
    }

    [TestMethod]
    public void Drain_ManyPaths_PreservesFirstSeenOrder()
    {
        var coalescer = new FileChangeCoalescer(PathRules.Linux);
        coalescer.Add(new FileChange(FileChangeKind.Changed, P("z")));
        coalescer.Add(new FileChange(FileChangeKind.Created, P("a")));
        coalescer.Add(new FileChange(FileChangeKind.Changed, P("z")));
        coalescer.Add(new FileChange(FileChangeKind.Deleted, P("m")));

        Assert.AreEqual("Changed z; Created a; Deleted m", Describe(coalescer.Drain(Disk(("z", "written"), ("a", "new")), Boundary)));
    }

    /// <summary>Fake disk: "new" = born after the boundary, "written" = old but modified after it, "untouched" = old, unchanged; others missing.</summary>
    private static Func<WorkspacePath, FileProbe> Disk(params (string Path, string State)[] files) => path =>
    {
        var state = files.FirstOrDefault(f => string.Equals(f.Path, path.Value, StringComparison.OrdinalIgnoreCase)).State;
        return state switch
        {
            "new" => new FileProbe(true, Boundary.AddSeconds(1), Boundary.AddSeconds(1)),
            "written" => new FileProbe(true, Boundary.AddHours(-1), Boundary.AddSeconds(1)),
            "untouched" => new FileProbe(true, Boundary.AddHours(-1), Boundary.AddHours(-1)),
            _ => FileProbe.Missing,
        };
    };

    private static FileChange Rename(string from, string to) => new(FileChangeKind.Renamed, P(to), P(from));

    private static WorkspacePath P(string path) => WorkspacePath.Parse(path, PathRules.Linux);

    private static string Describe(IReadOnlyList<FileChange> changes) =>
        string.Join("; ", changes.Select(c => c.Kind == FileChangeKind.Renamed ? $"Renamed {c.OldPath!.Value.Value}->{c.Path.Value}" : $"{c.Kind} {c.Path.Value}"));
}
