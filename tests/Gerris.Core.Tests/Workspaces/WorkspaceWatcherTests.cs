using System.Collections.Concurrent;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-056: the real OS watcher (FSEvents on macOS) delivers coalesced logical changes.</summary>
[TestClass]
public sealed class WorkspaceWatcherTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(700);

    [TestMethod]
    [TestCategory("Integration")]
    public void Watcher_CreateChangeRenameDelete_EachObservedOnceLogically()
    {
        using var fixture = Fixture.Start();

        File.WriteAllText(fixture.Path("a.txt"), "1");
        File.AppendAllText(fixture.Path("a.txt"), "2");
        Assert.AreEqual("Created a.txt", fixture.NextLogical());

        File.AppendAllText(fixture.Path("a.txt"), "3");
        File.AppendAllText(fixture.Path("a.txt"), "4");
        Assert.AreEqual("Changed a.txt", fixture.NextLogical());

        File.Move(fixture.Path("a.txt"), fixture.Path("b.txt"));
        Assert.AreEqual("Renamed a.txt->b.txt", fixture.NextLogical());

        File.Delete(fixture.Path("b.txt"));
        Assert.AreEqual("Deleted b.txt", fixture.NextLogical());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Watcher_BurstOfWrites_CoalescesIntoOneChange()
    {
        // maxDelay far above the burst, so only a quiet gap can end a batch: each extra batch needs one full Quiet interval.
        using var fixture = Fixture.Start(maxDelay: TimeSpan.FromSeconds(30));
        File.WriteAllText(fixture.Path("burst.log"), string.Empty);
        Assert.AreEqual("Created burst.log", fixture.NextLogical());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            File.AppendAllText(fixture.Path("burst.log"), $"line {i}\n");
        }

        var elapsed = stopwatch.Elapsed;
        var batches = fixture.NextBatches();
        Assert.IsNotEmpty(batches);
        foreach (var batch in batches)
        {
            Assert.AreEqual("Changed burst.log", batch);
        }

        var maxBatches = 1 + (int)(elapsed / Quiet);
        Assert.IsLessThanOrEqualTo(maxBatches, batches.Count, "A batch can only end after a quiet gap, so the writes allow at most one batch per Quiet interval.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Watcher_ContinuousWrites_StillFlushWithinMaxDelay()
    {
        using var fixture = Fixture.Start(maxDelay: TimeSpan.FromMilliseconds(500));
        File.WriteAllText(fixture.Path("stream.log"), string.Empty);
        Assert.AreEqual("Created stream.log", fixture.NextLogical());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (fixture.BatchCount == 1 && stopwatch.Elapsed < TimeSpan.FromSeconds(5))
        {
            File.AppendAllText(fixture.Path("stream.log"), "x"); // every 20 ms: never quiet for 150 ms
            Thread.Sleep(20);
        }

        Assert.AreEqual(2, fixture.BatchCount, "A batch must flush despite continuous writes.");
        Assert.IsLessThan(TimeSpan.FromSeconds(3), stopwatch.Elapsed);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Dispose_StopsDeliveryAndIsIdempotent()
    {
        var fixture = Fixture.Start();
        File.WriteAllText(fixture.Path("before.txt"), "x");
        Assert.AreEqual("Created before.txt", fixture.NextLogical());

        fixture.Watcher.Dispose();
        fixture.Watcher.Dispose();
        File.WriteAllText(fixture.Path("after.txt"), "x");
        Thread.Sleep(Settle);

        Assert.AreEqual(1, fixture.BatchCount, "Nothing may be delivered after Dispose.");
        fixture.Dispose();
    }

    [TestMethod]
    public void Constructor_RootDeletedMeanwhile_ThrowsWithoutLeavingATimerBehind()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        var root = WorkspaceRoot.Open(temp.PathOf("proj")).Value;
        Directory.Delete(temp.PathOf("proj"));
        var time = new CountingTimeProvider();

        Assert.ThrowsExactly<ArgumentException>(() => new WorkspaceWatcher(root, time: time));

        Assert.AreEqual(0, time.LiveTimers, "A failed setup must not leave an undisposed timer.");
    }

    /// <summary>System time whose timers are counted until disposed.</summary>
    private sealed class CountingTimeProvider : TimeProvider
    {
        private int _live;

        public int LiveTimers => Volatile.Read(ref _live);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _live);
            return new CountedTimer(base.CreateTimer(callback, state, dueTime, period), () => Interlocked.Decrement(ref _live));
        }

        private sealed class CountedTimer(ITimer inner, Action released) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                inner.Dispose();
                released();
            }

            public ValueTask DisposeAsync()
            {
                released();
                return inner.DisposeAsync();
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;
        private readonly BlockingCollection<IReadOnlyList<FileChange>> _batches = [];
        private int _batchCount;

        private Fixture(TempWorkspace temp, WorkspaceWatcher watcher)
        {
            _temp = temp;
            Watcher = watcher;
            Watcher.Changed += batch =>
            {
                Interlocked.Increment(ref _batchCount);
                _batches.Add(batch);
            };
        }

        public WorkspaceWatcher Watcher { get; }

        public int BatchCount => Volatile.Read(ref _batchCount);

        public static Fixture Start(TimeSpan? maxDelay = null)
        {
            var temp = TempWorkspace.Create();
            temp.CreateDirectory("proj");
            var root = WorkspaceRoot.Open(temp.PathOf("proj")).Value;
            var fixture = new Fixture(temp, new WorkspaceWatcher(root, Quiet, maxDelay));
            Thread.Sleep(300); // let the OS stream start before the test acts
            return fixture;
        }

        public string Path(string relative) => _temp.PathOf("proj/" + relative);

        /// <summary>The next batch, after verifying nothing else arrives during a settle period (so duplicates would show).</summary>
        public string NextLogical() => string.Join("; ", NextBatches());

        /// <summary>
        /// The first batch and any others that arrive before a settle period passes with none, each rendered as one string.
        /// Batch boundaries are not part of the contract when the activity outlasts a flush, so callers decide what they mean.
        /// </summary>
        public List<string> NextBatches()
        {
            Assert.IsTrue(_batches.TryTake(out var first, TimeSpan.FromSeconds(10)), "No change batch arrived.");
            Thread.Sleep(Settle);
            var all = new List<IReadOnlyList<FileChange>> { first };
            while (_batches.TryTake(out var extra))
            {
                all.Add(extra);
            }

            return all.Select(batch => string.Join("; ", batch.Select(c => c.Kind == FileChangeKind.Renamed ? $"Renamed {c.OldPath!.Value.Value}->{c.Path.Value}" : $"{c.Kind} {c.Path.Value}"))).ToList();
        }

        public void Dispose()
        {
            Watcher.Dispose();
            _temp.Dispose();
        }
    }
}
