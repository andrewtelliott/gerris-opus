using System.Collections.Concurrent;
using System.Globalization;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>G-102: one syntax parse in flight per document, a newer request cancels the older, stale results are never published.</summary>
[TestClass]
public sealed class SyntaxSessionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task RequestAsync_NewerRequestSupersedesGatedParse_StaleTreeDisposedAndNeverPublished()
    {
        var gate = new ParseGate();
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp", gate.Hook);
        var snapshot2 = TextBuffer.FromText("class A { }").Snapshot;
        var buffer3 = TextBuffer.FromText("class A { }");
        buffer3.Insert(0, "// first\n");
        var snapshot3 = buffer3.Snapshot;
        var change = new DocumentChange(V(2), V(3), [TextEdit.Insert(0, "// first\n")], ChangeReason.Edit);

        var request2 = session.RequestAsync(V(2), snapshot2, null, TestContext.CancellationToken);
        await gate.Entered(2).WaitAsync(Bound);
        var request3 = session.RequestAsync(V(3), snapshot3, change, TestContext.CancellationToken);
        gate.Release(2);
        await gate.Entered(3).WaitAsync(Bound);

        var staleTree = gate.ResultOf(2).Value;
        Assert.IsTrue(staleTree.IsDisposed, "The superseded tree must be freed before the newer parse runs.");
        Assert.AreSequenceEqual(new[] { "enter 2", "exit 2", "enter 3" }, gate.Events.ToArray());

        gate.Release(3);
        var lease2 = (await request2).Value;
        var lease3 = (await request3).Value;
        Assert.AreEqual(3, lease2.Version.Value, "A waiter for the superseded version must receive the newer tree, never the stale one.");
        Assert.AreEqual(3, lease3.Version.Value);
        lease2.Dispose();
        lease3.Dispose();
    }

    [TestMethod]
    public async Task RequestAsync_ParseInFlight_ReturnsWithoutWaitingForTheParse()
    {
        var gate = new ParseGate();
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp", gate.Hook);

        // The gate blocks the parse's thread. If the parse ran inline, this call would hang until the gate's bound.
        var request = session.RequestAsync(V(1), TextBuffer.FromText("class A { }").Snapshot, null, TestContext.CancellationToken);
        await gate.Entered(1).WaitAsync(Bound);

        Assert.IsFalse(request.IsCompleted, "The request must not complete before its parse does.");
        gate.Release(1);
        using var lease = (await request).Value;
        Assert.AreEqual(1, lease.Version.Value);
    }

    [TestMethod]
    public async Task RequestAsync_OlderVersionAfterNewerPublished_ReturnsStaleVersion()
    {
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp");
        using var lease = (await session.RequestAsync(V(2), TextBuffer.FromText("class A { }").Snapshot, null, TestContext.CancellationToken)).Value;

        var result = await session.RequestAsync(V(1), TextBuffer.FromText("class A { }").Snapshot, null, TestContext.CancellationToken);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.StaleVersion, result.Error!.Code);
    }

    [TestMethod]
    public async Task RequestAsync_LeaseOutlivesSupersedingTree_TreeFreedOnlyAfterLastLease()
    {
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp");
        var buffer = TextBuffer.FromText("class A { }");
        var old = (await session.RequestAsync(V(1), buffer.Snapshot, null, TestContext.CancellationToken)).Value;
        var oldTree = old.Tree;
        buffer.Insert(0, "// x\n");
        var change = new DocumentChange(V(1), V(2), [TextEdit.Insert(0, "// x\n")], ChangeReason.Edit);

        using var current = (await session.RequestAsync(V(2), buffer.Snapshot, change, TestContext.CancellationToken)).Value;

        Assert.IsFalse(oldTree.IsDisposed, "A lease keeps its tree alive after a newer version replaces it.");
        Assert.AreEqual("class_declaration", oldTree.Root.NamedChildren.Single().Type);
        old.Dispose();
        Assert.IsTrue(oldTree.IsDisposed, "The last lease releases a superseded tree.");
        Assert.ThrowsExactly<ObjectDisposedException>(() => old.Tree);
        Assert.AreEqual(2, current.Version.Value);
    }

    [TestMethod]
    public async Task RequestAsync_IncrementalReparse_MatchesFreshParse()
    {
        var parser = new SyntaxParser(new GrammarStore());
        using var session = new SyntaxSession(parser, "c-sharp");
        var buffer = TextBuffer.FromText("class A { int X; }");
        using var first = (await session.RequestAsync(V(1), buffer.Snapshot, null, TestContext.CancellationToken)).Value;
        buffer.Replace(10, 5, "string Y ");
        var change = new DocumentChange(V(1), V(2), [new TextEdit(TextRange.FromBounds(10, 15), "string Y ")], ChangeReason.Edit);

        using var incremental = (await session.RequestAsync(V(2), buffer.Snapshot, change, TestContext.CancellationToken)).Value;
        using var fresh = (await parser.ParseAsync("c-sharp", buffer.Snapshot, TestContext.CancellationToken)).Value;

        Assert.AreEqual(fresh.Root.ToString(), incremental.Tree.Root.ToString());
        Assert.AreEqual(buffer.Snapshot.Length, incremental.Tree.Root.EndIndex);
    }

    [TestMethod]
    public async Task RequestAsync_TextOverMaxLength_ReturnsLimitExceeded()
    {
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore(), maxLength: 4), "c-sharp");

        var result = await session.RequestAsync(V(1), TextBuffer.FromText("class A { }").Snapshot, null, TestContext.CancellationToken);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
    }

    [TestMethod]
    public async Task RequestAsync_CancelledToken_ReturnsCancelledWithoutParsing()
    {
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await session.RequestAsync(V(1), TextBuffer.FromText("class A { }").Snapshot, null, cancellation.Token);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
    }

    [TestMethod]
    public async Task Dispose_PendingRequestAndRunningParse_RequestCancelledAndRunningTreeFreed()
    {
        var gate = new ParseGate();
        var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp", gate.Hook);
        var request = session.RequestAsync(V(1), TextBuffer.FromText("class A { }").Snapshot, null, TestContext.CancellationToken);
        await gate.Entered(1).WaitAsync(Bound);

        session.Dispose();
        var result = await request;
        gate.Release(1);
        await gate.Exited(1).WaitAsync(Bound);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        Assert.IsTrue(gate.ResultOf(1).Value.IsDisposed, "A parse that finishes after dispose must not leak its tree.");
    }

    [TestMethod]
    public async Task Dispose_HandedOutLease_StaysValidUntilDisposed()
    {
        var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp");
        var lease = (await session.RequestAsync(V(1), TextBuffer.FromText("class A { }").Snapshot, null, TestContext.CancellationToken)).Value;
        var tree = lease.Tree;

        session.Dispose();

        Assert.IsFalse(tree.IsDisposed);
        Assert.AreEqual("compilation_unit", tree.Root.Type);
        lease.Dispose();
        Assert.IsTrue(tree.IsDisposed);
    }

    [TestMethod]
    public async Task RequestAsync_RapidChangesDuringGatedParse_PublishesOneIncrementalTreeEqualToFresh()
    {
        var parser = new SyntaxParser(new GrammarStore());
        var gate = new ParseGate();
        using var session = new SyntaxSession(parser, "c-sharp", gate.Hook);

        var published = await PublishAfterRapidEditsAsync(session, gate, edits: 10, TestContext.CancellationToken);
        using var lease = published.Lease;
        using var fresh = (await parser.ParseAsync("c-sharp", published.Text, TestContext.CancellationToken)).Value;

        Assert.AreEqual(fresh.Root.ToString(), lease.Tree.Root.ToString());
        Assert.AreEqual(1, session.FullParseCount);
        // The initial parse, the superseded parse that was already running, and one native parse for all ten edits.
        Assert.AreEqual(3, session.NativeParseCount);
    }

    [TestMethod]
    public async Task RequestAsync_ChainLongerThanMaxLength_ParsesFromScratch()
    {
        var parser = new SyntaxParser(new GrammarStore());
        var gate = new ParseGate();
        using var session = new SyntaxSession(parser, "c-sharp", gate.Hook);

        var published = await PublishAfterRapidEditsAsync(session, gate, edits: SyntaxSession.MaxChainLength + 1, TestContext.CancellationToken);
        using var lease = published.Lease;
        using var fresh = (await parser.ParseAsync("c-sharp", published.Text, TestContext.CancellationToken)).Value;

        Assert.AreEqual(fresh.Root.ToString(), lease.Tree.Root.ToString());
        Assert.AreEqual(2, session.FullParseCount);
    }

    [TestMethod]
    public async Task RequestAsync_NonContiguousChange_ParsesFromScratch()
    {
        var parser = new SyntaxParser(new GrammarStore());
        using var session = new SyntaxSession(parser, "c-sharp");
        var buffer = TextBuffer.FromText("class A { int X; }");
        (await session.RequestAsync(V(1), buffer.Snapshot, null, TestContext.CancellationToken)).Value.Dispose();
        buffer.Insert(0, "// x\n");
        // The change starts at version 5, not at the current tree's version 1, so it cannot be applied to that tree.
        var change = new DocumentChange(V(5), V(2), [TextEdit.Insert(0, "// x\n")], ChangeReason.Edit);

        using var lease = (await session.RequestAsync(V(2), buffer.Snapshot, change, TestContext.CancellationToken)).Value;
        using var fresh = (await parser.ParseAsync("c-sharp", buffer.Snapshot, TestContext.CancellationToken)).Value;

        Assert.AreEqual(fresh.Root.ToString(), lease.Tree.Root.ToString());
        Assert.AreEqual(2, session.FullParseCount);
    }

    /// <summary>
    /// Publishes version 1, then holds the parse of version 2 at the gate while <paramref name="edits"/> contiguous
    /// inserts are requested without awaiting, so each request supersedes the one before. Returns the newest published tree
    /// and the text it was parsed from.
    /// </summary>
    private static async Task<(SyntaxLease Lease, TextSnapshot Text)> PublishAfterRapidEditsAsync(SyntaxSession session, ParseGate gate, int edits, CancellationToken cancellationToken)
    {
        var buffer = TextBuffer.FromText("class A { }");
        var initial = session.RequestAsync(V(1), buffer.Snapshot, null, cancellationToken);
        await gate.Entered(1).WaitAsync(Bound, cancellationToken);
        gate.Release(1);
        (await initial).Value.Dispose();

        Task<OperationResult<SyntaxLease>>? last = null;
        for (var i = 2; i <= edits + 1; i++)
        {
            // Insert after the opening brace, so every intermediate text is valid C#.
            var text = $" int f{i};";
            var change = new DocumentChange(V(i - 1), V(i), [TextEdit.Insert(9, text)], ChangeReason.Edit);
            buffer.Insert(9, text);
            last = session.RequestAsync(V(i), buffer.Snapshot, change, cancellationToken);
        }

        gate.Release(2);
        await gate.Entered(edits + 1).WaitAsync(Bound, cancellationToken);
        gate.Release(edits + 1);
        return ((await last!).Value, buffer.Snapshot);
    }

    [TestMethod]
    public async Task Record_TenChangesBeforeOneRequest_OneIncrementalParseAndNoFullParse()
    {
        using var session = new SyntaxSession(new SyntaxParser(new GrammarStore()), "c-sharp");
        var buffer = TextBuffer.FromText("class A { }");
        (await session.RequestAsync(V(1), buffer.Snapshot, null, TestContext.CancellationToken)).Value.Dispose();

        var parsesBefore = session.NativeParseCount;
        for (var i = 1; i <= 10; i++)
        {
            buffer.Insert(0, "// x\n");
            session.Record(new DocumentChange(V(i), V(i + 1), [TextEdit.Insert(0, "// x\n")], ChangeReason.Edit), buffer.Snapshot);
        }

        using var lease = (await session.RequestAsync(V(11), buffer.Snapshot, TestContext.CancellationToken)).Value;
        Assert.AreEqual(11, lease.Version.Value);
        Assert.AreEqual(1, session.FullParseCount, "Recorded edits must not cost a full parse.");
        Assert.AreEqual(parsesBefore + 1, session.NativeParseCount, "Ten recorded edits cost one incremental native parse.");
    }

    private static DocumentVersion V(long value) => DocumentVersion.FromValue(value);

    /// <summary>Holds every parse at the completion gate until the test releases it; records the order of events.</summary>
    private sealed class ParseGate
    {
        private readonly ConcurrentDictionary<long, TaskCompletionSource> _entered = new();
        private readonly ConcurrentDictionary<long, TaskCompletionSource> _released = new();
        private readonly ConcurrentDictionary<long, TaskCompletionSource> _exited = new();
        private readonly ConcurrentDictionary<long, OperationResult<SyntaxTree>> _results = new();

        public ConcurrentQueue<string> Events { get; } = new();

        // Blocks the parse's thread on purpose, so the parse cannot finish while the test holds it.
        public Func<DocumentVersion, OperationResult<SyntaxTree>, Task> Hook => (version, result) =>
        {
            var value = version.Value;
            _results[value] = result;
            Events.Enqueue($"enter {value}");
            Signal(_entered, value);
            if (!Waiter(_released, value).Task.Wait(Bound))
            {
                throw new TimeoutException($"The gate for version {value} was never released.");
            }

            Events.Enqueue($"exit {value}");
            Signal(_exited, value);
            return Task.CompletedTask;
        };

        public Task Entered(long version) => Waiter(_entered, version).Task;

        public Task Exited(long version) => Waiter(_exited, version).Task;

        public void Release(long version) => Signal(_released, version);

        public OperationResult<SyntaxTree> ResultOf(long version) => _results[version];

        private static TaskCompletionSource Waiter(ConcurrentDictionary<long, TaskCompletionSource> map, long version) =>
            map.GetOrAdd(version, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private static void Signal(ConcurrentDictionary<long, TaskCompletionSource> map, long version) =>
            Waiter(map, version).TrySetResult();
    }
}
