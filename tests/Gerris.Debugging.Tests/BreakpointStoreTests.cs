using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-165: add/remove/enable/disable breakpoints keyed by canonical path and line; no duplicates.
/// </summary>
[TestClass]
public sealed class BreakpointStoreTests
{
    private const string Main = "/work/main.c";
    private const string Util = "/work/util.c";

    [TestMethod]
    public void Add_KeepsBreakpointsByFileAndLine()
    {
        var store = new BreakpointStore(PathRules.Linux);

        var util = store.Add(Util, 14);
        var late = store.Add(Main, 9, condition: "i == 2", hitCondition: "5", logMessage: "i={i}");
        var early = store.Add(Main, 3, enabled: false);

        Assert.IsTrue(util.IsSuccess, util.ToString());
        Assert.IsTrue(late.IsSuccess, late.ToString());
        Assert.IsTrue(early.IsSuccess, early.ToString());
        Assert.AreEqual(3, store.Count);
        CollectionAssert.AreEqual(
            new[] { (Main, 3), (Main, 9), (Util, 14) },
            store.List().Select(b => (b.Path, b.Line)).ToArray());
        var conditional = store.Find(Main, 9)!;
        Assert.IsTrue(conditional.Enabled);
        Assert.AreEqual("i == 2", conditional.Condition);
        Assert.AreEqual("5", conditional.HitCondition);
        Assert.AreEqual("i={i}", conditional.LogMessage);
        Assert.IsFalse(store.Find(Main, 3)!.Enabled);
        Assert.IsNull(store.Find(Main, 4));
        CollectionAssert.AreEqual(new[] { 3, 9 }, store.InFile(Main).Select(b => b.Line).ToArray());
        Assert.IsEmpty(store.InFile("/work/other.c"));
    }

    [TestMethod]
    public void Add_LineThatAlreadyHasABreakpoint_IsRejectedAndKeepsTheFirst()
    {
        var store = new BreakpointStore(PathRules.Linux);
        var changes = new List<BreakpointStoreChange>();
        store.Changed += changes.Add;
        store.Add(Main, 9, condition: "i == 2");

        var again = store.Add(Main, 9, logMessage: "replaced");
        var disabledCopy = store.Add(Main, 9, enabled: false);

        Assert.AreEqual(ErrorCodes.AlreadyExists, again.Error!.Code);
        Assert.AreEqual(Main, again.Error.Details!["path"]);
        Assert.AreEqual("9", again.Error.Details["line"]);
        Assert.AreEqual(ErrorCodes.AlreadyExists, disabledCopy.Error!.Code);
        Assert.AreEqual(1, store.Count);
        var kept = store.List().Single();
        Assert.AreEqual("i == 2", kept.Condition);
        Assert.IsNull(kept.LogMessage);
        Assert.IsTrue(kept.Enabled);
        Assert.HasCount(1, changes);
    }

    [TestMethod]
    public void Add_PathSpelledDifferently_IsTheSameFileWhereTheFileSystemSaysSo()
    {
        // APFS: letter case and Unicode normalization do not distinguish files.
        var mac = new BreakpointStore(PathRules.MacOS);
        mac.Add("/Work/Main.c", 3);
        var sameLine = mac.Add("/work/MAIN.C", 3);
        var otherLine = mac.Add("/WORK/main.c", 9);
        mac.Add("/Work/cafe\u0301.c", 1);
        var composed = mac.Add("/work/CAF\u00C9.c", 1);

        Assert.AreEqual(ErrorCodes.AlreadyExists, sameLine.Error!.Code);
        Assert.AreEqual(ErrorCodes.AlreadyExists, composed.Error!.Code);
        // One file has one spelling: the one its first breakpoint came with.
        Assert.AreEqual("/Work/Main.c", otherLine.Value.Path);
        Assert.AreEqual(mac.Find("/work/main.c", 3)!.FileKey, otherLine.Value.FileKey);
        CollectionAssert.AreEqual(new[] { 3, 9 }, mac.InFile("/work/main.C").Select(b => b.Line).ToArray());
        Assert.AreEqual(3, mac.Count);
        Assert.IsTrue(mac.SetEnabled("/WORK/MAIN.C", 3, false).IsSuccess);
        Assert.IsTrue(mac.Remove("/work/main.c", 9).IsSuccess);

        // A case-sensitive file system: two files.
        var linux = new BreakpointStore(PathRules.Linux);
        linux.Add("/Work/Main.c", 3);
        var differentFile = linux.Add("/work/main.c", 3);

        Assert.IsTrue(differentFile.IsSuccess, differentFile.ToString());
        Assert.AreEqual(2, linux.Count);
        Assert.HasCount(1, linux.InFile("/work/main.c"));
    }

