using Gerris.Core.Documents;
using Gerris.Core.Results;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-253: the line diff returns exactly the changed lines, with 1-based numbers, and bounds its work.</summary>
[TestClass]
public sealed class LineDiffTests
{
    [TestMethod]
    public void Compare_IdenticalTexts_ReturnsNoChanges()
    {
        var result = LineDiff.Compare("a\nb\n", "a\nb\n");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(0, result.Value.Count);
    }

    [TestMethod]
    public void Compare_ReplacedMiddleLine_ReturnsRemovedOldAndAddedNew()
    {
        var result = LineDiff.Compare("one\ntwo\nthree\n", "one\n2\nthree\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(
            new[] { new DiffLine(DiffKind.Removed, 2, "two"), new DiffLine(DiffKind.Added, 2, "2") },
            result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_AppendedLine_ReturnsAddedAtItsNewLineNumber()
    {
        var result = LineDiff.Compare("a\n", "a\nb\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { new DiffLine(DiffKind.Added, 2, "b") }, result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_TextWithoutTrailingNewline_DoesNotInventEmptyLine()
    {
        var result = LineDiff.Compare("a\nb", "a\nb\n");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(0, result.Value.Count);
    }

    [TestMethod]
    public void Compare_EmptyOldText_ReturnsEveryNewLineAsAdded()
    {
        var result = LineDiff.Compare(string.Empty, "x\ny\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(
            new[] { new DiffLine(DiffKind.Added, 1, "x"), new DiffLine(DiffKind.Added, 2, "y") },
            result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_ChangesScatteredAcrossText_ReturnsThemInDocumentOrder()
    {
        var result = LineDiff.Compare("a\nb\nc\nd\n", "A\nb\nc\nD\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(
            new[]
            {
                new DiffLine(DiffKind.Removed, 1, "a"),
                new DiffLine(DiffKind.Added, 1, "A"),
                new DiffLine(DiffKind.Removed, 4, "d"),
                new DiffLine(DiffKind.Added, 4, "D"),
            },
            result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_PureInsertionOfManyLines_ReturnsEveryLineWithoutSearch()
    {
        var after = Numbered("line", LineDiff.MaxEdits * 2);

        var result = LineDiff.Compare(string.Empty, after);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(LineDiff.MaxEdits * 2, result.Value.Count);
        Assert.IsTrue(result.Value.All(change => change.Kind == DiffKind.Added));
        AssertReplays(string.Empty, after, result.Value);
    }

    [TestMethod]
    public void Compare_ReplacingMoreLinesThanSearchBudget_ReturnsRemovedBlockThenAddedBlock()
    {
        var count = LineDiff.MaxEdits + 200;
        var before = Numbered("old", count);
        var after = Numbered("new", count);

        var result = LineDiff.Compare(before, after);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(2 * count, result.Value.Count);
        Assert.IsTrue(result.Value.Take(count).All(change => change.Kind == DiffKind.Removed));
        Assert.IsTrue(result.Value.Skip(count).All(change => change.Kind == DiffKind.Added));
        AssertReplays(before, after, result.Value);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void Compare_RandomTexts_ScriptAppliedToBeforeYieldsAfter(int seed)
    {
        var random = new Random(seed);
        for (var round = 0; round < 25; round++)
        {
            // Alphabet 3 gives shared lines and a small search; 100000 gives unique lines, so the search falls back.
            var alphabet = round % 2 == 0 ? 3 : 100000;
            var before = RandomText(random, random.Next(0, 700), alphabet);
            var after = RandomText(random, random.Next(0, 700), alphabet);

            var result = LineDiff.Compare(before, after);

            Assert.IsTrue(result.IsSuccess);
            AssertReplays(before, after, result.Value);
        }
    }

    private static string Numbered(string prefix, int count) =>
        string.Join('\n', Enumerable.Range(0, count).Select(i => $"{prefix}{i}")) + "\n";

    private static string RandomText(Random random, int lineCount, int alphabet)
    {
        var lines = Enumerable.Range(0, lineCount).Select(_ => $"l{random.Next(alphabet)}");
        return string.Join('\n', lines) + (random.Next(2) == 0 ? "\n" : string.Empty);
    }

    // Replays the script over `before` the way a reader would: removed old lines are dropped, added lines are inserted,
    // and every other line is kept in order. The replay must produce `after` and account for every old line.
    private static void AssertReplays(string before, string after, IReadOnlyList<DiffLine> script)
    {
        var old = Lines(before);
        var removed = script.Where(change => change.Kind == DiffKind.Removed).Select(change => change.Line).ToHashSet();
        var added = script.Where(change => change.Kind == DiffKind.Added).ToDictionary(change => change.Line, change => change.Text);
        var newCount = old.Count - removed.Count + added.Count;
        var replayed = new List<string>(newCount);
        var oldLine = 1;
        for (var newLine = 1; newLine <= newCount; newLine++)
        {
            if (added.TryGetValue(newLine, out var text))
            {
                replayed.Add(text);
                continue;
            }

            while (removed.Contains(oldLine))
            {
                oldLine++;
            }

            replayed.Add(old[oldLine - 1]);
            oldLine++;
        }

        while (removed.Contains(oldLine))
        {
            oldLine++;
        }

        Assert.AreEqual(old.Count + 1, oldLine, "every old line is either removed or kept");
        CollectionAssert.AreEqual(Lines(after), replayed);
    }

    private static List<string> Lines(string text)
    {
        var lines = text.Split('\n').ToList();
        if (lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    [TestMethod]
    public void Compare_TextsOverCharacterLimit_ReturnsLimitExceededWithoutDiffing()
    {
        var big = new string('x', LineDiff.MaxChars / 2 + 1);

        var result = LineDiff.Compare(big, big);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
    }
}
