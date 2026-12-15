using System.Globalization;
using System.Text;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// G-180: stdout/stderr/console output is retained by category in a bounded, ordered buffer that is read by cursor.
/// </summary>
[TestClass]
public sealed class DebugOutputBufferTests
{
    private const string SourceJson = """{"name":"app.c","path":"/work/app.c","adapterData":{"id":7}}""";

    [TestMethod]
    public void Append_InterleavedCategories_AreRetainedInOrderWithSequences()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 100, maxBytes: 4096);

        buffer.Append(DebugOutputCategory.Stdout, "out 1\n");
        buffer.Append(DebugOutputCategory.Stderr, "err 1\n");
        buffer.Append(DebugOutputCategory.Console, "dbg\n");
        buffer.Append(DebugOutputCategory.Stdout, "out 2\n");
        buffer.Append(DebugOutputCategory.Important, "look\n");
        buffer.Append(DebugOutputCategory.Stderr, "err 2\n");
        var page = ReadAll(buffer);

        CollectionAssert.AreEqual(
            new[]
            {
                (1L, DebugOutputCategory.Stdout, "out 1\n"),
                (2L, DebugOutputCategory.Stderr, "err 1\n"),
                (3L, DebugOutputCategory.Console, "dbg\n"),
                (4L, DebugOutputCategory.Stdout, "out 2\n"),
                (5L, DebugOutputCategory.Important, "look\n"),
                (6L, DebugOutputCategory.Stderr, "err 2\n"),
            },
            Summary(page));
        Assert.AreEqual(6, page.NextCursor);
        Assert.AreEqual(0, page.MissedEntries);
        Assert.IsFalse(page.Truncated);
        Assert.AreEqual(1, page.OldestRetained);
        Assert.AreEqual(6, page.Latest);
        Assert.AreEqual(33, buffer.RetainedBytes);
        Assert.AreEqual(0, buffer.DroppedEntries);
    }

    [TestMethod]
    public void Append_BeyondEntryCap_DropsTheOldestAndCountsThem()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 3, maxBytes: 4096);

        buffer.Append(DebugOutputCategory.Stdout, "e1");
        buffer.Append(DebugOutputCategory.Stderr, "e2");
        buffer.Append(DebugOutputCategory.Stdout, "e3");
        buffer.Append(DebugOutputCategory.Console, "e4");
        buffer.Append(DebugOutputCategory.Stderr, "e5");
        var page = ReadAll(buffer);

        CollectionAssert.AreEqual(
            new[]
            {
                (3L, DebugOutputCategory.Stdout, "e3"),
                (4L, DebugOutputCategory.Console, "e4"),
                (5L, DebugOutputCategory.Stderr, "e5"),
            },
            Summary(page));
        Assert.AreEqual(3, buffer.Count);
        Assert.AreEqual(2, buffer.DroppedEntries);
        Assert.AreEqual(4, buffer.DroppedBytes);
        Assert.AreEqual(6, buffer.RetainedBytes);
        Assert.AreEqual(2, page.MissedEntries);
        Assert.AreEqual(4, page.DroppedBytes);
        Assert.AreEqual(3, page.OldestRetained);
    }

    [TestMethod]
    public void Append_FarMoreEntriesThanTheCap_KeepsExactlyTheNewestInOrder()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 40, maxBytes: 1024 * 1024);

        for (var i = 1; i <= 1000; i++)
        {
            buffer.Append(DebugOutputCategory.Stdout, i.ToString(CultureInfo.InvariantCulture));
        }

        var page = ReadAll(buffer);

        CollectionAssert.AreEqual(
            Enumerable.Range(961, 40).Select(i => ((long)i, i.ToString(CultureInfo.InvariantCulture))).ToArray(),
            page.Entries.Select(e => (e.Sequence, e.Text)).ToArray());
        Assert.AreEqual(960, buffer.DroppedEntries);
        Assert.AreEqual(1000, buffer.Latest);
    }

    [TestMethod]
    public void Append_BeyondByteCap_DropsOldestWholeEntriesCountingUtf8Bytes()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 100, maxBytes: 10);

        buffer.Append(DebugOutputCategory.Stdout, "aaaa");
        buffer.Append(DebugOutputCategory.Stderr, "bbbb");
        var beforeOverflow = buffer.DroppedEntries;

        // Two characters, four UTF-8 bytes: 12 bytes in total exceed the cap.
        buffer.Append(DebugOutputCategory.Stdout, "éé");
        var afterOverflow = Summary(ReadAll(buffer));
        var retainedAfterOverflow = buffer.RetainedBytes;

        // Exactly at the cap: nothing is dropped.
        buffer.Append(DebugOutputCategory.Console, "cc");
        var atCap = buffer.Count;
        buffer.Append(DebugOutputCategory.Console, "d");

        Assert.AreEqual(0, beforeOverflow);
        CollectionAssert.AreEqual(
            new[] { (2L, DebugOutputCategory.Stderr, "bbbb"), (3L, DebugOutputCategory.Stdout, "éé") },
            afterOverflow);
        Assert.AreEqual(8, retainedAfterOverflow);
        Assert.AreEqual(3, atCap);
        CollectionAssert.AreEqual(
            new[]
            {
                (3L, DebugOutputCategory.Stdout, "éé"),
                (4L, DebugOutputCategory.Console, "cc"),
                (5L, DebugOutputCategory.Console, "d"),
            },
            Summary(ReadAll(buffer)));
        Assert.AreEqual(7, buffer.RetainedBytes);
        Assert.AreEqual(2, buffer.DroppedEntries);
        Assert.AreEqual(8, buffer.DroppedBytes);
    }

    [TestMethod]
    public void Append_OutputLargerThanTheByteCap_KeepsOnlyItsNewestPiece()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 100, maxBytes: 16);

        buffer.Append(DebugOutputCategory.Stderr, "before");
        buffer.Append(DebugOutputCategory.Stdout, "0123456789abcdefghijABCDEFGHIJ0123456789");
        var afterLarge = ReadAll(buffer);
        buffer.Append(DebugOutputCategory.Stderr, "!");

        // Pieces of 16, 16 and 8 bytes were sequenced 2, 3 and 4; only the last still fits.
        CollectionAssert.AreEqual(new[] { (4L, DebugOutputCategory.Stdout, "23456789") }, Summary(afterLarge));
        Assert.IsFalse(afterLarge.Entries[0].Continued);
        Assert.AreEqual(3, afterLarge.MissedEntries);
        Assert.AreEqual(38, afterLarge.DroppedBytes);
        CollectionAssert.AreEqual(
            new[] { (4L, DebugOutputCategory.Stdout, "23456789"), (5L, DebugOutputCategory.Stderr, "!") },
            Summary(ReadAll(buffer)));
        Assert.AreEqual(9, buffer.RetainedBytes);
    }

    [TestMethod]
    public void Append_OutputLargerThanOneEntry_IsSplitAtCharacterBoundariesWithoutLoss()
    {
        var buffer = new DebugOutputBuffer();
        var source = new Source { Path = "/work/app.c" };

        // 1, 2, 4 and 3 UTF-8 bytes per character: 200,000 bytes, several times the entry limit.
        var text = string.Concat(Enumerable.Repeat("aé😀漢", 20_000));

        buffer.Append(DebugOutputCategory.Stdout, text, DebugOutputGroup.Start, source, sourceBytes: 100, line: 7);
        var entries = ReadAll(buffer).Entries;

        Assert.IsGreaterThan(1, entries.Count);
        Assert.AreEqual(text, string.Concat(entries.Select(e => e.Text)));
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            Assert.AreEqual(i + 1, entry.Sequence);
            Assert.AreEqual(i < entries.Count - 1, entry.Continued, $"piece {i}");
            Assert.AreEqual(i == 0 ? DebugOutputGroup.Start : DebugOutputGroup.None, entry.Group, $"piece {i}");
            Assert.AreEqual(DebugOutputCategory.Stdout, entry.Category);
            Assert.AreSame(source, entry.Source);
            Assert.AreEqual(7L, entry.Line);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(entry.Text) + 100, entry.Bytes, $"piece {i}");
            Assert.IsLessThanOrEqualTo(buffer.MaxEntryBytes, entry.Bytes, $"piece {i}");
            Assert.IsFalse(char.IsHighSurrogate(entry.Text[^1]), $"piece {i} ends inside a surrogate pair");
            Assert.IsFalse(char.IsLowSurrogate(entry.Text[0]), $"piece {i} starts inside a surrogate pair");
        }

        Assert.AreEqual(0, buffer.DroppedEntries);
        Assert.AreEqual(200_000 + (100 * entries.Count), buffer.RetainedBytes);
    }

    [TestMethod]
    public void Append_WithSource_ChargesTheSourceAgainstTheByteCap()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 100, maxBytes: 100);
        var source = new Source { Name = "app.c", Path = "/work/app.c" };

        buffer.Append(DebugOutputCategory.Console, "a", source: source, sourceBytes: 40, line: 3, column: 9);
        buffer.Append(DebugOutputCategory.Console, "b", source: source, sourceBytes: 40);
        var beforeOverflow = buffer.DroppedEntries;
        buffer.Append(DebugOutputCategory.Console, "c", source: source, sourceBytes: 40);

        // A source of more than half an entry would leave too little room for text, so it is not retained.
        buffer.Append(DebugOutputCategory.Console, "d", source: source, sourceBytes: 51, line: 4);
        var entries = ReadAll(buffer).Entries;

        Assert.AreEqual(0, beforeOverflow);
        CollectionAssert.AreEqual(
            new[] { (2L, "b", 41), (3L, "c", 41), (4L, "d", 1) },
            entries.Select(e => (e.Sequence, e.Text, e.Bytes)).ToArray());
        Assert.AreSame(source, entries[1].Source);
        Assert.IsNull(entries[2].Source);
        Assert.AreEqual(4L, entries[2].Line);
        Assert.AreEqual(83, buffer.RetainedBytes);
        Assert.AreEqual(41, buffer.DroppedBytes);
    }

    [TestMethod]
    public void Append_EmptyText_IsKeptOnlyWhenItChangesTheGrouping()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 100, maxBytes: 4096);

        buffer.Append(DebugOutputCategory.Console, "Locals", DebugOutputGroup.StartCollapsed);
        buffer.Append(DebugOutputCategory.Stdout, string.Empty);
        buffer.Append(DebugOutputCategory.Console, string.Empty, DebugOutputGroup.End);

        CollectionAssert.AreEqual(
            new[] { (1L, "Locals", DebugOutputGroup.StartCollapsed), (2L, string.Empty, DebugOutputGroup.End) },
            ReadAll(buffer).Entries.Select(e => (e.Sequence, e.Text, e.Group)).ToArray());
    }

    [TestMethod]
    public void Read_AfterEviction_ReportsTheEntriesTheReaderMissed()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 4, maxBytes: 4096);
        AppendNumbered(buffer, 1, 3);
        var first = buffer.Read(0, maxEntries: 2, maxBytes: 4096).Value;

        // Entries 3, 4 and 5 are evicted before this reader comes back for them.
        AppendNumbered(buffer, 4, 9);
        var resumed = buffer.Read(first.NextCursor, maxEntries: 100, maxBytes: 4096).Value;
        var caughtUp = buffer.Read(resumed.NextCursor, maxEntries: 100, maxBytes: 4096).Value;
        var atEvictionEdge = buffer.Read(5, maxEntries: 100, maxBytes: 4096).Value;
        var insideRetained = buffer.Read(7, maxEntries: 100, maxBytes: 4096).Value;

        CollectionAssert.AreEqual(new[] { 1L, 2L }, Sequences(first));
        Assert.AreEqual(2, first.NextCursor);
        Assert.AreEqual(0, first.MissedEntries);

        CollectionAssert.AreEqual(new[] { 6L, 7L, 8L, 9L }, Sequences(resumed));
        Assert.AreEqual(3, resumed.MissedEntries);
        Assert.IsTrue(resumed.Truncated);
        Assert.AreEqual(6, resumed.OldestRetained);
        Assert.AreEqual(9, resumed.Latest);
        Assert.AreEqual(9, resumed.NextCursor);
        Assert.AreEqual("6", resumed.Entries[0].Text);

        Assert.IsEmpty(caughtUp.Entries);
        Assert.AreEqual(9, caughtUp.NextCursor);
        Assert.AreEqual(0, caughtUp.MissedEntries);

        CollectionAssert.AreEqual(new[] { 6L, 7L, 8L, 9L }, Sequences(atEvictionEdge));
        Assert.IsFalse(atEvictionEdge.Truncated);
        CollectionAssert.AreEqual(new[] { 8L, 9L }, Sequences(insideRetained));
        Assert.AreEqual(0, insideRetained.MissedEntries);
    }

    [TestMethod]
    public void Read_WithEntryAndByteLimits_PagesWithoutGapsOrRepeats()
    {
        var buffer = new DebugOutputBuffer(maxEntries: 100, maxBytes: 4096);
        foreach (var text in new[] { "aaaa", "bbbb", "cccc", "dddd", "eeee" })
        {
            buffer.Append(DebugOutputCategory.Stdout, text);
        }

        var byBytes = new List<long[]>();
        var cursor = 0L;
        while (cursor < buffer.Latest)
        {
            var page = buffer.Read(cursor, maxEntries: 100, maxBytes: 9).Value;
            byBytes.Add(Sequences(page));
            cursor = page.NextCursor;
        }

        var byEntries = buffer.Read(1, maxEntries: 3, maxBytes: 4096).Value;

        // The first entry of a page is returned even when it alone exceeds the byte limit, so a reader always advances.
        var tooSmall = buffer.Read(0, maxEntries: 100, maxBytes: 1).Value;

        Assert.HasCount(3, byBytes);
        CollectionAssert.AreEqual(new[] { 1L, 2L }, byBytes[0]);
        CollectionAssert.AreEqual(new[] { 3L, 4L }, byBytes[1]);
        CollectionAssert.AreEqual(new[] { 5L }, byBytes[2]);
        CollectionAssert.AreEqual(new[] { 2L, 3L, 4L }, Sequences(byEntries));
        Assert.AreEqual(4, byEntries.NextCursor);
        CollectionAssert.AreEqual(new[] { 1L }, Sequences(tooSmall));
        Assert.AreEqual(1, tooSmall.NextCursor);
    }

    [TestMethod]
    [DataRow(-1L, 10, 10)]
    [DataRow(4L, 10, 10)]
    [DataRow(0L, 0, 10)]
    [DataRow(0L, 10, 0)]
    public void Read_CursorOrLimitsOutOfRange_IsInvalidArgument(long afterSequence, int maxEntries, int maxBytes)
    {
        var buffer = new DebugOutputBuffer(maxEntries: 100, maxBytes: 4096);
        AppendNumbered(buffer, 1, 3);

        var result = buffer.Read(afterSequence, maxEntries, maxBytes);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public async Task Read_WhileAFastProducerOverrunsTheCaps_AccountsForEveryEntryInOrder()
    {
        const int Total = 200_000;
        var buffer = new DebugOutputBuffer(maxEntries: 64, maxBytes: 4096);
        var producer = Task.Run(() =>
        {
            for (var i = 1; i <= Total; i++)
            {
                buffer.Append(i % 2 == 0 ? DebugOutputCategory.Stdout : DebugOutputCategory.Stderr, i.ToString(CultureInfo.InvariantCulture));
            }
        });

        var cursor = 0L;
        var seen = 0L;
        var missed = 0L;
        while (cursor < Total && !producer.IsFaulted)
        {
            var page = buffer.Read(cursor, maxEntries: 16, maxBytes: 1024).Value;
            var expected = cursor + page.MissedEntries;
            foreach (var entry in page.Entries)
            {
                expected++;
                var category = expected % 2 == 0 ? DebugOutputCategory.Stdout : DebugOutputCategory.Stderr;
                if (entry.Sequence != expected || entry.Category != category || entry.Text != expected.ToString(CultureInfo.InvariantCulture))
                {
                    Assert.Fail($"Expected entry {expected} ({category}) after cursor {cursor} with {page.MissedEntries} missed, got {entry}.");
                }
            }

            Assert.AreEqual(expected, page.NextCursor);
            seen += page.Entries.Count;
            missed += page.MissedEntries;
            cursor = page.NextCursor;
        }

        await producer.WaitAsync(Patience);

        Assert.AreEqual(Total, seen + missed);
        Assert.AreEqual(Total, buffer.Latest);
        Assert.AreEqual(64, buffer.Count);
        Assert.AreEqual(Total - 64, buffer.DroppedEntries);
    }

    [TestMethod]
    public async Task OutputEvents_AreCollectedByCategoryInArrivalOrder()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);

        await adapter.EventAsync("output", """{"category":"stdout","output":"hello\n"}""");
        await adapter.EventAsync("output", """{"category":"stderr","output":"oops\n"}""");

        // "If not specified or if the category is not understood by the client, `console` is assumed."
        await adapter.EventAsync("output", """{"output":"Process 42 launched\n"}""");
        await adapter.EventAsync("output", """{"category":"console","output":"(lldb) \n"}""");
        await adapter.EventAsync("output", """{"category":"a-future-category","output":"future\n"}""");
        await adapter.EventAsync("output", """{"category":"telemetry","output":"usage","data":{"launches":1}}""");
        await adapter.EventAsync("output", """{"category":"important","output":"Symbols not loaded\n"}""");
        await adapter.EventAsync("output", $$"""{"category":"stdout","output":"logpoint hit\n","source":{{SourceJson}},"line":12,"column":5}""");
        await adapter.EventAsync("output", """{"category":"console","output":"Locals","group":"start"}""");
        await adapter.EventAsync("output", """{"output":"x = 1\n","variablesReference":3}""");
        await adapter.EventAsync("output", """{"output":"","group":"end"}""");
        await adapter.EventAsync("output", """{"output":""}""");
        await adapter.EventAsync("output", """{"category":"stderr","output":"last\n"}""");
        await adapter.FlushAsync(session);
        var entries = ReadAll(session.Output).Entries;

        CollectionAssert.AreEqual(
            new[]
            {
                (1L, DebugOutputCategory.Stdout, "hello\n", DebugOutputGroup.None),
                (2L, DebugOutputCategory.Stderr, "oops\n", DebugOutputGroup.None),
                (3L, DebugOutputCategory.Console, "Process 42 launched\n", DebugOutputGroup.None),
                (4L, DebugOutputCategory.Console, "(lldb) \n", DebugOutputGroup.None),
                (5L, DebugOutputCategory.Console, "future\n", DebugOutputGroup.None),
                (6L, DebugOutputCategory.Important, "Symbols not loaded\n", DebugOutputGroup.None),
                (7L, DebugOutputCategory.Stdout, "logpoint hit\n", DebugOutputGroup.None),
                (8L, DebugOutputCategory.Console, "Locals", DebugOutputGroup.Start),
                (9L, DebugOutputCategory.Console, "x = 1\n", DebugOutputGroup.None),
                (10L, DebugOutputCategory.Console, string.Empty, DebugOutputGroup.End),
                (11L, DebugOutputCategory.Stderr, "last\n", DebugOutputGroup.None),
            },
            entries.Select(e => (e.Sequence, e.Category, e.Text, e.Group)).ToArray());

        var located = entries[6];
        Assert.AreEqual("app.c", located.Source?.Name);
        Assert.AreEqual("/work/app.c", located.Source?.Path);
        Assert.AreEqual("""{"id":7}""", located.Source?.AdapterData?.GetRawText());
        Assert.AreEqual(12L, located.Line);
        Assert.AreEqual(5L, located.Column);
        Assert.AreEqual("logpoint hit\n".Length + Encoding.UTF8.GetByteCount(SourceJson), located.Bytes);
        Assert.IsNull(entries[0].Source);
        Assert.IsNull(entries[0].Line);
    }

    [TestMethod]
    public async Task OutputEvents_EveryCategoryAndGroupOfTheSchema_IsRetainedUnderItsNameExceptTelemetry()
    {
        var body = DapSpec.Message("OutputEvent").GetProperty("properties").GetProperty("body").GetProperty("properties");
        var categories = Strings(body.GetProperty("category").GetProperty("_enum"));
        var groups = Strings(body.GetProperty("group").GetProperty("enum"));
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);

        foreach (var category in categories)
        {
            await adapter.EventAsync("output", $$"""{"category":"{{category}}","output":"from {{category}}"}""");
        }

        foreach (var group in groups)
        {
            await adapter.EventAsync("output", $$"""{"output":"group {{group}}","group":"{{group}}"}""");
        }

        await adapter.FlushAsync(session);
        var entries = ReadAll(session.Output).Entries;

        CollectionAssert.Contains(categories, "telemetry");
        var expected = categories
            .Where(category => category != "telemetry")
            .Select(category => (Enum.Parse<DebugOutputCategory>(category, ignoreCase: true), $"from {category}", DebugOutputGroup.None))
            .Concat(groups.Select(group => (DebugOutputCategory.Console, $"group {group}", Enum.Parse<DebugOutputGroup>(group, ignoreCase: true))))
            .ToArray();
        CollectionAssert.AreEqual(expected, entries.Select(e => (e.Category, e.Text, e.Group)).ToArray());
        CollectionAssert.AreEquivalent(
            Enum.GetValues<DebugOutputCategory>(),
            expected.Take(categories.Length - 1).Select(e => e.Item1).ToArray());
        CollectionAssert.AreEquivalent(
            Enum.GetValues<DebugOutputGroup>().Where(group => group != DebugOutputGroup.None).ToArray(),
            expected.Skip(categories.Length - 1).Select(e => e.Item3).ToArray());
    }

    [TestMethod]
    public void OutputEventBody_PropertiesAndRequiredness_MatchTheSchema()
    {
        var body = DapSpec.Message("OutputEvent").GetProperty("properties").GetProperty("body");
        var schema = body.GetProperty("properties");
        var required = Strings(body.GetProperty("required"));
        var mirrored = DebugOutputJsonContext.Default.OutputEventBody.Properties;

        foreach (var property in mirrored)
        {
            Assert.IsTrue(schema.TryGetProperty(property.Name, out _), $"'{property.Name}' is not a property of the output event body.");
            Assert.AreEqual(required.Contains(property.Name), property.IsRequired, property.Name);
        }

        CollectionAssert.IsSubsetOf(required, mirrored.Select(p => p.Name).ToArray());
    }

    [TestMethod]
    public async Task OutputEvents_ThatDoNotMatchTheSchema_AreIgnoredAndTheSessionGoesOn()
    {
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);

        await adapter.EventAsync("output");
        await adapter.EventAsync("output", "\"text\"");
        await adapter.EventAsync("output", """{"category":"stdout"}""");
        await adapter.EventAsync("output", """{"output":5}""");
        await adapter.EventAsync("output", """{"output":null}""");
        await adapter.EventAsync("output", """{"output":"bad line","line":"twelve"}""");
        await adapter.EventAsync("output", """{"output":"bad source","source":"app.c"}""");
        await adapter.EventAsync("output", """{"category":"stdout","output":"still here\n"}""");
        await adapter.FlushAsync(session);

        // The session still works: a failing event handler would have closed the connection.
        await adapter.StopAsync(session);
        var threads = session.RequestAsync("threads");
        await adapter.RespondAsync(await adapter.ReceiveAsync("threads"), """{"threads":[]}""");
        var answered = await threads.WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { (1L, DebugOutputCategory.Stdout, "still here\n") }, Summary(ReadAll(session.Output)));
        Assert.IsTrue(answered.IsSuccess, answered.ToString());
    }

    [TestMethod]
    public async Task OutputEvents_FloodBeyondTheSessionCaps_KeepTheNewestAndCountTheRest()
    {
        const int EventBytes = 8192;
        var kept = DebugOutputBuffer.DefaultMaxBytes / EventBytes;
        var sent = kept + 44;
        var filler = new string('x', EventBytes - 4);
        var adapter = new FakeDebugAdapter();
        await using var session = NewSession(adapter);
        await session.HandshakeAsync(adapter);

        for (var i = 1; i <= sent; i++)
        {
            var index = i.ToString("D4", CultureInfo.InvariantCulture);
            await adapter.EventAsync("output", $$"""{"category":"stdout","output":"{{index}}{{filler}}"}""");
        }

        await adapter.FlushAsync(session);
        var page = ReadAll(session.Output);

        Assert.AreEqual(sent, session.Output.Latest);
        Assert.AreEqual(kept, session.Output.Count);
        Assert.AreEqual(44, session.Output.DroppedEntries);
        Assert.AreEqual((long)kept * EventBytes, session.Output.RetainedBytes);
        Assert.IsLessThanOrEqualTo(DebugOutputBuffer.DefaultMaxBytes, session.Output.RetainedBytes);
        Assert.AreEqual(44, page.MissedEntries);
        CollectionAssert.AreEqual(Enumerable.Range(45, kept).Select(i => (long)i).ToArray(), Sequences(page));
        Assert.StartsWith("0045x", page.Entries[0].Text);
        Assert.StartsWith(sent.ToString("D4", CultureInfo.InvariantCulture), page.Entries[^1].Text);
    }

    private static DebugOutputPage ReadAll(DebugOutputBuffer buffer) => buffer.Read(0, int.MaxValue, int.MaxValue).Value;

    private static (long Sequence, DebugOutputCategory Category, string Text)[] Summary(DebugOutputPage page) =>
        [.. page.Entries.Select(e => (e.Sequence, e.Category, e.Text))];

    private static long[] Sequences(DebugOutputPage page) => [.. page.Entries.Select(e => e.Sequence)];

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    /// <summary>Appends entries whose text is their own sequence number.</summary>
    private static void AppendNumbered(DebugOutputBuffer buffer, int first, int last)
    {
        for (var i = first; i <= last; i++)
        {
            buffer.Append(DebugOutputCategory.Stdout, i.ToString(CultureInfo.InvariantCulture));
        }
    }
}