    [TestMethod]
    public void Add_PathIsNormalizedBeforeItIsCompared()
    {
        var unix = new BreakpointStore(PathRules.Linux);
        var first = unix.Add("/work/sub/../main.c", 3);
        var same = unix.Add("/work//./main.c", 3);

        Assert.AreEqual(Main, first.Value.Path);
        Assert.AreEqual(ErrorCodes.AlreadyExists, same.Error!.Code);

        var windows = new BreakpointStore(PathRules.Windows);
        var drive = windows.Add("c:/src/app/../Main.cs", 7);
        var sameOnWindows = windows.Add(@"C:\SRC\main.cs", 7);
        var extended = windows.Add(@"\\?\C:\Src\.\MAIN.CS", 8);

        Assert.AreEqual(@"C:\src\Main.cs", drive.Value.Path);
        Assert.AreEqual(ErrorCodes.AlreadyExists, sameOnWindows.Error!.Code);
        Assert.AreEqual(@"C:\src\Main.cs", extended.Value.Path);
        Assert.AreEqual(2, windows.Count);
    }

    [TestMethod]
    public void Remove_DropsOnlyThatBreakpoint()
    {
        var store = new BreakpointStore(PathRules.MacOS);
        store.Add("/Work/Main.c", 3);
        store.Add("/Work/Main.c", 9);

        var removed = store.Remove("/work/main.c", 3);
        var again = store.Remove("/work/main.c", 3);
        var never = store.Remove(Util, 1);

        Assert.AreEqual(3, removed.Value.Line);
        Assert.AreEqual("/Work/Main.c", removed.Value.Path);
        Assert.AreEqual(ErrorCodes.NotFound, again.Error!.Code);
        Assert.AreEqual("3", again.Error.Details!["line"]);
        Assert.AreEqual(ErrorCodes.NotFound, never.Error!.Code);
        CollectionAssert.AreEqual(new[] { 9 }, store.List().Select(b => b.Line).ToArray());

        // Once a file has no breakpoints left, its next breakpoint brings its own spelling.
        store.Remove("/work/main.c", 9);
        var fresh = store.Add("/work/main.c", 3);

        Assert.AreEqual("/work/main.c", fresh.Value.Path);
        Assert.AreEqual(1, store.Count);
    }

    [TestMethod]
    public void SetEnabled_DisablesAndEnablesWithoutRemoving()
    {
        var store = new BreakpointStore(PathRules.Linux);
        var changes = new List<BreakpointStoreChange>();
        store.Add(Main, 3, condition: "i == 2");
        store.Changed += changes.Add;

        var disabled = store.SetEnabled(Main, 3, false);
        var listedWhileDisabled = store.List().Single();
        var unchanged = store.SetEnabled(Main, 3, false);
        var enabled = store.SetEnabled(Main, 3, true);
        var missing = store.SetEnabled(Main, 4, false);

        Assert.IsFalse(disabled.Value.Enabled);
        Assert.IsFalse(listedWhileDisabled.Enabled);
        Assert.AreEqual("i == 2", listedWhileDisabled.Condition);
        Assert.IsFalse(unchanged.Value.Enabled);
        Assert.IsTrue(enabled.Value.Enabled);
        Assert.IsTrue(store.Find(Main, 3)!.Enabled);
        Assert.AreEqual(ErrorCodes.NotFound, missing.Error!.Code);
        Assert.AreEqual(1, store.Count);
        // Setting the value it already has is not a change.
        CollectionAssert.AreEqual(new[] { false, true }, changes.Select(c => c.Breakpoint.Enabled).ToArray());
    }

    [TestMethod]
    public void SetConditions_ReplacesAndClearsConditionHitConditionAndLogMessage()
    {
        var store = new BreakpointStore(PathRules.Linux);
        var changes = new List<BreakpointStoreChange>();
        store.Add(Main, 3, condition: "old", enabled: false);
        store.Changed += changes.Add;

        var set = store.SetConditions(Main, 3, "i == 2", "5", "i={i}");
        var same = store.SetConditions(Main, 3, "i == 2", "5", "i={i}");
        var cleared = store.SetConditions(Main, 3, null, "   ", string.Empty);
        var missing = store.SetConditions(Util, 3, "a", null, null);

        Assert.AreEqual("i == 2", set.Value.Condition);
        Assert.AreEqual("5", set.Value.HitCondition);
        Assert.AreEqual("i={i}", set.Value.LogMessage);
        Assert.IsFalse(set.Value.Enabled);
        Assert.AreEqual(set.Value, same.Value);
        // Blank expressions are no expressions.
        Assert.IsNull(cleared.Value.Condition);
        Assert.IsNull(cleared.Value.HitCondition);
        Assert.IsNull(cleared.Value.LogMessage);
        Assert.AreEqual(cleared.Value, store.Find(Main, 3));
        Assert.AreEqual(ErrorCodes.NotFound, missing.Error!.Code);
        Assert.HasCount(2, changes);
    }

    [TestMethod]
    [DataRow("main.c", 3, "invalid_path")]
    [DataRow("", 3, "invalid_path")]
    [DataRow("/", 3, "invalid_path")]
    [DataRow("/work/main.c", 0, "invalid_line")]
    [DataRow("/work/main.c", -1, "invalid_line")]
    public void EveryOperation_LocationThatIsNotAFileLine_IsRejected(string path, int line, string reason)
    {
        var store = new BreakpointStore(PathRules.Linux);
        var changes = new List<BreakpointStoreChange>();
        store.Changed += changes.Add;

        var results = new[]
        {
            store.Add(path, line),
            store.Remove(path, line),
            store.SetEnabled(path, line, false),
            store.SetConditions(path, line, "a", null, null),
        };

        foreach (var result in results)
        {
            Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
            Assert.AreEqual(reason, result.Error.Details!["reason"]);
        }

        Assert.IsNull(store.Find(path, line));
        Assert.IsEmpty(store.InFile(path));
        Assert.AreEqual(0, store.Count);
        Assert.IsEmpty(changes);
    }

    [TestMethod]
    public void Changed_ReportsEveryChangeInOrder_AfterTheStoreHasIt()
    {
        var store = new BreakpointStore(PathRules.Linux);
        var changes = new List<BreakpointStoreChange>();
        var counts = new List<int>();
        var found = new List<StoredBreakpoint?>();
        store.Changed += change =>
        {
            // A handler sees the store as the change left it.
            changes.Add(change);
            counts.Add(store.Count);
            found.Add(store.Find(change.Breakpoint.Path, change.Breakpoint.Line));
        };

        store.Add(Main, 3);
        store.SetEnabled(Main, 3, false);
        store.SetConditions(Main, 3, "i == 2", null, null);
        store.Remove(Main, 3);

        CollectionAssert.AreEqual(
            new[] { BreakpointStoreChangeKind.Added, BreakpointStoreChangeKind.Changed, BreakpointStoreChangeKind.Changed, BreakpointStoreChangeKind.Removed },
            changes.Select(c => c.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 1, 1, 0 }, counts);
        Assert.IsTrue(changes[0].Breakpoint.Enabled);
        Assert.IsFalse(changes[1].Breakpoint.Enabled);
        Assert.AreEqual("i == 2", changes[2].Breakpoint.Condition);
        // A removal reports the breakpoint as it last was.
        Assert.AreEqual(changes[2].Breakpoint, changes[3].Breakpoint);
        Assert.AreEqual(changes[0].Breakpoint, found[0]);
        Assert.AreEqual(changes[2].Breakpoint, found[2]);
        Assert.IsNull(found[3]);
    }

    [TestMethod]
    public void ConcurrentCallers_EachLineIsAddedAndRemovedOnce()
    {
        const int Lines = 500;
        var store = new BreakpointStore(PathRules.MacOS);

        // Not synchronized on purpose: the store raises its changes one at a time.
        var changes = new List<BreakpointStoreChange>();
        store.Changed += changes.Add;
        var added = 0;
        var removed = 0;

        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
        {
            var path = worker % 2 == 0 ? "/work/main.c" : "/WORK/MAIN.C";
            for (var line = 1; line <= Lines; line++)
            {
                if (store.Add(path, line).IsSuccess)
                {
                    Interlocked.Increment(ref added);
                }
            }
        });
        var linesAfterAdding = store.List().Select(b => b.Line).ToArray();
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
        {
            var path = worker % 2 == 0 ? "/WORK/main.c" : "/work/MAIN.c";
            for (var line = 1; line <= Lines; line++)
            {
                if (store.Remove(path, line).IsSuccess)
                {
                    Interlocked.Increment(ref removed);
                }
            }
        });

        Assert.AreEqual(Lines, added);
        CollectionAssert.AreEqual(Enumerable.Range(1, Lines).ToArray(), linesAfterAdding);
        Assert.AreEqual(Lines, removed);
        Assert.AreEqual(0, store.Count);
        Assert.IsEmpty(store.List());
        Assert.HasCount(2 * Lines, changes);
        Assert.AreEqual(Lines, changes.Count(c => c.Kind == BreakpointStoreChangeKind.Added));
    }

    [TestMethod]
    public void Add_BeyondTheLimit_IsRejectedUntilABreakpointIsRemoved()
    {
        var store = new BreakpointStore(PathRules.Linux);
        for (var line = 1; line <= BreakpointStore.MaxBreakpoints; line++)
        {
            store.Add(Main, line);
        }

        var beyond = store.Add(Util, 1);
        store.Remove(Main, 1);
        var afterRemoval = store.Add(Util, 1);

        Assert.AreEqual(ErrorCodes.LimitExceeded, beyond.Error!.Code);
        Assert.AreEqual("10000", beyond.Error.Details!["limit"]);
        Assert.IsTrue(afterRemoval.IsSuccess, afterRemoval.ToString());
        Assert.AreEqual(BreakpointStore.MaxBreakpoints, store.Count);
    }
}
